using HandPegApp.Compositor.Dx12;
using System.Diagnostics;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;
using HandPegApp.Services.Audio;
using HandPegApp.Native;

namespace HandPegApp.Compositor;

/// <summary>
/// Live Encoded Preview (<see cref="FrameSceneHeader.FlagLoopback"/>): the player frame as the export encoder would produce it. The scene is
/// rendered once at canvas size (export framing: stretched, no player zoom; the loupe is drawn over the compare instead, magnifying the
/// compare picture via DrawLoupeView), converted to NV12 on the GPU (PSRgbToNv12, as in export), encoded with the export codec, rate control
/// and bitrate (<see cref="MfEncoderMft"/>), decoded (<see cref="MfDecoderMft"/>), and composited into the player output letterboxed like
/// the canvas (Shaders/Loopback.hlsl: encoded picture, split wipe, or difference x10).
/// <para>Created on the first scene that requests it and released on the first that does not (Law 2: nothing exists while off). Decoded
/// frame waits are bounded (10 ms playing, 120 ms paused, and only in the paused scene that submitted it; wipe or loupe drags take what is
/// ready and never wait, and the worker <see cref="Poll"/>s for the rest) and never hold the output keyed mutex: a late frame shows the last
/// returned pair, never a source beside another frame's encoding. Only device loss throws: a missing or failing transform becomes a state
/// (<see cref="ControlBlock.LoopbackState"/>) with the plain picture.</para>
/// </summary>
internal sealed unsafe class ExportLoopbackPreview(GpuDevice gpu, SceneRenderer renderer) : IDisposable
{
    /// <summary>Bounded decoded-frame waits: playing (the frame's turn) and paused (a representative key frame).</summary>
    public const int PlayingWaitMs = 10, PausedWaitMs = 120;

    // Paused frames drain the encoder (and decoder) immediately after submission so they show at once.
    private const int DrainAfterMs = 0;

    // Give up on a paused frame still in flight after this long (stops the worker's 2 ms polling).
    private const int GiveUpMs = 2000;

    // Give up on an encoder that returns no picture this long after its first frame, and try the next one.
    private const int FirstPictureGiveUpMs = 5000;

    // Source planes of recently submitted frames, keyed by sample time, so each decoded frame is shown beside its own source.
    private sealed class Source(GpuTexture luma, GpuTexture chroma) : IDisposable
    {
        public GpuTexture Luma { get; } = luma;
        public GpuTexture Chroma { get; } = chroma;
        public long Time = -1;
        public long HandedAt;

        public void Dispose()
        {
            Luma.Dispose();
            Chroma.Dispose();
        }
    }

    // High-resolution waitable timer for 1 ms wait steps (CREATE_WAITABLE_TIMER_HIGH_RESOLUTION; 0 when unsupported).
    private nint _tick = Kernel32.CreateWaitableTimerExW(0, 0, Kernel32.HighResolutionTimer, Kernel32.TimerAllAccess);

    private const int Sources = 4;
    private readonly Source?[] _sources = new Source?[Sources];
    private GpuTexture? _program;
    // READBACK-heap buffers the encoder planes are copied into (system-memory NV12 for the encoder, Section 8), at their footprints.
    // B5/F13 (Pass 6.0A4): two pairs: a playing frame's copy is queued in one (submitted, not waited) while the other's, the frame before
    // and finished on the GPU meanwhile, becomes the encoder's sample; paused frames copy into pair 0 and wait (Section 8). Pair 1 is made
    // on the first playing frame.
    private readonly nint[] _readLuma = new nint[2], _readChroma = new nint[2];
    private readonly ulong[] _readFence = new ulong[2];
    private readonly long[] _readTime = new long[2];
    private int _readNext, _readQueued = -1;
    private (ulong Luma, ulong Chroma) _readBytes;
    private PlacedSubresourceFootprint _lumaFootprint, _chromaFootprint;

    // F13: system-memory samples reused once the encoder has released them (the pool holds one reference to each; same size only).
    private const int SamplePoolSize = 3;
    private readonly nint[] _samplePool = new nint[SamplePoolSize];
    private uint _samplePoolBytes;
    private (int Width, int Height) _size;

    // Pass 6.1.1: same-LUID pure-D3D12 DXGI surface sharing ring (zero CPU readback when compositor and MFT share an adapter LUID).
    // v6.1.0 audit: a slot handed to the MFT (InFlight) is reusable or freeable only once BOTH the compositor's copy fence has passed AND
    // the MFT's final resource release (IMFD3D12SynchronizationObject::SignalEventOnFinalResourceRelease) has signaled: the MFT reads the
    // texture on its own queue, which the compositor fence never covers. The release is asked for only once the MFT has returned its sample
    // reference (or the encoder is gone), so every consumer has already enqueued its wait and release by then.
    internal sealed class SharedSurfaceSlot(Dx12Texture nv12, nint syncObject, nint sample) : IDisposable
    {
        public Dx12Texture Nv12 { get; } = nv12;
        public nint SyncObject = syncObject;
        public nint Sample = sample;
        public ulong FenceValue;

        // Handed to the MFT this cycle (EnqueueResourceReady done); cleared when its final release signals.
        public bool InFlight;

        // The release can never be observed (SignalEventOnFinalResourceRelease or the event failed): never reused, never freed.
        public bool Unobservable;

        // This cycle's manual-reset event handed to SignalEventOnFinalResourceRelease (0 = not asked yet). Closed only after it signaled:
        // a pending registration may still SetEvent it.
        public nint ReleaseEvent;

        // Stopwatch timestamp from which an unreleased slot counts towards quarantine (release asked, or owner gone); 0 = not started.
        public long ReleaseClock;

        // Freed only once released (InFlight false): the event, if any, has signaled and is already closed.
        public void Dispose()
        {
            Com.Release(ref Sample);
            Com.Release(ref SyncObject);
            Nv12.Dispose();
        }
    }

    private const int SharedSurfacePoolSize = 3;
    private readonly SharedSurfaceSlot?[] _sharedSurfaces = new SharedSurfaceSlot?[SharedSurfacePoolSize];
    private (int Width, int Height) _sharedSurfaceSize;
    private bool _surfaceSharingFailed;
    private bool _surfaceSharingActive;
    private int _sharedSurfaceFrames;
    private int _readbackFrames;

    // v6.1.0 audit: slots whose MFT release did not signal within SharedSurfaceReleaseTimeoutMs of being due (or can never be observed):
    // out of the ring, never reused, re-polled every shared frame and retired only once released. More than SharedSurfaceQuarantineCap
    // latches sharing off process-wide (Section 8's readback path); at teardown the rest get a bounded wait, then are leaked on purpose
    // (rooted in LeakedSharedSurfaces so no finalizer frees them) rather than freed under a live consumer.
    internal const int SharedSurfaceReleaseTimeoutMs = 2000, SharedSurfaceQuarantineCap = 6, SharedSurfaceDisposeWaitMs = 500;
    private readonly List<SharedSurfaceSlot> _quarantinedSurfaces = [];
    private static readonly List<SharedSurfaceSlot> LeakedSharedSurfaces = [];
    private static int s_sharedSurfaceReleaseStalled;

    /// <summary>v6.1.0 audit: an encoder once left more than <see cref="SharedSurfaceQuarantineCap"/> shared surfaces unreleased; sharing stays off in this process.</summary>
    internal static bool SharedSurfaceReleaseStalled => Volatile.Read(ref s_sharedSurfaceReleaseStalled) != 0;

    /// <summary>Shared surfaces quarantined for an unobserved MFT release (diagnostics and goldens).</summary>
    internal int QuarantinedSharedSurfaces => _quarantinedSurfaces.Count;

    /// <summary>
    /// Policy guard for Pass 6.1.1 same-LUID DXGI surface sharing: enabled ONLY when the hardware encoder runs on the
    /// exact same non-WARP adapter LUID as the compositor, takes 8-bit NV12, and accepted the D3D12 DXGI device manager
    /// (<c>MF_SA_D3D12_AWARE</c>). Cross-LUID encoders strictly stay on Section 8's system-memory NV12 path. Pure; goldens.
    /// <para>v6.1.0 audit: never on AMD (<paramref name="vendorId"/> == <see cref="VideoDecodePolicy.AmdVendor"/>: a bound manager makes AMF
    /// submit to VCN on the compositor's device outside <c>Dx12Device._vcnGate</c>, the RDNA 3 0x119 class) and never for a 10-bit export
    /// (<paramref name="tenBit"/>: the encoder may negotiate P010, which an 8-bit NV12 shared surface cannot feed).</para>
    /// </summary>
    internal static bool CanShareSameLuidSurface(long compositorLuid, long encoderLuid, bool isWarp, bool softwareEncoder, bool takesP010, bool encoderD3D12Aware,
        bool? envOverride = null, uint vendorId = 0, bool tenBit = false)
    {
        var enabled = envOverride ?? Environment.GetEnvironmentVariable("HANDPEG_LOOPBACK_SURFACE_SHARE") != "0";
        return enabled && !isWarp && !softwareEncoder && !takesP010 && !tenBit && encoderD3D12Aware && vendorId != VideoDecodePolicy.AmdVendor
               && compositorLuid != 0 && encoderLuid != 0 && compositorLuid == encoderLuid;
    }

