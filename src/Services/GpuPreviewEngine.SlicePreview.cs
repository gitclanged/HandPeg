using System.Diagnostics;

namespace HandPegApp.Services;

/// <summary>
/// A Slice-Preview strip read back from the compositor (Pass 5.7.1): BGRA, rows packed, one cell of <paramref name="CellWidth"/> pixels
/// per slot of <paramref name="Request"/> side by side in slot order. <paramref name="Ticket"/> is the one
/// <see cref="GpuPreviewEngine.RequestSlicePreview"/> returned. <paramref name="ReadyMask"/> (bit i: slot i) names the cells drawn fresh: a
/// progressive strip (Pass 6.0B3) comes first with the playhead's core cached, its other cells the previous strip's frames of the same
/// file (else blank), then whole (-1 or every bit).
/// </summary>
public sealed record SlicePreviewStrip(int Ticket, SlicePreviewRequest Request, byte[] Pixels, int Width, int Height, int CellWidth, int ReadyMask = -1);

// ----- Slice-Preview burst and strip (Pass 5.7.1) -----
// The ribbon (MainWindow.Scrub.cs) asks with RequestSlicePreview (UI thread: the file is resolved to its source-table entry there, as
// PrewarmTabs does). The pump posts the newest ask as the shared-memory slice burst (CompositorClient.PostSliceBurst) and, once the worker
// answers that every slice is in its frame cache (SliceBurstDone), draws the slots side by side in one small read-back scene: from cached
// frames, so the worker never waits, at most every SliceStripEveryMs and only paused with no seek pending and no player picture owed.
// Progressive (Pass 6.0B3): the playhead's core slots are posted first, then every slot; a core cached SliceCoreGraceMs before the rest is
// drawn alone (the other cells keep the previous strip's frames of the same file), then the whole strip.
// The pump never waits for that readback: it polls it on later turns, after the ghost pause and the seek are applied (PollSliceStrip), and
// publishes the player's own scene again once it is read back, replaced or overdue. Dormant while playing (any burst is withdrawn) and in
// the 3D view (a flat scene would release its plane textures on small cards). The UI takes the strip with TakeSlicePreview from its frame
// hook: no dispatcher traffic, nothing queued.
public sealed partial class GpuPreviewEngine
{
    /// <summary>Longest time, ms, a strip's readback is polled for on later pump turns (its frames are cached; normally a few ms).</summary>
    internal const int SliceReadbackMs = 60;

    /// <summary>Least time, ms, between two strips drawn on the pump (each costs one small scene and the player's redraw).</summary>
    internal const int SliceStripEveryMs = 60;

    /// <summary>Strips drawn for one burst that fail (readback overdue or no pixels) before the ribbon is told, and asks again (review F24).</summary>
    internal const int SliceStripTries = 3;

    // Decoder affinity key for the strip's layers (one key: the slices of a burst are one file, read forward).
    private const long SliceClipKey = 0x5_11CE_5_7_1;

    // UI -> pump: the newest ask (null once taken); Request null withdraws. Cell sizes in pixels.
    private sealed record SliceAsk(int Ticket, SlicePreviewRequest? Request, int SourceId, long PathHash, int CellWidth, int CellHeight);

    private SliceAsk? _sliceAsk;
    private int _sliceTicket;

    /// <summary>Slots a progressive strip shows first: the playhead's and its nearest neighbours (Pass 6.0B3).</summary>
    internal const int SliceCoreSlots = 3;

    /// <summary>How long, ms, after the core is cached the rest may still follow before the core is drawn alone (a cached burst draws whole).</summary>
    internal const int SliceCoreGraceMs = 16;

    // Pump's own: the burst posted (its version, 0 for none, and its ask), the slots of its strip drawn (bit i: slot i), and when the last
    // strip was. Progressive (Pass 6.0B3): stage 1 posts the core alone, stage 2 every slot; the slots the posted burst holds, the slots
    // known cached (each as the worker caches it, review F13) and since when the first of them not drawn yet was.
    private int _sliceVersion;
    private SliceAsk? _slicePosted;
    private int _sliceDrawnMask;
    private long _sliceDrawnAt;
    private int _sliceStage, _sliceBurstMask, _sliceReady, _sliceDrawing, _sliceReadingMask;
    private long _sliceReadyAt;

    // Pump's own: the newest strip delivered, whose cells a progressive strip of the same file keeps until its own are cached.
    private SlicePreviewStrip? _sliceLast;

    // Pump's own: failed strips of the posted burst; pump -> UI: the ticket of the newest ask whose strip failed SliceStripTries times.
    private int _sliceTries;
    private int _sliceFailed;

    // Pump's own: the strip scene published and not read back yet (its sequence, 0 for none), its ask, and when it was published.
    private long _sliceReadback;
    private SliceAsk? _sliceReading;
    private long _sliceReadbackAt;

    // Pump -> UI: the newest strip not yet taken.
    private SlicePreviewStrip? _sliceStrip;

    /// <summary>
    /// The ribbon's frames (UI thread): the request's file is resolved here and the pump posts its slices as the newest burst; null (or an
    /// invalid request) withdraws it. <paramref name="aspect"/> is the cells' width over height. Returns the ask's ticket (0 when
    /// withdrawn), matched by <see cref="SlicePreviewStrip.Ticket"/>.
    /// </summary>
    public int RequestSlicePreview(SlicePreviewRequest? request, double aspect = 16.0 / 9)
    {
        _uiOwner.Check();
        var ticket = ++_sliceTicket;
        var source = request is { IsValid: true } ? _broker.SourceFor(request.Path, request.Stream) : -1;
        if (source < 0)
        {
            Volatile.Write(ref _sliceAsk, new SliceAsk(ticket, null, -1, 0, 0, 0));
            WakePaused();
            return 0;
        }

        var (cellWidth, cellHeight) = SliceCellSize(request!.ShortSide, aspect);
        Volatile.Write(ref _sliceAsk, new SliceAsk(ticket, request, source, _broker.PathHashOf(source), cellWidth, cellHeight));
        WakePaused();
        return ticket;
    }

    /// <summary>The newest strip read back since the last call (UI thread, the ribbon's frame hook), or null.</summary>
    public SlicePreviewStrip? TakeSlicePreview() => Interlocked.Exchange(ref _sliceStrip, null);

    /// <summary>The ticket of the newest ask whose strip failed for good since the last call (UI thread), else 0: the ribbon asks again.</summary>
    public int TakeSliceFailure() => Interlocked.Exchange(ref _sliceFailed, 0);

    /// <summary>
    /// A strip cell's size in pixels for a thumbnail short side and a width-over-height shape: even sides (the read-back scene's chroma),
    /// the short side 16-256, the long one at most four times it. Pure; goldens.
    /// </summary>
    internal static (int Width, int Height) SliceCellSize(int shortSide, double aspect)
    {
        var side = Math.Clamp(shortSide, 16, 256) / 2 * 2;
        var shape = double.IsFinite(aspect) && aspect > 0 ? Math.Clamp(aspect, 0.25, 4) : 16.0 / 9;
        var other = Math.Max((int)Math.Round(side * Math.Max(shape, 1 / shape) / 2) * 2, side);
        return shape >= 1 ? (other, side) : (side, other);
    }

    /// <summary>
    /// Whether the pump draws a posted burst's strip now: not yet drawn, answered done, paused with no seek pending, flat view, and
    /// <see cref="SliceStripEveryMs"/> since the last strip. Pure; goldens.
    /// </summary>
    internal static bool SliceStripDue(bool posted, bool drawn, bool done, bool seekPending, bool exploded, long now, long lastDrawnAt, long frequency) =>
        posted && !drawn && done && !seekPending && !exploded && (lastDrawnAt == 0 || (now - lastDrawnAt) * 1000 >= SliceStripEveryMs * frequency);

    /// <summary>
    /// The slots of a <paramref name="count"/>-slot burst a progressive strip shows first: the playhead's slot (<paramref name="centre"/>)
    /// and its nearest neighbours, <see cref="SliceCoreSlots"/> in all (every slot of a shorter burst). Bit i is slot i. Pure; goldens.
    /// </summary>
    internal static int SliceCoreMask(int count, int centre)
    {
        count = Math.Clamp(count, 0, CompositorProtocol.MaxSliceSlots);
        if (count <= SliceCoreSlots)
            return (1 << count) - 1;
        var first = Math.Clamp(centre - SliceCoreSlots / 2, 0, count - SliceCoreSlots);
        return ((1 << SliceCoreSlots) - 1) << first;
    }