    /// <summary>True when the active same-LUID encoder is receiving zero-readback DXGI surfaces directly in VRAM.</summary>
    public bool SurfaceSharingActive => _surfaceSharingActive;

    /// <summary>Frames submitted via same-LUID DXGI surface sharing vs CPU readback (diagnostics and goldens).</summary>
    public int SharedSurfaceFrames => _sharedSurfaceFrames;

    public int ReadbackFrames => _readbackFrames;

    // Export-size textures when the export size differs from the canvas (e.g. 720p export of a 1080p Sequence): the scaled scene, its NV12
    // planes (encoder input; canvas-size source planes are the RAW side) and staging at that size.
    private GpuTexture? _scaled, _encodeLuma, _encodeChroma;
    private (int Width, int Height) _encodedSize;

    // Last rendered scene (content stamp and whether all its video frames were exact), reused as-is when a paused frame is re-encoded for new
    // settings; and the settings stamp of the last encode.
    private long _renderedStamp = long.MinValue;
    private bool _renderedExact;
    private long _encodedSettingsStamp = long.MinValue;

    // Draining the encoder or decoder ends the stream: the next submitted frame must be a key frame.
    private bool _forceKeyNext;

    // Software encoder arguments read from the control block, and the version read.
    private string _softwareArguments = "";
    private int _argumentsVersion = -1;

    private ILoopbackEncoder? _encoder;
    private MfDecoderMft? _decoder;
    private LoopbackConfig _config;
    private bool _configured, _bypass;

    /// <summary>How long, ms, a changed tuning setting rests before a running encoder reopens with it (Pass 6.0B3 debounce).</summary>
    internal const int ReconfigureRestMs = 250;

    // The tuning change waiting to rest (null: none) and since when.
    private LoopbackConfig? _pendingConfig;
    private long _pendingSince;

    /// <summary>
    /// Whether <paramref name="next"/> differs from <paramref name="current"/> only in tuning: rate control, bitrate, quality, quality vs.
    /// speed or the software encoder's arguments (the encoder's input and card unchanged). Pure; goldens.
    /// </summary>
    internal static bool TuningOnly(in LoopbackConfig current, in LoopbackConfig next) =>
        next != current && next with
        {
            RateControl = current.RateControl,
            BitrateKbps = current.BitrateKbps,
            Quality = current.Quality,
            QualityVsSpeed = current.QualityVsSpeed,
            SoftwareArguments = current.SoftwareArguments,
        } == current;

    // F16: the card the editor's Encoded Preview offload pinned the encoder to (0: none; a change sets the encoder up again).
    private long _pinnedLuid;
    private ExportLoopbackState _state;
    private int _hresult;
    private string _name = "";

    // Encoders that failed or returned nothing (not retried for this codec), first-frame submit time (give-up clock), last failure HRESULT,
    // and the state last written to HandPeg.log.
    private readonly HashSet<string> _refused = new(StringComparer.Ordinal);
    private long _firstSubmit;
    private int _lastFailure;
    private (ExportLoopbackState State, int HResult, string Name) _logged;

    // Sample clock (frames submitted), newest submitted frame not yet returned, displayed pair, and the paused frame's key.
    private long _frames;
    private long _awaited = -1;
    private int _shown = -1, _newest = -1;
    private bool _shownDecoded, _bypassConfigured;
    private long _encodedStamp = long.MinValue;
    private bool _encodedExact, _playing;
    private int _late, _encodedCount;
    private float _roundTripMs;
    private bool _drained;

    // Whether this scene submitted a frame (only that scene waits in Collect), and the decoded-frame count at last render (a picture missing
    // an exact video frame re-renders only after more frames decode).
    private bool _submitted;
    private int _decodedAtRender = -1;

    /// <summary>True when a scene requests the loopback where supported: flat, letterboxed player picture without readback.</summary>
    public static bool Wants(in FrameSceneHeader header) =>
        (header.Flags & FrameSceneHeader.FlagLoopback) != 0 && (header.Flags & FrameSceneHeader.FlagLetterbox) != 0
        && (header.Flags & FrameSceneHeader.FlagReadback) == 0 && header.ViewMode == 0;

    // Size whose textures or render failed (0 x 0 when none): plain picture until the size changes.
    private (int Width, int Height) _failedSize;

    /// <summary>
    /// True when textures or render failed at this scene's size: the worker draws the plain player picture and keeps this instance only for
    /// its Failed state. A different canvas size retries.
    /// </summary>
    public bool Broken(in FrameSceneHeader header) => _failedSize.Width != 0 && _failedSize == RawSize(header);

    // Scene (RAW side) size: the canvas size, even, at most 8192 per side.
    private static (int Width, int Height) RawSize(in FrameSceneHeader header)
    {
        var (width, height) = ((Math.Max(header.CanvasWidth, 2) + 1) & ~1, (Math.Max(header.CanvasHeight, 2) + 1) & ~1);
        return (Math.Min(width, 8192), Math.Min(height, 8192));
    }

    // Encoded size: the export frame size, keeping the canvas aspect (ExportLoopbackSettings.EncodedSizeOf).
    private static (int Width, int Height) EncodedSize(in FrameSceneHeader header) =>
        ExportLoopbackSettings.EncodedSizeOf(header.CanvasWidth, header.CanvasHeight, header.LoopbackEncodedWidth, header.LoopbackEncodedHeight);

    /// <summary>
    /// True while a paused frame is awaited: the worker re-checks in 2 ms instead of 100 and <see cref="Poll"/>s. Stays true until Poll or
    /// <see cref="Collect"/> gives it up (<see cref="InFlight"/>), so the worker always gets the turn that gives up and redraws.
    /// </summary>
    public bool Pending => _awaited >= 0 && !_playing && Find(_awaited) >= 0;

    // A paused frame still in flight: awaited and submitted within the encoder's give-up time (2 s; 30 s for software encoders).
    private bool InFlight => Pending && Find(_awaited) is var index and >= 0
        && Stopwatch.GetElapsedTime(_sources[index]!.HandedAt).TotalMilliseconds < (_encoder?.GiveUpMs ?? GiveUpMs);