    /// <summary>
    /// The slots a strip draws now, from those known cached (<paramref name="ready"/>) and those already drawn (<paramref name="drawn"/>):
    /// all of them once every slot is cached and not all drawn; every cached slot once one not drawn yet has waited
    /// <see cref="SliceCoreGraceMs"/> (since <paramref name="readyAt"/>) without the rest following (review F13: a cached playhead shows
    /// while a neighbour still decodes); else none (0). Pure; goldens.
    /// </summary>
    internal static int SliceStripMask(int ready, int drawn, int all, long now, long readyAt, long frequency) =>
        ready == all && all != 0 ? (drawn == all ? 0 : all)
        : (ready & ~drawn) != 0 && (now - readyAt) * 1000 >= SliceCoreGraceMs * frequency ? ready
        : 0;

    /// <summary>
    /// Review F13: an ask's slots (bit i: slot i) from a burst's cached slices (<paramref name="burst"/>, bit j: the burst's j-th slice), the
    /// burst holding the slots of <paramref name="posted"/> left to right (the core alone, or every slot). Pure; goldens.
    /// </summary>
    internal static int SliceSlotsOf(int burst, int posted)
    {
        var slots = 0;
        for (int i = 0, j = 0; i < CompositorProtocol.MaxSliceSlots; i++)
        {
            if ((posted & (1 << i)) != 0 && (burst & (1 << j++)) != 0)
                slots |= 1 << i;
        }

        return slots;
    }

    /// <summary>
    /// Copies each cell of <paramref name="from"/> whose bit is clear in <paramref name="drawn"/> into <paramref name="into"/> (BGRA strips of
    /// <paramref name="width"/> x <paramref name="height"/>, <paramref name="count"/> cells of <paramref name="cellWidth"/>); nothing for a
    /// buffer of another size. Pure; goldens.
    /// </summary>
    internal static void KeepCells(byte[] into, byte[] from, int width, int height, int cellWidth, int count, int drawn)
    {
        var bytes = (long)width * height * 4;
        if (width <= 0 || height <= 0 || cellWidth <= 0 || into.Length != bytes || from.Length != bytes)
            return;
        for (var i = 0; i < Math.Min(count, CompositorProtocol.MaxSliceSlots); i++)
        {
            var (x0, span) = (i * cellWidth * 4, Math.Min(cellWidth, width - i * cellWidth) * 4);
            if ((drawn & (1 << i)) != 0 || span <= 0)
                continue;
            for (var y = 0; y < height; y++)
                Buffer.BlockCopy(from, y * width * 4 + x0, into, y * width * 4 + x0, span);
        }
    }

    // The playhead's slot of a request (the one at offset 0, else the middle one) and the request's slots as a mask.
    private static int CentreSlot(SlicePreviewRequest request)
    {
        var count = Math.Min(request.Slots.Count, CompositorProtocol.MaxSliceSlots);
        for (var i = 0; i < count; i++)
        {
            if (request.Slots[i].Offset == 0)
                return i;
        }

        return count / 2;
    }

    private static int AllSlots(SliceAsk ask) => (1 << Math.Min(ask.Request!.Slots.Count, CompositorProtocol.MaxSliceSlots)) - 1;

    /// <summary>Where a published strip's readback is (<see cref="SliceReadbackOf"/>).</summary>
    internal enum SliceReadback
    {
        Waiting,
        Ready,
        Replaced,
        Overdue,
    }

    /// <summary>
    /// Strip scene <paramref name="sequence"/>'s readback, looked at without waiting: ready once the worker's newest readback is that scene;
    /// replaced by a later readback, by a later scene drawn without it, or by a picture the player owes now (a seek or an edit arrived:
    /// its scene goes first); overdue <see cref="SliceReadbackMs"/> after publishing (a held or refused frame); else waiting. Pure; goldens.
    /// </summary>
    internal static SliceReadback SliceReadbackOf(long sequence, long readBack, long presented, bool playerOwes, long now, long publishedAt, long frequency) =>
        readBack == sequence ? SliceReadback.Ready
        : readBack > sequence || presented > sequence || playerOwes ? SliceReadback.Replaced
        : (now - publishedAt) * 1000 >= SliceReadbackMs * frequency ? SliceReadback.Overdue
        : SliceReadback.Waiting;

    private void WakePaused()
    {
        if (!_playing)
            _dirty.Set();
    }

    partial void SliceBurstTurn(bool playing)
    {
        var ask = Interlocked.Exchange(ref _sliceAsk, null);

        // Playing or in the 3D view: the ribbon is dormant, a strip in flight is dropped, and any burst is let go (the worker answers
        // nothing more).
        if (playing || IsExplodedForSlices)
        {
            if (_sliceReadback != 0)
                EndSliceReadback(retry: false);
            if (_slicePosted is not null)
                WithdrawSlices();
            return;
        }

        // A strip published on an earlier turn: polled, never waited on (this turn's ghost pause and seek were applied first).
        if (_sliceReadback != 0)
            PollSliceStrip();

        if (ask is { Request: null })
            WithdrawSlices();
        else if (ask is not null)
            PostSlices(ask);

        // Progressive (Pass 6.0B3): the core's answer posts every slot, so the core can show while the rest decode; every slot's answer
        // draws the whole strip, and each slot cached before that draws with the others cached (review F13). A new strip only with none in
        // flight and no seek or player picture owed (the player's scene would replace it at once).
        var idle = _sliceReadback == 0;
        if (_slicePosted is { } posted && _sliceTries < SliceStripTries)
        {
            if (_sliceVersion > 0)
                AdvanceSlices(posted, _client.SliceBurstReady(_sliceVersion), _client.SliceBurstDone(_sliceVersion));
            var now = Stopwatch.GetTimestamp();
            _sliceDrawing = SliceStripMask(_sliceReady, _sliceDrawnMask, AllSlots(posted), now, _sliceReadyAt, Stopwatch.Frequency);
            if (idle && _sliceDrawing != 0 && SliceStripDue(true, false, true, PlayerOwesPicture(), false, now, _sliceDrawnAt, Stopwatch.Frequency))
                DrawSliceStrip(posted);
        }
    }

    // The posted burst's answer: its slices cached so far (`burstReady`, review F13) count as the ask's slots at once, the first not drawn
    // yet starting the grace; once the core's burst is `done` every slot is posted (stage 2). Review F14: stage 2 is committed only once
    // that post took; a post that did not is tried again on later turns, SliceStripTries in all, then the ribbon is told (TakeSliceFailure).
    private void AdvanceSlices(SliceAsk ask, int burstReady, bool done)
    {
        var all = AllSlots(ask);
        var ready = SliceSlotsOf(done ? -1 : burstReady, _sliceBurstMask) & all;
        if ((ready & ~_sliceReady) != 0)
        {
            if ((_sliceReady & ~_sliceDrawnMask) == 0)
                _sliceReadyAt = Stopwatch.GetTimestamp();
            _sliceReady |= ready;
        }

        if (_sliceStage != 1 || !done)
            return;
        var version = PostBurst(ask, all);
        if (version > 0)
            (_sliceStage, _sliceVersion, _sliceBurstMask) = (2, version, all);
        else if (++_sliceTries >= SliceStripTries)
            Volatile.Write(ref _sliceFailed, ask.Ticket);
    }

    // Posts the slots of `mask` (left to right) as the newest burst; its version, 0 or less when not posted.
    private int PostBurst(SliceAsk ask, int mask)
    {
        var slots = ask.Request!.Slots;
        Span<double> times = stackalloc double[CompositorProtocol.MaxSliceSlots];
        var count = 0;
        for (var i = 0; i < Math.Min(slots.Count, times.Length); i++)
        {
            if ((mask & (1 << i)) != 0)
                times[count++] = slots[i].MediaSeconds;
        }

        return _client.PostSliceBurst(ask.SourceId, ask.PathHash, times[..count], ask.CellHeight);
    }

    // A seek not yet applied, or a player scene marked dirty (a seek, an edit, a resize) and not yet published.
    private bool PlayerOwesPicture() => SeekMailSlot.IsPending(ref _pendingSeekBits) || Volatile.Read(ref _sceneDirty) != 0;

    // The 3D view's planes are cached per plane (SceneRenderer.Exploded.cs): a flat strip scene would let small cards release them.
    private bool IsExplodedForSlices => _drawingExploded;