    /// <summary>
    /// Pre-output half of the frame: renders the scene at encoded size (only when it may have changed: playing, a new content stamp, or a
    /// paused frame that lacked an exact video frame after more frames decoded), keeps its NV12 planes and submits them to the encoder.
    /// Runs inside the worker's drawing window (decode lanes hold back).
    /// </summary>
    public void Render(ref ControlBlock control, in FrameSceneHeader header, ReadOnlySpan<GpuLayerDescriptor> layers, DecoderPool decoders)
    {
        _playing = header.IsPlaying != 0;
        _bypass = (header.LoopbackTestFlags & 1) != 0;
        _submitted = false;
        var (width, height) = RawSize(header);
        var (encodedWidth, encodedHeight) = EncodedSize(header);
        _failedSize = (0, 0);
        Configure(ref control, header, encodedWidth, encodedHeight);

        // An encoder that accepted frames but returned none: give up and try the codec's next encoder.
        if (_encoder is not null && _encodedCount == 0 && _firstSubmit != 0
            && Stopwatch.GetElapsedTime(_firstSubmit).TotalMilliseconds > Math.Max(FirstPictureGiveUpMs, _encoder.GiveUpMs))
        {
            Fail(unchecked((int)0x800705B4), $"waiting {Math.Max(FirstPictureGiveUpMs, _encoder.GiveUpMs)} ms for its first picture", tryNext: true);
            Configure(ref control, header, encodedWidth, encodedHeight);
        }

        // Re-encode when the picture or the export settings may have changed (a new stamp of either).
        var encode = _playing || _program is null || header.LoopbackContentStamp != _encodedStamp || header.LoopbackSettingsStamp != _encodedSettingsStamp
                     || (!_encodedExact && decoders.FramesDecoded != _decodedAtRender);
        if (!encode)
        {
            Publish(ref control);
            return;
        }

        // Export framing: canvas stretched to the scene size, no player zoom, pan or loupe. Texture allocation failures (e.g. an 8K canvas
        // on a low-VRAM GPU) or render failures become a state, never a throw: textures are released and the plain picture is drawn
        // (Broken) until the canvas size changes.
        int index;
        Source source;
        try
        {
            var made = EnsureTextures(width, height, encodedWidth, encodedHeight);

            // A paused frame re-encoded only for new export settings reuses the last rendered scene (no layer redrawn, so new settings show
            // as fast as the encoder responds). Playing, or a picture that may have changed, is redrawn.
            var redraw = made || _playing || header.LoopbackContentStamp != _renderedStamp
                         || (!_renderedExact && decoders.FramesDecoded != _decodedAtRender);
            if (redraw)
            {
                var flat = header;
                flat.Flags &= ~(FrameSceneHeader.FlagLetterbox | FrameSceneHeader.FlagLoopback);
                (flat.LoupeClipKey, flat.ViewScale, flat.ViewPanX, flat.ViewPanY) = (0, 1, 0, 0);

                // Count taken before rendering: a frame a lane finishes meanwhile (waking the worker) is drawn on that wake.
                var decoded = decoders.FramesDecoded;
                renderer.Render(flat, layers, _program!, width, height, raw: false);
                (_renderedStamp, _renderedExact, _decodedAtRender) = (header.LoopbackContentStamp, decoders.LastFrameExact, decoded);
            }

            (_encodedStamp, _encodedExact, _encodedSettingsStamp) = (header.LoopbackContentStamp, _renderedExact, header.LoopbackSettingsStamp);
            index = NextSource();
            source = _sources[index]!;
            _newest = index;
            renderer.ToNv12(_program!, source.Luma, source.Chroma);

            // Export size differs: scale the scene and convert to NV12 at that size for the encoder only.
            if (_scaled is not null)
            {
                renderer.Stretch(_program!, _scaled);
                renderer.ToNv12(_scaled, _encodeLuma!, _encodeChroma!);
            }

            source.Time = _frames * 10_000_000L * 1000 / FpsMilli(_config.Fps);
            source.HandedAt = Stopwatch.GetTimestamp();
            _frames++;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            ReleaseTextures();
            (_shown, _newest, _shownDecoded) = (-1, -1, false);
            _failedSize = (width, height);
            Fail(ex.Code, "the compare's textures or render");
            Publish(ref control);
            return;
        }

        if (_bypass)
        {
            // Golden-test codec bypass: the "decoded" picture is the source NV12 itself.
            (_shown, _shownDecoded, _awaited) = (index, true, -1);
            _state = ExportLoopbackState.Running;
            _encodedCount++;
        }
        else if (_encoder is not null && (_playing || _encodedExact) && !(_playing && _encoder.PausedOnly))
        {
            try
            {
                _encoder.SetQualityVsSpeed(_playing ? Math.Min(header.LoopbackQualityVsSpeed, 33) : header.LoopbackQualityVsSpeed);
                var (luma, chroma) = _scaled is not null ? (_encodeLuma!, _encodeChroma!) : (source.Luma, source.Chroma);

                // Pass 6.1.1: same-LUID D3D12-aware hardware encoders take a GPU-copied NV12 DXGI surface directly (zero CPU readback);
                // cross-LUID, WARP, software, P010 and non-D3D12-aware MFTs keep Section 8's double-buffered system-memory NV12 path.
                nint sample = 0;
                var time = source.Time;
                var wantSharedSurface = !_surfaceSharingFailed && !SharedSurfaceReleaseStalled
                    && CanShareSameLuidSurface(gpu.AdapterLuid, _encoder.Luid, gpu.IsWarp, softwareEncoder: _encoder.PausedOnly, _encoder.TakesP010, _encoder.AcceptsSharedDxgiSurface,
                        vendorId: gpu.VendorId, tenBit: _config.TenBit);
                if (wantSharedSurface)
                {
                    sample = TrySharedSurfaceSampleOf(luma, chroma, source.Time, out var permanentFailure);
                    if (sample != 0)
                    {
                        _surfaceSharingActive = true;
                        _sharedSurfaceFrames++;
                    }
                    else
                    {
                        if (permanentFailure)
                            _surfaceSharingFailed = true;
                        _surfaceSharingActive = false;
                    }
                }
                else
                {
                    _surfaceSharingActive = false;
                }

                // B5/F13: a playing frame queues its copy and hands the encoder the frame before (never a wait for its own GPU work; the
                // first playing frame hands nothing); a paused frame is copied, waited for and submitted at once.
                if (sample == 0)
                {
                    if (_playing)
                    {
                        sample = QueuedSampleOf(luma, chroma, source.Time, _encoder.TakesP010, out time);
                    }
                    else
                    {
                        _readQueued = -1;
                        (sample, time) = (SampleOf(luma, chroma, source.Time, _encoder.TakesP010), source.Time);
                    }

                    if (sample != 0)
                        _readbackFrames++;
                }

                if (sample != 0)
                {
                    _encoder.Submit(sample, forceKey: !_playing || _forceKeyNext);
                    _forceKeyNext = false;
                    if (_firstSubmit == 0)
                        _firstSubmit = Stopwatch.GetTimestamp();
                    _awaited = time;
                    (_drained, _submitted) = (false, true);

                    // Golden-test flag 2: the submitting scene does not wait either, so the frame returns only via Poll.
                    if ((header.LoopbackTestFlags & 2) != 0)
                        _submitted = false;
                }
            }
            catch (GpuException ex) when (!ex.IsDeviceLost)
            {
                Fail(ex.Code, "handing a frame to the encoder (ProcessInput)", tryNext: true);
            }
        }

        // No codec (unavailable, no loopback support, or failed), or a software encoder while playing (paused frames only): plain picture. A
        // paused picture still showing a stand-in frame is not encoded until the exact frame is drawn.
        if ((_encoder is null || (_playing && _encoder.PausedOnly)) && !_bypass)
            (_shown, _shownDecoded) = (index, false);
        Publish(ref control);
    }

    /// <summary>
    /// Bounded wait for the last submitted frame's decoded picture, paired with its source; the output is not held. When paused, only the
    /// submitting scene waits: others (wipe or loupe moved, same picture) take what is ready without waiting or draining; the worker's
    /// <see cref="Poll"/> draws the frame when it arrives.
    /// </summary>
    public void Collect(ref ControlBlock control)
    {
        if (_encoder is null || _awaited < 0)
            return;

        var started = Stopwatch.GetTimestamp();
        var budget = _playing ? PlayingWaitMs : _submitted ? PausedWaitMs : 0;
        var spins = 0;
        try
        {
            while (true)
            {
                var bitstream = _encoder.TryTakeOutput();
                if (bitstream != 0)
                {
                    try
                    {
                        Decode(bitstream);
                    }
                    finally
                    {
                        Com.Release(ref bitstream);
                    }

                    if (_awaited < 0 || _decoder is null)
                        break;
                    continue;
                }

                var waited = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (waited >= budget)
                    break;

                // Drain encoders that hold paused frames for look-ahead (Qualcomm's holds several).
                if (!_playing && !_drained && waited >= DrainAfterMs)
                    _drained = _encoder.Drain();

                // No hot spin: yield, then sleep 1 ms steps once the wait is long, on the high-resolution timer (the worker never raises
                // the system timer rate, so Sleep(1) would wake on the 15.6 ms tick, past a playing frame's 10 ms budget).
                if (++spins < 50)
                {
                    Thread.Yield();
                }
                else if (_tick != 0)
                {
                    var due = -(long)(Math.Clamp(budget - waited, 0.1, 1.0) * 10_000);
                    _ = Kernel32.SetWaitableTimer(_tick, &due, 0, 0, 0, 0);
                    _ = Kernel32.WaitForSingleObject(_tick, 2);
                }
                else if (_playing)
                {
                    Thread.Yield();
                }
                else
                {
                    Thread.Sleep(waited < budget - 2 ? 1 : 0);
                }
            }

            if (_awaited >= 0 && _playing)
            {
                // Deadline passed: keep the last pair on screen; the frame is still collected later and shown only if newest.
                _late++;
                _awaited = -1;
            }
            else if (_awaited >= 0 && !InFlight)
            {
                _awaited = -1;
            }
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            Fail(ex.Code, "taking the encoded frame back", tryNext: true);
        }

        Publish(ref control);
    }

    /// <summary>
    /// Between-scene check for a paused frame still in the encoder (worker thread, outside the drawing window, like <see cref="Collect"/>):
    /// decodes whatever the encoder has output without waiting. True when the displayed picture changed (newer decoded pair) or the frame was
    /// given up, so the scene is redrawn; false otherwise and nothing is drawn (avoids full redraws every 2 ms while a frame is in flight).
    /// </summary>
    public bool Poll()
    {
        if (_awaited < 0)
            return false;

        var before = (_shown, _shownDecoded, _decoder?.LastTime ?? -1, _state);
        try
        {
            // Look-ahead encoders release a paused frame only when drained: retry here if the submitting scene's Collect found it not
            // yet in the encoder; never blocks.
            if (!_playing && !_drained && _encoder is not null && Find(_awaited) is var awaited and >= 0
                && Stopwatch.GetElapsedTime(_sources[awaited]!.HandedAt).TotalMilliseconds >= DrainAfterMs)
                _drained = _encoder.Drain();

            while (_encoder?.TryTakeOutput() is { } bitstream and not 0)
            {
                try
                {
                    Decode(bitstream);
                }
                finally
                {
                    Com.Release(ref bitstream);
                }

                if (_awaited < 0 || _decoder is null)
                    break;
            }
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            Fail(ex.Code, "polling the encoder for its frame", tryNext: true);
            return true;
        }

        // Given up (or no codec left): draw once more and stop polling.
        if (_awaited >= 0 && (_encoder is null || !InFlight))
        {
            _awaited = -1;
            return true;
        }

        // Newer pair or new state (a decoder creation failure surfaces here and is published by the redraw).
        return (_shown, _shownDecoded, _decoder?.LastTime ?? -1, _state) != before;
    }

    /// <summary>Draws the compare into the output slot (claimed by the worker, OutputSlotGate), placed like the player's canvas.</summary>
    public void Draw(in FrameSceneHeader header, GpuTexture target, int width, int height)
    {
        var (x, y, scale) = SceneRenderer.Letterbox(header, width, height);
        var picture = (x, y, Math.Max(header.CanvasWidth, 1) * scale, Math.Max(header.CanvasHeight, 1) * scale);
        if (Pair() is not { } pair)
        {
            GpuFrame.Clear(gpu, target, 0, 0, 0, 1);
            return;
        }

        var mode = pair.Decoded ? Math.Clamp(header.LoopbackMode, 0, 2) : 0;
        var gain = header.LoopbackHeatGain > 0 ? header.LoopbackHeatGain : 10;
        renderer.DrawLoopbackCompare(pair.Luma, pair.Chroma, pair.DecodedLuma, pair.DecodedChroma, target, width, height, picture, mode, Math.Clamp(header.LoopbackWipeX, 0, 1), gain, 1);
    }

    /// <summary>
    /// Loupe view over the compare: the compare picture around the loupe point at <paramref name="scale"/> view pixels per canvas pixel,
    /// point-sampled (Loopback.hlsl, negative Params.w) so encoder blocking and ringing are magnified. Shows the encoded picture, or the
    /// gained difference in heatmap mode (split wipe shows the encoded side). False when no picture yet. Draws into the renderer's own view
    /// (SceneRenderer.LoupeFocus) before the output slot is drawn.
    /// </summary>
    public bool DrawLoupeView(in FrameSceneHeader header, GpuTexture target, int side, float pointX, float pointY, float scale)
    {
        if (Pair() is not { } pair || side <= 0 || !(scale > 0))
            return false;

        var picture = LoupePicture(side, pointX, pointY, scale, header.CanvasWidth, header.CanvasHeight);
        var mode = pair.Decoded && header.LoopbackMode == 2 ? 2 : 0;
        var gain = header.LoopbackHeatGain > 0 ? header.LoopbackHeatGain : 10;
        renderer.DrawLoopbackCompare(pair.Luma, pair.Chroma, pair.DecodedLuma, pair.DecodedChroma, target, side, side, picture, mode, 0, gain, -1);
        return true;
    }

    /// <summary>
    /// Picture rectangle in a <paramref name="side"/>-pixel loupe view, scaled by <paramref name="scale"/> about the point (canvas pixels)
    /// centred in the view. Pure; used by goldens.
    /// </summary>
    internal static (float X, float Y, float W, float H) LoupePicture(int side, float pointX, float pointY, float scale, int canvasWidth, int canvasHeight) =>
        (side / 2f - pointX * scale, side / 2f - pointY * scale, Math.Max(canvasWidth, 1) * scale, Math.Max(canvasHeight, 1) * scale);

    // Pair to display: paused, a new picture shows unencoded until its encoding returns (a seek never shows the previous frame); playing,
    // the last returned pair stays (never a source beside another frame's encoding). Null when none yet.
    private (GpuTexture Luma, GpuTexture Chroma, uint DecodedLuma, uint DecodedChroma, bool Decoded)? Pair()
    {
        var decoded = _shownDecoded && (_playing || _shown == _newest) && _shown >= 0 && _sources[_shown] is { } shown
            && (_bypass || _decoder?.LastTime == shown.Time);
        var index = decoded ? _shown : _newest;
        if (index < 0 || _sources[index] is not { } source)
            return null;

        var (decodedLuma, decodedChroma) = decoded && !_bypass && _decoder is not null
            ? (_decoder.LumaSrv, _decoder.ChromaSrv)
            : (source.Luma.SrvIndex, source.Chroma.SrvIndex);
        return (source.Luma, source.Chroma, decodedLuma, decodedChroma, decoded);
    }

    // ----- Codec -----

    // Encoder and decoder for the scene's settings: recreated when codec, rate control, bitrate, quality, frame rate or size change (a failed
    // setup is not retried until one does).
    private void Configure(ref ControlBlock control, in FrameSceneHeader header, int width, int height)
    {
        var codec = header.LoopbackCodec switch
        {
            1 => MfGuids.H264,
            2 => MfGuids.Hevc,
            3 => MfGuids.Av1,
            4 => MfGuids.Vp9,
            _ => Guid.Empty,
        };
        var fps = header.LoopbackFrameRate > 0 && float.IsFinite(header.LoopbackFrameRate) ? Math.Clamp(header.LoopbackFrameRate, 1, 1000) : 30;

        // Also preset (quality vs. speed), 10-bit, encoder family (which vendor's adapter) and software encoder arguments.
        var software = header.LoopbackFamily == ExportLoopbackSettings.FamilySoftware;
        var config = new LoopbackConfig(codec, width, height, fps, header.LoopbackRateControl, Math.Max(header.LoopbackBitrateKbps, 100), header.LoopbackQuality,
            Math.Clamp(header.LoopbackQualityVsSpeed, 0, 100), header.LoopbackTenBit != 0, header.LoopbackFamily, software ? SoftwareArguments(ref control) : "");

        // Pass 6.0B2 (F16 / A1-6): the hardware encoder is pinned to exactly the card the editor resolved for the active export encoder with
        // this configuration (MultiGpuControl.EncoderPinLuid: the Encoded Preview offload's eligible, unfaulted owner; 0 none), fed by Section
        // 8's system-memory NV12; the worker never looks a vendor's card up itself. The LUID the frames are consumed on is published.
        var vendor = ExportLoopbackSettings.VendorOf(header.LoopbackFamily);
        var pin = !software && vendor != 0 ? Volatile.Read(ref MultiGpuControl.Long(ref control, MultiGpuControl.EncoderPinLuid)) : 0;
        if (_configured && config == _config && _bypass == _bypassConfigured && pin == _pinnedLuid)
        {
            _pendingConfig = null;
            return;
        }

        // Pass 6.0B3: while playing, a tuning setting being dragged or typed (rate control, bitrate, quality, quality vs. speed, software
        // arguments) reopens the running encoder only once it rests ReconfigureRestMs: each reopen tears an MFT (or the FFmpeg pipe) down and
        // makes another, so reopening per slider step hitches playback and churns the hardware encoder. Paused, the new settings re-encode the
        // picture at once; codec, size, rate, family, 10-bit and card always apply at once.
        if (_playing && _configured && _state == ExportLoopbackState.Running && !_bypass && _bypass == _bypassConfigured && pin == _pinnedLuid
            && TuningOnly(_config, config))
        {
            var now = Stopwatch.GetTimestamp();
            if (_pendingConfig != config)
                (_pendingConfig, _pendingSince) = (config, now);
            if ((now - _pendingSince) * 1000 < ReconfigureRestMs * Stopwatch.Frequency)
                return;
        }

        _pendingConfig = null;
        _pinnedLuid = pin;

        CloseCodec();
        // New codec, family or software command: clear the refused list (the changed setting may be what failed).
        if (config.Codec != _config.Codec || config.Family != _config.Family || config.SoftwareArguments != _config.SoftwareArguments)
            _refused.Clear();
        _forceKeyNext = false;
        (_config, _configured, _bypassConfigured, _firstSubmit) = (config, true, _bypass, 0);
        (_frames, _awaited, _shown, _newest, _shownDecoded, _encodedStamp, _hresult, _late, _encodedCount, _roundTripMs) = (0, -1, -1, -1, false, long.MinValue, 0, 0, 0, 0);
        foreach (var slot in _sources)
        {
            if (slot is not null)
                slot.Time = -1;
        }

        if (_bypass)
        {
            (_state, _name) = (ExportLoopbackState.Running, "the test's bypass");
            return;
        }

        if (codec == Guid.Empty)
        {
            (_state, _name) = (ExportLoopbackState.Unsupported, "");
            return;
        }

        try
        {
            // The export's selected encoder: software via FFmpeg, else the hardware MFT on its family's adapter first.
            _encoder = software
                ? _refused.Count == 0 ? FfmpegLoopbackEncoder.Create(config, out _state) : null
                : MfEncoderMft.Create(gpu, config, header.LoopbackQualityVsSpeed, _refused, out _state, out _hresult, pin);
            _name = _encoder?.Name ?? "";

            // All of the codec's encoders already refused: keep the last failure (not "no encoder").
            if (_encoder is null && _refused.Count > 0 && _state == ExportLoopbackState.NoEncoder)
                (_state, _hresult) = (ExportLoopbackState.Failed, _lastFailure);
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            Fail(ex.Code, "setting the encoder up");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Fail(ex.HResult, "loading Media Foundation");
        }
    }