    // Posts an ask's core (the playhead's slots) first; a burst no longer than the core goes whole at once (stage 2).
    private void PostSlices(SliceAsk ask)
    {
        var slots = ask.Request!.Slots;
        var count = Math.Min(slots.Count, CompositorProtocol.MaxSliceSlots);
        var core = SliceCoreMask(count, CentreSlot(ask.Request));
        Span<double> times = stackalloc double[CompositorProtocol.MaxSliceSlots];
        var posted = 0;
        for (var i = 0; i < count; i++)
        {
            if ((core & (1 << i)) != 0)
                times[posted++] = slots[i].MediaSeconds;
        }

        _sliceVersion = _client.PostSliceBurst(ask.SourceId, ask.PathHash, times[..posted], ask.CellHeight);
        (_slicePosted, _sliceDrawnMask, _sliceTries) = (_sliceVersion > 0 ? ask : null, 0, 0);
        (_sliceStage, _sliceBurstMask, _sliceReady, _sliceReadyAt) = (core == AllSlots(ask) ? 2 : 1, core, 0, 0);
    }

    private void WithdrawSlices()
    {
        if (_slicePosted is not null || _sliceVersion != 0)
            _client.PostSliceBurst(-1, 0, [], 0);
        (_sliceVersion, _slicePosted, _sliceDrawnMask, _sliceTries) = (0, null, 0, 0);
        (_sliceStage, _sliceBurstMask, _sliceReady, _sliceReadyAt, _sliceLast) = (0, 0, 0, 0, null);
    }

    /// <summary>
    /// Publishes the posted burst's slots side by side as one read-back scene (pump thread; its frames are cached, so no exact-frame wait).
    /// Its readback is polled on later turns (<see cref="PollSliceStrip"/>), never waited on here, so no seek or picture queues behind it.
    /// </summary>
    private void DrawSliceStrip(SliceAsk ask)
    {
        var request = ask.Request!;
        var count = Math.Min(request.Slots.Count, CompositorProtocol.MaxSliceSlots);
        var (cellWidth, cellHeight) = (ask.CellWidth, ask.CellHeight);
        var (width, height) = (cellWidth * count, cellHeight);
        var mask = _sliceDrawing & AllSlots(ask);
        (_sliceReading, _sliceReadbackAt, _sliceReadingMask) = (ask, Stopwatch.GetTimestamp(), mask);
        try
        {
            var bytes = (long)width * height * 4;
            _client.EnsureReadback(bytes);
            _client.ClearScene();
            ref var scene = ref _client.Scene;
            (scene.CanvasWidth, scene.CanvasHeight, scene.OutputWidth, scene.OutputHeight) = (width, height, width, height);
            (scene.BackgroundR, scene.BackgroundG, scene.BackgroundB) = (0.17f, 0.17f, 0.19f);
            scene.ViewScale = 1;

            // The worker's clock stays at the player's playhead (the playhead's slot, else the middle one): no jump in its pre-roll.
            scene.PlayheadSeconds = request.Slots[CentreSlot(request)].SequenceSeconds;
            scene.Flags = FrameSceneHeader.FlagReadback;

            // Only cached slots are drawn (the worker never waits): a slot not cached yet stays the background until a later strip.
            var layers = 0;
            for (var i = 0; i < count; i++)
            {
                if ((mask & (1 << i)) == 0)
                    continue;
                ref var layer = ref _client.Layer(layers++);
                layer.ClipKey = SliceClipKey;
                (layer.SourceKind, layer.SourceId, layer.SourcePathHash, layer.MediaSeconds) = ((int)GpuSourceKind.Media, ask.SourceId, ask.PathHash, request.Slots[i].MediaSeconds);
                (layer.CropLeft, layer.CropTop, layer.CropRight, layer.CropBottom) = (0, 0, 1, 1);
                (layer.X, layer.Y, layer.Width, layer.Height) = (i * cellWidth, 0, cellWidth, cellHeight);
                (layer.AnchorX, layer.AnchorY, layer.Opacity) = (0.5f, 0.5f, 1);
                (layer.MaskResourceId, layer.LutResourceId, layer.CurveResourceId, layer.StillResourceId) = (-1, -1, -1, -1);
                layer.Flags = GpuLayerDescriptor.FlagVisible;
            }

            scene.ActiveLayerCount = layers;
            _sliceReadback = _client.Publish();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write("GPU engine: the Slice-Preview strip could not be drawn", ex);
            EndSliceReadback(retry: false, failed: true);
        }
    }