    // Software encoder arguments from the control block, read between two equal even versions (seqlock; never torn); the previous value
    // stands while the client is writing.
    private string SoftwareArguments(ref ControlBlock control)
    {
        var version = Volatile.Read(ref control.LoopbackArgumentsVersion);
        if (version == _argumentsVersion || (version & 1) != 0)
            return _softwareArguments;
        ReadOnlySpan<byte> field = control.LoopbackSoftwareArguments;
        var end = field.IndexOf((byte)0);
        var text = System.Text.Encoding.UTF8.GetString(end < 0 ? field : field[..end]);

        // Data loads must complete before the version re-check (ARM64 can reorder them past a plain acquire read).
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref control.LoopbackArgumentsVersion) != version)
            return _softwareArguments;
        (_softwareArguments, _argumentsVersion) = (text, version);
        return text;
    }

    // Feeds one bitstream sample to the decoder (created on first use, with the encoder's sequence header when available).
    private void Decode(nint bitstream)
    {
        if (_decoder is null)
        {
            _decoder = MfDecoderMft.Create(gpu, _config.Codec, _config.Width, _config.Height, _config.Fps, _encoder!.SequenceHeader(), out var state, out var hresult);
            if (_decoder is null)
            {
                (_state, _hresult, _awaited) = (state, hresult, -1);
                CloseCodec();
                return;
            }
        }

        var got = _decoder.Decode(bitstream);

        // Paused: drain a decoder holding the frame in its reorder buffer so it shows without waiting for a scrub or play; the next
        // submitted frame is then a key frame.
        if (!_playing && _awaited >= 0 && _decoder.LastTime != _awaited)
        {
            got |= _decoder.DrainHeld();
            _forceKeyNext = true;
        }

        if (!got)
            return;

        var time = _decoder.LastTime;
        var index = Find(time);
        if (index < 0 || _sources[index] is not { } source)
            return;

        _roundTripMs = (float)Stopwatch.GetElapsedTime(source.HandedAt).TotalMilliseconds;
        _encodedCount++;
        _state = ExportLoopbackState.Running;

        // Show only if newer than the displayed pair (late frames returning after a newer one are skipped).
        if (_shown < 0 || !_shownDecoded || _sources[_shown] is not { } shown || shown.Time <= time)
            (_shown, _shownDecoded) = (index, true);
        if (time == _awaited)
            _awaited = -1;
    }

    // ----- Same-LUID DXGI surface sharing (Pass 6.1.1: GPU-to-GPU NV12 copy into IMFSample, zero CPU readback) -----

    /// <summary>
    /// Wraps a D3D12 NV12 texture (<paramref name="nv12Texture"/>) and optional <see cref="MftGuids.D3D12SyncObject"/>
    /// into a Media Foundation <c>IMFSample</c> backed by <c>MFCreateDXGISurfaceBuffer</c> (0 on failure). Pure helper; goldens.
    /// </summary>
    internal static nint TryBuildSharedSurfaceSample(Dx12Texture nv12Texture, nint syncObject, long sampleTime, long duration)
    {
        nint sample = 0, buffer = 0, dxgiBuffer = 0;
        try
        {
            if (Mf.MFCreateSample(&sample) < 0 || sample == 0)
                return 0;
            if (Mf.CreateDxgiSurfaceBuffer(nv12Texture.Resource, 0, out buffer) < 0 || buffer == 0)
                return 0;
            if (syncObject != 0)
            {
                dxgiBuffer = Com.Query(buffer, MfIid.DxgiBuffer);
                if (dxgiBuffer != 0)
                    _ = Mf.DxgiBufferSetUnknown(dxgiBuffer, MftGuids.D3D12SyncObject, syncObject);
            }

            if (Mf.AddBuffer(sample, buffer) < 0)
                return 0;
            _ = Mf.SetSampleTime(sample, sampleTime);
            _ = Mf.SetSampleDuration(sample, duration);
            var built = sample;
            sample = 0;
            return built;
        }
        finally
        {
            Com.Release(ref dxgiBuffer);
            Com.Release(ref buffer);
            Com.Release(ref sample);
        }
    }

    // Copies the GPU luma and chroma planes straight into a pooled same-LUID D3D12 NV12 texture, signals its D3D12
    // synchronization object on the graphics queue, and returns an owned IMFSample reference (0 if unavailable).
    // v6.1.0 audit: a producer cycle (Reset) starts only on a fully released slot (RentSharedSurfaceSlot), and a failed Reset or
    // EnqueueResourceReady never hands the MFT a surface it could read before the copy lands (permanent failure: Section 8's readback).
    private nint TrySharedSurfaceSampleOf(GpuTexture lumaPlane, GpuTexture chromaPlane, long time, out bool permanentFailure)
    {
        permanentFailure = false;
        if (gpu.D3D12 is not { } d3d12)
        {
            permanentFailure = true;
            return 0;
        }

        var (width, height) = _encodedSize;
        if (_sharedSurfaceSize != (width, height))
        {
            ReleaseSharedSurfaces();
            _sharedSurfaceSize = (width, height);
        }

        var slot = RentSharedSurfaceSlot(d3d12, width, height, out permanentFailure);
        if (slot is null)
            return 0;
        if (Mf.D3D12SyncReset(slot.SyncObject) < 0)
        {
            permanentFailure = true;
            return 0;
        }

        var list = GpuFrame.List(gpu);
        GpuFrame.CopySource(gpu, lumaPlane);
        GpuFrame.CopySource(gpu, chromaPlane);
        slot.Nv12.Use(list, Dx12Usage.CopyDest);
        list.FlushBarriers();

        var srcY = new TextureCopyLocation { Resource = lumaPlane.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 0 };
        var dstY = new TextureCopyLocation { Resource = slot.Nv12.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 0 };
        list.List.CopyTextureRegion(&dstY, 0, 0, 0, &srcY, null);

        var srcUv = new TextureCopyLocation { Resource = chromaPlane.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 0 };
        var dstUv = new TextureCopyLocation { Resource = slot.Nv12.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 1 };
        list.List.CopyTextureRegion(&dstUv, 0, 0, 0, &srcUv, null);

        // Leave in COMMON so the MFT's queue can consume it on the same LUID without conflicting layout state.
        slot.Nv12.Use(list, Dx12Usage.Common);
        slot.FenceValue = GpuFrame.Submit(gpu);

        // Producer -> consumer GPU sync: the MFT's queue waits on this signal (queued after the copy) before it reads the surface.
        var commands = Com.Query(slot.SyncObject, MfIid.D3D12SyncCommands);
        var ready = commands != 0 && Mf.D3D12SyncEnqueueReady(commands, d3d12.Graphics.Pointer) >= 0;
        Com.Release(ref commands);
        if (!ready)
        {
            permanentFailure = true;
            return 0;
        }

        (slot.InFlight, slot.ReleaseClock) = (true, 0);
        var duration = 10_000_000L * 1000 / FpsMilli(_config.Fps);
        _ = Mf.SetSampleTime(slot.Sample, time);
        _ = Mf.SetSampleDuration(slot.Sample, duration);
        Com.AddRef(slot.Sample);
        return slot.Sample;
    }

    // A ring slot whose last cycle is fully released (MFT final release signaled, copy fence passed, sample back to the ring's one
    // reference), else a new slot in a free index, else null (all held by encoder lookahead: this frame reads back). v6.1.0 audit: an
    // in-flight slot overdue for its release moves to quarantine (its index is refilled); an unobservable one also latches sharing off for
    // this encoder (permanentFailure), as does a quarantine past SharedSurfaceQuarantineCap (process-wide).
    internal SharedSurfaceSlot? RentSharedSurfaceSlot(Dx12Device d3d12, int width, int height, out bool permanentFailure)
    {
        permanentFailure = PollQuarantinedSurfaces(teardown: false);
        if (permanentFailure)
            return null;

        var completed = d3d12.Graphics.Fence.Completed;
        var now = Stopwatch.GetTimestamp();
        for (var i = 0; i < SharedSurfacePoolSize; i++)
        {
            if (_sharedSurfaces[i] is not { } existing)
                continue;
            var released = SharedSurfaceReleased(existing, teardown: false);
            if (SharedSlotReusable(existing.InFlight, released, completed, existing.FenceValue, Com.RefCount(existing.Sample)))
                return existing;
            if (released || !SharedSlotOverdue(existing.Unobservable, existing.ReleaseClock, now, Stopwatch.Frequency))
                continue;

            _sharedSurfaces[i] = null;
            if (QuarantineSharedSurface(existing) || existing.Unobservable)
            {
                permanentFailure = true;
                return null;
            }
        }

        for (var i = 0; i < SharedSurfacePoolSize; i++)
        {
            if (_sharedSurfaces[i] is not null)
                continue;
            Dx12Texture? nv12 = null;
            nint sync = 0;
            try
            {
                nv12 = Dx12Texture.Create(d3d12, width, height, Dxgi12Format.Nv12, D3D12.ResourceFlagNone, Dx12Usage.Common, "HandPeg loopback shared NV12");

                // v6.1.0 audit: without a sync object there is no producer->consumer GPU sync and no observable MFT release: never share.
                var sample = Mf.TryCreateD3D12SyncObject(d3d12.DevicePointer, out sync) ? TryBuildSharedSurfaceSample(nv12, sync, 0, 0) : 0;
                if (sample == 0)
                {
                    Com.Release(ref sync);
                    nv12.Dispose();
                    permanentFailure = true;
                    return null;
                }

                var created = new SharedSurfaceSlot(nv12, sync, sample);
                _sharedSurfaces[i] = created;
                return created;
            }
            catch (GpuException ex) when (!ex.IsDeviceLost)
            {
                Com.Release(ref sync);
                nv12?.Dispose();
                permanentFailure = true;
                return null;
            }
        }

        // All pooled slots are currently held by encoder lookahead; skip surface sharing for this frame only.
        return null;
    }

    /// <summary>v6.1.0 audit: a shared slot may start a new producer cycle only when it is not in flight to the MFT (or its final release
    /// signaled), the compositor's copy fence passed, and the ring holds the sample's only reference. Pure; goldens.</summary>
    internal static bool SharedSlotReusable(bool inFlight, bool released, ulong completedFence, ulong slotFence, uint sampleReferences) =>
        (!inFlight || released) && completedFence >= slotFence && sampleReferences == 1;

    /// <summary>v6.1.0 audit: an unreleased shared slot goes to quarantine when its release can never be observed, or once
    /// <see cref="SharedSurfaceReleaseTimeoutMs"/> passed since it fell due (<paramref name="releaseClock"/>, 0 = not due yet). Pure; goldens.</summary>
    internal static bool SharedSlotOverdue(bool unobservable, long releaseClock, long now, long frequency) =>
        unobservable || (releaseClock != 0 && (now - releaseClock) * 1000 / Math.Max(frequency, 1) > SharedSurfaceReleaseTimeoutMs);

    // True once the slot's MFT use is over: never handed out this cycle, or its final-release event signaled (then closed). The release is
    // asked for (a fresh manual-reset event per cycle) only once the MFT returned its sample reference, or at teardown (the encoder is gone,
    // so no consumer can still register): asked any earlier, a consumer not yet waiting would see nothing outstanding and it would signal
    // before that consumer ever read the surface.
    private static bool SharedSurfaceReleased(SharedSurfaceSlot slot, bool teardown)
    {
        if (!slot.InFlight)
            return true;
        if (slot.Unobservable)
            return false;
        if (slot.ReleaseEvent == 0)
        {
            if (!teardown && Com.RefCount(slot.Sample) != 1)
                return false;
            var releaseEvent = Kernel32.CreateEventW(0, 1, 0, 0);
            if (releaseEvent == 0 || SignalOnFinalResourceRelease(slot.SyncObject, releaseEvent) < 0)
            {
                if (releaseEvent != 0)
                    _ = Kernel32.CloseHandle(releaseEvent);
                slot.Unobservable = true;
                return false;
            }

            slot.ReleaseEvent = releaseEvent;
            if (slot.ReleaseClock == 0)
                slot.ReleaseClock = Stopwatch.GetTimestamp();
        }

        if (Kernel32.WaitForSingleObject(slot.ReleaseEvent, 0) != 0)
            return false;
        _ = Kernel32.CloseHandle(slot.ReleaseEvent);
        (slot.ReleaseEvent, slot.ReleaseClock, slot.InFlight) = (0, 0, false);
        return true;
    }

    // IMFD3D12SynchronizationObject::SignalEventOnFinalResourceRelease (mfd3d12.h), through its vtable slot.
    private static int SignalOnFinalResourceRelease(nint syncObject, nint releaseEvent) =>
        ((delegate* unmanaged<nint, nint, int>)Com.Table(syncObject)[IMFD3D12SyncObjectSlot.SignalEventOnFinalResourceRelease])(syncObject, releaseEvent);

    // Out of the ring until released. True when more than SharedSurfaceQuarantineCap are overdue: sharing is latched off process-wide.
    private bool QuarantineSharedSurface(SharedSurfaceSlot slot)
    {
        _quarantinedSurfaces.Add(slot);
        var now = Stopwatch.GetTimestamp();
        var overdue = 0;
        foreach (var held in _quarantinedSurfaces)
        {
            if (SharedSlotOverdue(held.Unobservable, held.ReleaseClock, now, Stopwatch.Frequency))
                overdue++;
        }

        if (overdue == 0)
            return false;
        AppLog.WriteOnce("loopback-shared-surface-quarantine", FormattableString.Invariant(
            $"Live Encoded Preview: {(_name.Length > 0 ? _name : "the encoder")} has not released a shared NV12 surface {SharedSurfaceReleaseTimeoutMs} ms after it was due; it is quarantined (never reused or freed until released)."));
        if (overdue <= SharedSurfaceQuarantineCap)
            return false;
        if (Interlocked.Exchange(ref s_sharedSurfaceReleaseStalled, 1) == 0)
            AppLog.Write(FormattableString.Invariant($"Live Encoded Preview: {overdue} shared NV12 surfaces unreleased; same-LUID surface sharing is off for this session (system-memory NV12)."));
        return true;
    }

    // Retires every quarantined slot whose release completed (GpuFrame.Retire still honours the compositor fence). True when the quarantine
    // holds more than SharedSurfaceQuarantineCap overdue slots or sharing is already latched off.
    private bool PollQuarantinedSurfaces(bool teardown)
    {
        var now = Stopwatch.GetTimestamp();
        var overdue = 0;
        for (var i = _quarantinedSurfaces.Count - 1; i >= 0; i--)
        {
            var slot = _quarantinedSurfaces[i];
            if (SharedSurfaceReleased(slot, teardown))
            {
                _quarantinedSurfaces.RemoveAt(i);
                GpuFrame.Retire(gpu, slot);
            }
            else if (SharedSlotOverdue(slot.Unobservable, slot.ReleaseClock, now, Stopwatch.Frequency))
            {
                overdue++;
            }
        }

        return overdue > SharedSurfaceQuarantineCap || SharedSurfaceReleaseStalled;
    }

    // A resize, render failure or teardown: released slots retire behind the compositor fence; the rest wait in quarantine for their release
    // (never freed under the MFT's queue).
    private void ReleaseSharedSurfaces()
    {
        for (var i = 0; i < SharedSurfacePoolSize; i++)
        {
            if (_sharedSurfaces[i] is not { } slot)
                continue;
            _sharedSurfaces[i] = null;
            if (SharedSurfaceReleased(slot, teardown: false))
                GpuFrame.Retire(gpu, slot);
            else
                _ = QuarantineSharedSurface(slot);
        }

        _sharedSurfaceSize = (0, 0);
    }

    // The encoder is closed: in-flight slots fall due now (no new consumer can register), so a stray reference cannot pin them forever.
    private void StartSharedSurfaceReleaseClocks()
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var slot in _sharedSurfaces)
        {
            if (slot is { InFlight: true, ReleaseClock: 0 })
                slot.ReleaseClock = now;
        }

        foreach (var slot in _quarantinedSurfaces)
        {
            if (slot is { InFlight: true, ReleaseClock: 0 })
                slot.ReleaseClock = now;
        }
    }

    // Teardown (encoder already disposed): a bounded wait for the quarantined releases, then the rest are leaked on purpose (rooted, so no
    // finalizer frees them either) instead of being freed while the MFT's queue may still read them.
    private void DrainQuarantinedSurfaces()
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * SharedSurfaceDisposeWaitMs / 1000;
        while (true)
        {
            _ = PollQuarantinedSurfaces(teardown: true);
            nint waitOn = 0;
            foreach (var slot in _quarantinedSurfaces)
            {
                if (slot.ReleaseEvent != 0)
                {
                    waitOn = slot.ReleaseEvent;
                    break;
                }
            }

            var left = (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (waitOn == 0 || left <= 0)
                break;
            _ = Kernel32.WaitForSingleObject(waitOn, (uint)Math.Min(left, 50));
        }

        if (_quarantinedSurfaces.Count == 0)
            return;
        lock (LeakedSharedSurfaces)
            LeakedSharedSurfaces.AddRange(_quarantinedSurfaces);
        AppLog.Write(FormattableString.Invariant(
            $"Live Encoded Preview: {_quarantinedSurfaces.Count} shared NV12 surface(s) not released by the encoder within {SharedSurfaceDisposeWaitMs} ms of teardown; kept alive on purpose (never freed under a live consumer)."));
        _quarantinedSurfaces.Clear();
    }

    /// <summary>Shared surfaces deliberately kept alive at teardown because their MFT release never signaled (goldens).</summary>
    internal static int LeakedSharedSurfaceCount
    {
        get
        {
            lock (LeakedSharedSurfaces)
                return LeakedSharedSurfaces.Count;
        }
    }

    // Copies the encoder planes into a system-memory NV12 sample: Y rows then UV rows at encoded width, through readback buffers (waits on
    // the GPU here, as the encoder takes system memory: Section 8, no texture shared across GPUs). For 10-bit encoders, P010 with each 8-bit
    // value in the top bits of 16 (the scene is 8-bit, so nothing is lost or invented).
    private nint SampleOf(GpuTexture lumaPlane, GpuTexture chromaPlane, long time, bool p010)
    {
        CopyOut(0, lumaPlane, chromaPlane);
        GpuFrame.Finish(gpu);
        return Fill(0, time, p010);
    }

    // B5/F13 (Pass 6.0A4): a playing frame: its copy goes into the next readback pair and is submitted without a wait; the pair queued by
    // the frame before (a frame old, normally finished: a bounded wait otherwise) becomes the sample, with its time. 0 when none was queued.
    private nint QueuedSampleOf(GpuTexture lumaPlane, GpuTexture chromaPlane, long time, bool p010, out long sampleTime)
    {
        var slot = _readNext;
        _readNext ^= 1;
        EnsureReadback(slot);
        CopyOut(slot, lumaPlane, chromaPlane);
        (_readFence[slot], _readTime[slot]) = (GpuFrame.Submit(gpu), time);
        var previous = _readQueued;
        _readQueued = slot;
        sampleTime = previous >= 0 && previous != slot ? _readTime[previous] : -1;
        if (sampleTime < 0)
            return 0;
        if (_readFence[previous] != 0 && !GpuFrame.Dx12(gpu).Graphics.Fence.Wait(_readFence[previous], 10000))
        {
            gpu.CheckAlive();
            throw new GpuException(Com.WaitTimeout, "Waiting for the loopback readback");
        }

        return Fill(previous, sampleTime, p010);
    }

    private void CopyOut(int slot, GpuTexture lumaPlane, GpuTexture chromaPlane)
    {
        var list = GpuFrame.List(gpu);
        GpuFrame.CopySource(gpu, lumaPlane);
        lumaPlane.Dx12!.CopyTo(list, _readLuma[slot]);
        GpuFrame.CopySource(gpu, chromaPlane);
        chromaPlane.Dx12!.CopyTo(list, _readChroma[slot]);
    }

    private void EnsureReadback(int slot)
    {
        if (_readLuma[slot] == 0)
            _readLuma[slot] = gpu.CreateReadbackBuffer(_readBytes.Luma, "loopback Y");
        if (_readChroma[slot] == 0)
            _readChroma[slot] = gpu.CreateReadbackBuffer(_readBytes.Chroma, "loopback UV");
    }

    // F13: a pooled sample whose only reference is the pool's (the encoder released it), else a new one, kept when the pool has room. The
    // caller owns the reference returned (the encoder's Submit takes it).
    private nint RentSample(uint bytes)
    {
        if (bytes != _samplePoolBytes)
        {
            ReleaseSamplePool();
            _samplePoolBytes = bytes;
        }

        foreach (var pooled in _samplePool)
        {
            if (pooled != 0 && Com.RefCount(pooled) == 1)
            {
                Com.AddRef(pooled);
                return pooled;
            }
        }

        var sample = MfEncoderMft.Sample(bytes);
        for (var i = 0; i < SamplePoolSize; i++)
        {
            if (_samplePool[i] == 0)
            {
                Com.AddRef(sample);
                _samplePool[i] = sample;
                break;
            }
        }

        return sample;
    }

    // The pool's references go (a sample the encoder still holds lives until it releases it).
    private void ReleaseSamplePool()
    {
        for (var i = 0; i < SamplePoolSize; i++)
            Com.Release(ref _samplePool[i]);
        _samplePoolBytes = 0;
    }

    // The readback pair's planes as one system-memory sample at the encoder's negotiated layout (the copy into the pair has finished).
    private nint Fill(int slot, long time, bool p010)
    {
        var (width, height) = _encodedSize;
        var sampleSize = p010 ? 2 : 1;

        // Pass 6.0A4 (dogfooding): rows at the encoder's negotiated stride and chroma after its rows (QuickSync H.264 sheared at the width).
        var (negotiatedStride, negotiatedRows) = _encoder?.InputLayout ?? (0, 0);
        var stride = Math.Max(negotiatedStride, width * sampleSize);
        var lumaRows = Math.Max(negotiatedRows, height);
        var bytes = (uint)((long)stride * lumaRows * 3 / 2);
        var sample = RentSample(bytes);
        nint buffer = 0;
        try
        {
            MfEncoderMft.Check(Mf.GetBufferByIndex(sample, 0, out buffer), "IMFSample::GetBufferByIndex");
            MfEncoderMft.Check(Mf.Lock(buffer, out var data, out _), "IMFMediaBuffer::Lock");
            try
            {
                Com.Check(new D3D12ResourceRef(_readLuma[slot]).Map(false, out var luma), "Map loopback (Y)");
                try
                {
                    var rows = (byte*)luma + (long)_lumaFootprint.Offset;
                    for (var y = 0; y < height; y++)
                        CopyRow(rows + (long)y * _lumaFootprint.RowPitch, data + (long)y * stride, width, p010);
                }
                finally
                {
                    new D3D12ResourceRef(_readLuma[slot]).Unmap();
                }

                Com.Check(new D3D12ResourceRef(_readChroma[slot]).Map(false, out var chroma), "Map loopback (UV)");
                try
                {
                    var rows = (byte*)chroma + (long)_chromaFootprint.Offset;
                    var start = data + (long)stride * lumaRows;
                    for (var y = 0; y < height / 2; y++)
                        CopyRow(rows + (long)y * _chromaFootprint.RowPitch, start + (long)y * stride, width, p010);
                }
                finally
                {
                    new D3D12ResourceRef(_readChroma[slot]).Unmap();
                }
            }
            finally
            {
                _ = Mf.Unlock(buffer);
            }

            MfEncoderMft.Check(Mf.SetCurrentLength(buffer, bytes), "IMFMediaBuffer::SetCurrentLength");
            var duration = 10_000_000L * 1000 / FpsMilli(_config.Fps);
            _ = Mf.SetSampleTime(sample, time);
            _ = Mf.SetSampleDuration(sample, duration);
            return sample;
        }
        catch
        {
            Com.Release(ref sample);
            throw;
        }
        finally
        {
            Com.Release(ref buffer);
        }
    }

    /// <summary>Copies a row of 8-bit samples as-is, or (P010) shifted into the top of 16 bits. Pure; used by goldens.</summary>
    internal static void CopyRow(byte* from, byte* to, int count, bool p010)
    {
        if (!p010)
        {
            Buffer.MemoryCopy(from, to, count, count);
            return;
        }

        var wide = (ushort*)to;
        for (var i = 0; i < count; i++)
            wide[i] = (ushort)(from[i] << 8);
    }

    private static long FpsMilli(double fps) => Math.Max((long)Math.Round(fps * 1000), 1000);

    // Failure: plain picture, logged to HandPeg.log. With tryNext the failed encoder is refused for this codec and the next scene sets up the
    // next one (when none remain, the failure stands).
    private void Fail(int hresult, string stage, bool tryNext = false)
    {
        var encoder = _name;
        (_state, _hresult, _awaited, _lastFailure) = (ExportLoopbackState.Failed, hresult, -1, hresult);
        CloseCodec();
        var next = tryNext && encoder.Length > 0 && _refused.Add(encoder);
        if (next)
            _configured = false;
        AppLog.Write(FormattableString.Invariant(
            $"Live Encoded Preview: {stage} failed (0x{hresult:X8}) with {(encoder.Length > 0 ? encoder : "no encoder")}{(next ? "; the next encoder of the codec is tried" : "")}."));
    }

    private void CloseCodec()
    {
        _decoder?.Dispose();
        _encoder?.Dispose();
        (_decoder, _encoder, _firstSubmit) = (null, null, 0);
        _shownDecoded = false;
        _surfaceSharingFailed = false;
        _surfaceSharingActive = false;
        StartSharedSurfaceReleaseClocks();
    }

    // ----- Textures -----

    // Scene textures at its size, plus export-size textures when different; true when anything was recreated (the scene must be redrawn).
    private bool EnsureTextures(int width, int height, int encodedWidth, int encodedHeight)
    {
        if (_program is not null && _size == (width, height) && _encodedSize == (encodedWidth, encodedHeight))
            return false;
        ReleaseTextures();
        (_size, _encodedSize) = ((width, height), (encodedWidth, encodedHeight));
        _program = gpu.CreateTexture(width, height, DxgiFormat.B8G8R8A8Unorm, renderTarget: true);
        for (var i = 0; i < Sources; i++)
            _sources[i] = new Source(gpu.CreateTexture(width, height, DxgiFormat.R8Unorm, renderTarget: true), gpu.CreateTexture(width / 2, height / 2, DxgiFormat.R8G8Unorm, renderTarget: true));
        if ((encodedWidth, encodedHeight) != (width, height))
        {
            _scaled = gpu.CreateTexture(encodedWidth, encodedHeight, DxgiFormat.B8G8R8A8Unorm, renderTarget: true);
            _encodeLuma = gpu.CreateTexture(encodedWidth, encodedHeight, DxgiFormat.R8Unorm, renderTarget: true);
            _encodeChroma = gpu.CreateTexture(encodedWidth / 2, encodedHeight / 2, DxgiFormat.R8G8Unorm, renderTarget: true);
        }

        var (encodeLuma, encodeChroma) = _scaled is not null ? (_encodeLuma!, _encodeChroma!) : (_sources[0]!.Luma, _sources[0]!.Chroma);
        (_lumaFootprint, _readBytes.Luma) = encodeLuma.Dx12!.Footprint();
        (_chromaFootprint, _readBytes.Chroma) = encodeChroma.Dx12!.Footprint();
        EnsureReadback(0);
        (_readQueued, _readNext) = (-1, 0);
        (_shown, _newest, _shownDecoded, _awaited) = (-1, -1, false, -1);
        _renderedStamp = long.MinValue;
        return true;
    }

    // Slot for the next frame: the oldest, never the displayed pair.
    private int NextSource()
    {
        var best = -1;
        for (var i = 0; i < Sources; i++)
        {
            if (i == _shown)
                continue;
            if (best < 0 || _sources[i]!.Time < _sources[best]!.Time)
                best = i;
        }

        return best;
    }

    // Slot holding this sample time's frame; -1 when evicted.
    private int Find(long time)
    {
        for (var i = 0; i < Sources; i++)
        {
            if (time >= 0 && _sources[i] is { } source && source.Time == time)
                return i;
        }

        return -1;
    }

    // Every texture and readback buffer goes once no submitted list uses it (a resize or a render failure mid-frame; teardown).
    private void ReleaseTextures()
    {
        GpuFrame.Retire(gpu, _program);
        _program = null;
        GpuFrame.Retire(gpu, _scaled);
        GpuFrame.Retire(gpu, _encodeLuma);
        GpuFrame.Retire(gpu, _encodeChroma);
        (_scaled, _encodeLuma, _encodeChroma) = (null, null, null);
        _renderedStamp = long.MinValue;
        for (var i = 0; i < Sources; i++)
        {
            GpuFrame.Retire(gpu, _sources[i]);
            _sources[i] = null;
        }

        for (var i = 0; i < _readLuma.Length; i++)
        {
            GpuFrame.RetireBuffer(gpu, ref _readLuma[i]);
            GpuFrame.RetireBuffer(gpu, ref _readChroma[i]);
        }

        (_readQueued, _readNext) = (-1, 0);
        ReleaseSamplePool();
        ReleaseSharedSurfaces();
    }

    // ----- Status -----

    private void Publish(ref ControlBlock control)
    {
        // Log each new state to HandPeg.log and breadcrumbs: what the ENCODED pill shows, and why.
        if ((_state, _hresult, _name) != _logged)
        {
            _logged = (_state, _hresult, _name);
            var codec = _config.Codec == MfGuids.H264 ? "H.264" : _config.Codec == MfGuids.Hevc ? "HEVC" : _config.Codec == MfGuids.Av1 ? "AV1"
                : _config.Codec == MfGuids.Vp9 ? "VP9" : "no codec";
            var line = FormattableString.Invariant(
                $"Live Encoded Preview: {_state}{(_hresult != 0 ? $" (0x{_hresult:X8})" : "")}, {codec} {_config.Width}x{_config.Height}{(_config.TenBit ? " 10-bit" : "")} ({ExportLoopbackSettings.FamilyShort(_config.Family)}), encoder {(_name.Length > 0 ? _name : "none")}{(_encoder is { OnAskedCard: false } ? " (a stand-in)" : "")}, compositor LUID 0x{gpu.AdapterLuid:X}.");
            AppLog.Write(line);
            GpuNativeBreadcrumbs.Mark("Loopback", line);
        }

        control.LoopbackOnAskedCard = _encoder is { OnAskedCard: false } ? 0 : 1;
        control.LoopbackPausedOnly = _encoder is { PausedOnly: true } ? 1 : 0;
        control.LoopbackState = (int)_state;
        control.LoopbackHResult = _hresult;
        control.LoopbackRoundTripMs = _roundTripMs;
        control.LoopbackFramesEncoded = _encodedCount;
        Volatile.Write(ref MultiGpuControl.Long(ref control, MultiGpuControl.EncoderLuid), _encoder?.Luid ?? 0); // F16: where they were encoded
        control.LoopbackLateFrames = _late;
        control.LoopbackCodecsAvailable = _state == ExportLoopbackState.Running && !_bypass
            ? _config.Codec == MfGuids.H264 ? 1 : _config.Codec == MfGuids.Hevc ? 2 : _config.Codec == MfGuids.Vp9 ? 8 : 4 : 0;
        if (!CompositorSharedMemory.ReadString(control.LoopbackEncoderName).Equals(_name, StringComparison.Ordinal))
            CompositorSharedMemory.WriteString(control.LoopbackEncoderName, _name);
    }

    /// <summary>Releases transforms and textures (nothing of the loopback survives being turned off).</summary>
    public void Dispose()
    {
        CloseCodec();
        ReleaseTextures();
        DrainQuarantinedSurfaces(); // v6.1.0 audit: after the encoder is gone (CloseCodec) and the ring moved to quarantine (ReleaseTextures)
        _configured = false;
        if (_tick != 0)
        {
            _ = Kernel32.CloseHandle(_tick);
            _tick = 0;
        }
    }
}