    /// <summary>
    /// The published strip's readback, looked at without waiting (pump thread, after the turn's ghost pause and seek): taken once read back;
    /// let go and tried again later once replaced (a seek arriving mid-readback re-dirties the player's scene at once); given up once
    /// overdue.
    /// </summary>
    private void PollSliceStrip()
    {
        ref var control = ref _client.Memory.Control;
        var sequence = _sliceReadback;
        var readBack = Volatile.Read(ref control.ReadbackSequence);
        switch (SliceReadbackOf(sequence, readBack, Volatile.Read(ref control.PresentedSequence), PlayerOwesPicture(), Stopwatch.GetTimestamp(),
            _sliceReadbackAt, Stopwatch.Frequency))
        {
            case SliceReadback.Ready:
            {
                var delivered = false;
                try
                {
                    delivered = TakeSliceStrip(sequence);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    AppLog.Write("GPU engine: the Slice-Preview strip could not be read back", ex);
                }
                finally
                {
                    EndSliceReadback(retry: false, failed: !delivered);
                }

                break;
            }

            case SliceReadback.Replaced:
                EndSliceReadback(retry: true);
                break;
            case SliceReadback.Overdue:
                EndSliceReadback(retry: false, failed: true);
                break;
        }
    }

    // Copies the strip read back (the worker's newest readback, so the copy waits for nothing) and hands it to the UI; false when no
    // pixels of the strip's size came back.
    private bool TakeSliceStrip(long sequence)
    {
        var ask = _sliceReading!;
        var request = ask.Request!;
        var count = Math.Min(request.Slots.Count, CompositorProtocol.MaxSliceSlots);
        var (width, height) = (ask.CellWidth * count, ask.CellHeight);
        var pixels = new byte[(long)width * height * 4];
        if (!_client.TryReadback(sequence, pixels, out var gotWidth, out var gotHeight, 0) || gotWidth != width || gotHeight != height)
            return false;

        // A progressive strip's cells not cached yet keep the previous strip's frames of the same file and size, as the ribbon showed
        // them (another file's frames never: they are cleared there, review F23), until a later strip brings their own.
        var mask = _sliceReadingMask;
        if (mask != (1 << count) - 1 && _sliceLast is { } last && last.Width == width && last.Height == height && last.CellWidth == ask.CellWidth
            && string.Equals(last.Request.Path, request.Path, StringComparison.OrdinalIgnoreCase) && last.Request.Stream == request.Stream)
            KeepCells(pixels, last.Pixels, width, height, ask.CellWidth, count, mask);

        var strip = new SlicePreviewStrip(ask.Ticket, request, pixels, width, height, ask.CellWidth, mask);
        _sliceLast = strip;
        Volatile.Write(ref _sliceStrip, strip);
        return true;
    }

    /// <summary>
    /// Ends the strip in flight (read back, replaced, overdue or failed): the burst it was drawn for counts as drawn only once its pixels
    /// were delivered (review F24). It is tried again after <see cref="SliceStripEveryMs"/> when replaced (<paramref name="retry"/>) or
    /// <paramref name="failed"/>, a failure counting towards <see cref="SliceStripTries"/> (then the ribbon is told). The player's own scene
    /// is published again.
    /// </summary>
    private void EndSliceReadback(bool retry, bool failed = false)
    {
        var (reading, readingMask) = (_sliceReading, _sliceReadingMask);
        (_sliceReadback, _sliceReading, _sliceReadingMask, _sliceDrawnAt) = (0, null, 0, Stopwatch.GetTimestamp());

        // A newer burst posted meanwhile is still owed its own strip; one replaced or failed is drawn again (its slots stay owed).
        if (ReferenceEquals(reading, _slicePosted))
        {
            if (!retry && !failed)
                _sliceDrawnMask = readingMask;
            if (failed && ++_sliceTries >= SliceStripTries && reading is not null)
                Volatile.Write(ref _sliceFailed, reading.Ticket);
        }

        // The player's own picture again (the strip scene is the worker's newest, or was replaced by a scene the player may still owe).
        InvalidateView();
    }
}
