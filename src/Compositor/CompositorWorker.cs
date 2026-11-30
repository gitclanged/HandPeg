using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.Cache;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Compositor.Storage;
using HandPegApp.Services;
using Microsoft.Win32.SafeHandles;
using HandPegApp.Native;
using static HandPegApp.Native.Kernel32;

namespace HandPegApp.Compositor;

/// <summary>
/// HandPeg.exe --compositor-worker &lt;base name&gt; &lt;adapter&gt; [--standby &lt;n&gt;] [--ffmpeg &lt;path&gt; --ffprobe &lt;path&gt;]: the
/// out-of-process GPU compositor (the FFmpeg paths are for decoder fallback). A driver crash, TDR or decoder fault takes down only this
/// process; HandPeg (CompositorClient) starts another and loses at most a frame.
/// <para>Opens the client's control plane, creates its device, shaders and three shared output textures, then renders whenever the
/// client publishes a scene (or requests a redraw): newest scene only, never queued. Exits when the client exits, on request, or on
/// device loss (<see cref="CompositorProtocol.DeviceLostExitCode"/>).</para>
/// <para>A standby (--standby n) waits holding only a started runtime until the client signals its take-over event, then becomes the
/// worker: respawn after a crash costs a device and a frame, not a process start.</para>
/// <para>Releases memory on client request (tab deactivated: a counted trim that also empties the frame cache on unified memory or
/// low-VRAM GPUs) and on its own after 30 s idle: <see cref="TrimMemory"/>, then <see cref="GiveBack"/> (for requested trims only after a
/// quiet period, so a burst of tab switches pays once).</para>
/// </summary>
public static unsafe partial class CompositorWorker
{
    public const string Argument = "--compositor-worker";

    /// <summary>Options naming the FFmpeg and ffprobe used when Media Foundation cannot decode (each followed by a path).</summary>
    public const string FfmpegOption = "--ffmpeg", FfprobeOption = "--ffprobe";

    /// <summary>Command-line value following <paramref name="option"/>; empty when absent.</summary>
    internal static string OptionValue(string[] args, string option)
    {
        var at = Array.IndexOf(args, option);
        return at > 0 && at + 1 < args.Length ? args[at + 1] : "";
    }

    public static int Run(string[] args)
    {
        // Driver or decoder faults end the process silently (no "stopped working" dialog) and empty-drive access fails instead of
        // prompting; HandPeg detects the exit and takes over (SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX).
        _ = SetErrorMode(0x0001 | 0x0002);
        if (args.Length < 3)
            return CompositorProtocol.BadControlPlaneExitCode;

        // Pass 6.0B2: an isolated Track 2+ decode worker on a secondary / integrated GPU (CompositorWorker.Turbo.cs, Wave 1 seam).
        if (RoleOf(args) == CompositorWorkerRole.CrossAdapterDecode)
        {
            var crossAdapterExit = CompositorProtocol.BadControlPlaneExitCode;
            RunCrossAdapterDecode(args, ref crossAdapterExit);
            return crossAdapterExit;
        }

        var baseName = args[1];
        var adapter = int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ? index : -1;
        var standbyAt = Array.IndexOf(args, "--standby");
        var standby = standbyAt > 0 && standbyAt + 1 < args.Length && int.TryParse(args[standbyAt + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : -1;

        // HandPeg's FFmpeg (DependencyUpdater, AppSettings.FfmpegPath) for streams MF cannot decode (FfmpegVideoDecoder); only
        // probed when such a stream is opened.
        FfmpegVideoDecoder.FfmpegPath = OptionValue(args, FfmpegOption);
        FfmpegVideoDecoder.FfprobePath = OptionValue(args, FfprobeOption);

        using var shared = CompositorSharedMemory.Open(baseName);
        if (shared is null)
            return CompositorProtocol.BadControlPlaneExitCode;

        // Unhandled exceptions (e.g. from a decode lane, which deliberately has no catch-all) end the process. Log the stack first and
        // write the one-line client note naming the exception and throwing frame (replacing the start-up adapter text). CreateNoWindow
        // and SetErrorMode hide the CLR's own report, so this is the only record.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is not Exception unhandled)
                return;
            AppLog.Write("Compositor worker: unhandled exception", unhandled);
            Note(shared, FaultLine(unhandled));
        };

        using var client = OpenProcess(Synchronize, false, shared.Control.ClientPid);
        if (client.IsInvalid)
            return 0;
        using var clientExit = new ProcessHandleWait(client);

        if (standby >= 0)
        {
            using var takeOver = new EventWaitHandle(false, EventResetMode.AutoReset, CompositorProtocol.TakeOverEvent(baseName, standby));
            if (WaitHandle.WaitAny([takeOver, clientExit]) != 0)
                return 0;
        }

        // MF and D3D need an MTA; Main's thread is STA.
        var exitCode = 0;
        var thread = new Thread(() => exitCode = Work(shared, adapter, clientExit)) { Name = "Compositor", IsBackground = false };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        return exitCode;
    }

    private static int Work(CompositorSharedMemory shared, int adapter, WaitHandle clientExit)
    {
        using var session = new CompositorSession();
        _session = session;
        var clock = Stopwatch.StartNew();
        ref var control = ref shared.Control;
        control.WorkerPid = Environment.ProcessId;
        NextGenControl.ResetWorkerWords(ref control); // Pass 6.0A5: a restarted worker inherits no capability, ring slot or bound swap chain
        MultiGpuControl.ResetWorkerWords(ref control); // Pass 6.0B2: nor any adopted frame, scrub plan or counter (the editor's words stay)
        ResetTurbo();
        Volatile.Write(ref control.WorkerState, (int)CompositorWorkerState.Starting);

        GpuDevice? gpu = null;
        ShaderLibrary? shaders = null;
        DecoderPool? decoders = null;
        ResourceCache? resources = null;
        SceneRenderer? renderer = null;
        OutputRing? outputs = null;
        ExportLoopbackPreview? loopback = null;
        Dx12Streamer? streamer = null;
        Dx12Scopes? scopes = null;
        try
        {
            _ = Com.CoInitializeEx(0, Com.CoInitMultithreaded);
            MfVideoDecoder.Beat = () => Interlocked.Increment(ref shared.Control.Heartbeat);
            using var wake = EventWaitHandle.OpenExisting(CompositorProtocol.WakeEvent(shared.BaseName));
            Volatile.Write(ref session.ScopesWake, wake);
            using var presented = EventWaitHandle.OpenExisting(CompositorProtocol.FrameEvent(shared.BaseName));

            gpu = GpuDevice.Create(adapter);
            control.RenderBackend = (int)gpu.Backend;
            gpu.D3D12?.Publish(ref control);
            ApplyDecodeLanes(ref control, gpu); // Pass 6.0B2 (F17): before any decoder picks its queue

            // Pass 6.0A3: output slots are synchronized by the generation's shared output fence and OutputSlotGate's claims (no keyed mutex).
            control.OutputSyncKind = (int)GpuOutputSync.Fence;
            shaders = new ShaderLibrary(gpu);
            decoders = new DecoderPool(gpu, shared);
            session.Decoders = decoders; // v6.1.0 audit: the session disposes it before the cross-adapter inbox (TeardownDecodersAndInbox)
            resources = new ResourceCache(gpu, shared);
            _exactResources = resources;
            session.ExactBeat = () => Interlocked.Increment(ref shared.Control.Heartbeat);
            renderer = new SceneRenderer(gpu, shaders, decoders, resources);
            control.AdapterLuid = gpu.AdapterLuid;
            control.AdapterIndex = gpu.AdapterIndex;
            control.IsSoftwareDevice = gpu.IsWarp ? 1 : 0;
            control.UnifiedMemory = gpu.UnifiedMemory ? 1 : 0;
            Note(shared, $"{gpu.AdapterName}{(gpu.IsWarp ? " (WARP)" : "")}, {shaders.Count} shaders");
            Volatile.Write(ref control.WorkerState, (int)CompositorWorkerState.Ready);
            if (Environment.GetEnvironmentVariable(Dx12Probe.Variable) == "1")
                Dx12Probe.Start(gpu.AdapterLuid, gpu.IsWarp);

            var redraw = true;
            var first = true;
            var budget = long.MinValue;
            // Perf sweep (6.0): 3, the graphics fence's signal that the oldest readback ring copy landed (ArmReadbackWake).
            WaitHandle[] waits = [wake, clientExit, decoders.FramesArrived, ReadbackLanded];

            // Counted requests issued before this worker started are already satisfied (it holds nothing).
            var clearsSeen = Volatile.Read(ref control.ClearRequests);
            Volatile.Write(ref control.ClearsDone, clearsSeen);
            var trimsSeen = Volatile.Read(ref control.TrimRequests);
            Volatile.Write(ref control.TrimsDone, trimsSeen);

            // Idle tracking: last activity (scene, hints, playback, lane decoding) and whether memory was trimmed since. Memory stats
            // are published every 2 s (Settings readout, goldens).
            var hintsSeen = Volatile.Read(ref control.HintsVersion);
            var askedLast = Stopwatch.GetTimestamp();
            var idleTrimmed = false;
            var nextPublish = 0L;

            // A requested trim awaiting its final GiveBack phase (deferred until quiet), and whether a new scene arrived after it (another
            // tab activated, whose working set GiveBack would discard).
            var giveBackWaiting = false;
            var sceneAfterTrim = false;

            // The 3D path warmed once (Q2, 5.6.2B): see ExplodedWarmDue.
            var explodedWarmed = false;

            // Pass 6.0A5: the next-gen capabilities are probed once, after the first composite.
            var nextGenProbed = false;
            while (true)
            {
                // A decode lane stuck in a driver for 8 s stops the heartbeat; the client takes over at 10 s.
                if (!decoders.LaneStuckFor(8))
                    Interlocked.Increment(ref control.Heartbeat);
                if (decoders.LaneFault is { } fault)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(fault);
                switch ((CompositorCommand)Interlocked.Exchange(ref control.Command, 0))
                {
                    case CompositorCommand.SimulateDeviceLost:
                        throw new GpuException(Com.DeviceRemoved, "A simulated device removal");
                    case CompositorCommand.SimulateCrash:
                        Environment.Exit(unchecked((int)0xC0000005)); // crash-like exit code without a Windows error report
                        break;
                    case CompositorCommand.Shutdown:
                        Volatile.Write(ref control.WorkerState, (int)CompositorWorkerState.Exiting);
                        return 0;
                    case CompositorCommand.Redraw:
                        redraw = true;
                        break;
                    case CompositorCommand.ClearCache:
                        decoders.Cache.Clear();
                        nextPublish = 0;
                        break;
                }

                // Counted clear, then trim, between frames before taking the next scene. The trim is acknowledged only after its final
                // phase and memory publish (GiveBack, below), so a reader seeing it done reads the released memory.
                var clears = Volatile.Read(ref control.ClearRequests);
                if (clears != clearsSeen)
                {
                    clearsSeen = clears;
                    decoders.Cache.Clear();
                    Volatile.Write(ref control.ClearsDone, clears);
                    nextPublish = 0;
                }

                var trims = Volatile.Read(ref control.TrimRequests);
                if (trims != trimsSeen)
                {
                    trimsSeen = trims;
                    TrimSources(ref control, gpu, decoders, asked: true);
                    (giveBackWaiting, sceneAfterTrim, idleTrimmed, nextPublish) = (true, false, true, Stopwatch.GetTimestamp() + PublishMemoryTicks);
                }

                // Client cache budget and seek hints (Instant Seek): applied on change without drawing a frame.
                var requested = Volatile.Read(ref control.CacheBudgetRequest);
                if (requested != budget)
                    decoders.Cache.SetBudget(budget = requested);
                decoders.TakeHints();
                decoders.Tidy();
                decoders.Cache.CheckWindowsBudget(Stopwatch.GetTimestamp());

                var slot = shared.TakeLatest(out var isNew);
                sceneAfterTrim |= giveBackWaiting && isNew;
                ref var header = ref shared.SceneHeader(slot);

                // Read before the draw clears redraw: a turn that draws a new or redrawn scene asks for no slices.
                var sliceQuiet = !isNew && !redraw;
                if ((isNew || redraw) && header.FrameSequenceNumber > 0 && header.CanvasWidth > 0 && header.CanvasHeight > 0)
                {
                    redraw = false;
                    var started = Stopwatch.GetTimestamp();
                    // Pass 6.0B2 Scrub Turbo: a new scene is planned (velocity gate, dwell, occlusion) before it draws; a redraw keeps its plan.
                    // Pass 6.0.3: and its streams (striped layers left to healthy lanes, live tile decode divisors, decode lanes for many videos).
                    if (isNew)
                    {
                        PlanTurbo(shared, slot, decoders, started);
                        PlanStreamsFor(shared, slot, decoders);
                    }
                    // Pass 6.0B2: completed Track 2+ handoffs reach the cache before the draw resolves its layers (no-op unless enabled).
                    _ = CrossAdapterTurn(shared, decoders);
                    RenderScene(shared, slot, gpu, renderer, decoders, ref outputs, ref loopback);
                    control.LastFrameCpuMs = (float)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    PublishCounters(ref control, decoders);
                    PublishTurbo(ref control);
                    PublishDecodeLanes(ref control, gpu);
                    if (decoders.LastError.Length > 0)
                        Note(shared, decoders.LastError);
                    if (first)
                    {
                        control.StartupMs = (float)clock.Elapsed.TotalMilliseconds;
                        first = false;
                    }

                    presented.Set();

                    // Pass 6.0A, after the first composite (Law 1: dstorage.dll and the scopes kernels never load before it), on a D3D12
                    // device: GPU packs streamed to VRAM (DirectStorage, else the copy queue) and the async-compute scopes.
                    // Pass 6.1.1: attach SmartRenderCache + Dx12Streamer to SceneRenderer after Frame 1 (zero disk I/O before Frame 1).
                    if (streamer is null && gpu.D3D12 is { } d3d12)
                    {
                        streamer = new Dx12Streamer(d3d12);
                        _ = streamer.StartAfterFirstFrame();
                        resources.Streamer = streamer;
                        renderer.Streamer = streamer;
                        renderer.RenderCache ??= new SmartRenderCache();
                    }

                    streamer?.Publish(ref control);
                    if (scopes is not null)
                        Volatile.Write(ref control.AsyncComputeDispatches, scopes.Dispatches);

                    // Pass 6.0A5, after the first composite (Law 1): the next-gen paths the device offers, each with its fallback
                    // (NextGenControl.Capabilities; the decode lanes add their AV1 / VP9 bits themselves).
                    if (!nextGenProbed)
                    {
                        nextGenProbed = true;
                        NextGenControl.Publish(ref control, FusedKernels.Capabilities(renderer.Fused) | ProbePresent(gpu));
                        Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.CapabilitiesProbed), 1);
                    }
                }

                // B11 (Pass 6.0A4): the scopes (two bounded self-test waits, two PSO compiles) are made on the first scopes request, never on
                // the render thread right after Frame 1. F7: served on the turn RequestScopes wakes (a paused viewer needs no redraw), Frame 1 first.
                // F12: the UI process asks through the control block (CompositorClient.RequestScopes, which also pulses the wake event).
                if (!first && scopes is null && (Volatile.Read(ref session.ScopesWanted) || Volatile.Read(ref control.ScopesRequested) != 0)
                    && gpu.D3D12 is { } scopesDevice)
                    scopes = Dx12Scopes.Create(scopesDevice);

                // The Slice-Preview burst (Pass 5.7.1): taken after the visible scene has registered its decode demands (TakeLatest,
                // RenderScene). Its slices are asked for only on a quiet turn whose picture is exact (no visible frame still owed), so a
                // newly arrived seek or play start always goes first.
                SliceBurstTurn(ref control, decoders, sliceQuiet && decoders.LastFrameExact);

                // B4 (Pass 6.0A5): readback slots whose GPU copy has landed are published (CompositorWorker.Readback.cs).
                DrainReadbacks(shared, gpu, wait: false);

                // Pass 6.0B2 (opt-in Multi-GPU): Track 2+ frames a secondary worker handed across; a picture that missed one draws again.
                if (CrossAdapterTurn(shared, decoders) && !decoders.LastFrameExact)
                    redraw = true;

                // Publish decoder counters every turn, drawn or not (pre-roll decodes between frames; readers must not wait for the next
                // frame to see them).
                control.DecoderOpens = decoders.Opens;
                control.DecoderSeeks = decoders.Seeks;
                control.DecodedFrames = decoders.FramesDecoded;
                (control.Stretches, control.LateLandings, control.MissingFrames) = (decoders.Stretches, decoders.LateLandings, decoders.MissingFrames);

                // Frames after the displayed one that play start waits for (GpuPreviewEngine.PlayStartReady); polled tightly while missing.
                var ahead = decoders.NextFramesReady();
                control.PresentedAhead = ahead ? 1 : 0;

                // Idle trim: paused with no scene, hint or decode for IdleTrimSeconds, release everything but cached frames (seeks stay
                // instant) once, then redraw so working textures are recreated while paused rather than on the first played frame. Skipped
                // while the Live Encoded Preview is on (its redraw is an encode).
                var now = Stopwatch.GetTimestamp();
                var hints = Volatile.Read(ref control.HintsVersion);
                if (isNew || hints != hintsSeen || decoders.Playing)
                    (hintsSeen, askedLast, idleTrimmed) = (hints, now, false);
                else if (decoders.BusyLanes > 0)
                    askedLast = now;
                if (IdleTrimDue(now, askedLast, idleTrimmed, loopback is not null))
                {
                    TrimMemory(ref control, gpu, decoders, renderer, asked: false);
                    _ = decoders.WaitDisposalsIdle(500);
                    GiveBack(ref control, gpu, decoders.Cache);
                    gpu.D3D12?.Pipelines.Save(); // F14: what the session compiled survives a later abnormal end
                    control.IdleTrims++;
                    (idleTrimmed, redraw, nextPublish) = (true, true, now + PublishMemoryTicks);
                }

                // The player's worker warms the 3D path once, quiet after its first flat frames, so the first 3D open in a session does not
                // pay the driver's first-draw shader builds (87 ms on the Adreno X1-85, ~2 ms on an RX 7900 XTX). Never while playing, with
                // the Live Encoded Preview on, or for strip, export and test clients (TabParkingRequest 1 is the player).
                if (!explodedWarmed && !first && ExplodedWarmDue(now, askedLast, decoders.Playing, loopback is not null))
                {
                    explodedWarmed = true;
                    if (Volatile.Read(ref control.TabParkingRequest) == 1 && header.ViewMode == 0 && header.FrameSequenceNumber > 0
                        && header.CanvasWidth > 0 && header.CanvasHeight > 0 && header.ActiveLayerCount > 0)
                    {
                        // Like a frame, it owns the device: decode lanes hold back. A failure is logged, never fatal (the 3D view just opens cold).
                        var count = Math.Clamp(header.ActiveLayerCount, 0, CompositorProtocol.MaxLayers);
                        decoders.Drawing(true);
                        try
                        {
                            renderer.WarmExploded(header, MemoryMarshal.CreateReadOnlySpan(ref shared.Layer(slot, 0), count));
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException && ex is not GpuException { IsDeviceLost: true })
                        {
                            AppLog.Write("Compositor worker: the 3D warm-up failed", ex);
                        }
                        finally
                        {
                            decoders.Drawing(false);
                        }
                    }
                }

                // F14 (Pass 6.0A4): the player's worker, once after Frame 1 on a turn that does not play, compiles the static compute
                // pipelines on a background thread and saves the library after them, so a first-use pass never compiles cold in playback.
                if (session.PipelineWarm is null && !first && !decoders.Playing && Volatile.Read(ref control.TabParkingRequest) == 1
                    && gpu.D3D12 is { } warmDevice)
                    session.PipelineWarm = Dx12PipelineCache.WarmStatic(warmDevice);

                // Final phase of a requested trim (must not penalize rapid tab switching): release driver memory and compact the heap once
                // the worker has been quiet for GiveBackQuietMs and nothing plays. IDXGIDevice3::Trim costs tens of ms (75 ms on Adreno X1-85
                // after a 1080p tab), which each switch and the new tab's first frames would pay; a burst of switches releases once at its end.
                // Then acknowledge all trims requested meanwhile. If a new scene arrived after the trim (another tab activated, playback
                // likely), its working set and driver allocations belong to that tab: keep them for the idle trim; otherwise release all now.
                if (giveBackWaiting && GiveBackDue(now, askedLast, decoders.Playing))
                {
                    if (!sceneAfterTrim)
                    {
                        _ = decoders.WaitDisposalsIdle(500);
                        ReleaseWorkingSet(gpu, decoders, renderer, asked: true);
                        GiveBack(ref control, gpu, decoders.Cache);
                    }

                    gpu.D3D12?.Pipelines.Save(); // F14: saved on a quiet requested trim too (no-op when nothing new was compiled)
                    Volatile.Write(ref control.TrimsDone, trimsSeen);
                    (giveBackWaiting, nextPublish) = (false, now + PublishMemoryTicks);
                }

                if (now >= nextPublish)
                {
                    PublishMemory(ref control, decoders.Cache);
                    nextPublish = now + PublishMemoryTicks;
                }

                gpu.CheckAlive();
                // A paused Live Encoded Preview frame still in the encoder: re-check in 2 ms and draw when it returns.
                var pending = loopback?.Pending == true && ExportLoopbackPreview.Wants(header);
                var streaming = resources.Streaming || renderer.RenderCacheStreaming;
                var others = pending ? 2 : streaming ? 2 : session.Held ? 16 : SliceBurstOutstanding ? SliceBurstPollMs : ahead || !decoders.Playing ? 100 : 4;
                var woke = WaitHandle.WaitAny(waits, TurboWait(ReadbacksInFlight ? ReadbackWaitMs(_ringDeferred, ArmReadbackWake(gpu), others) : others));
                if (woke == 1)
                    return 0;

                // Pass 6.0B2 Scrub Turbo: key-frame-only scrubbing rested its adaptive 35-50 ms dwell: draw the exact frame now.
                if (TurboSnapDue(Stopwatch.GetTimestamp()))
                    redraw = true;
                // Redraw only once the paused frame has returned and decoded, or was given up (not a full redraw with an encoder wait every
                // 2 ms while a wipe or loupe is dragged).
                if (pending && loopback!.Poll())
                    redraw = true;

                // A streamed texture or render-cache tile landed (or fell back): redraw the scene with it.
                if (streaming && (resources.StreamsLanded() || renderer.PollRenderCacheStreams()))
                    redraw = true;

                // A frame missing from the last picture was decoded (Instant Seek): redraw the same scene with it.
                if ((woke == 2 && !decoders.LastFrameExact) || session.Held)
                    redraw = true;

                // B4 (Pass 6.0A5): a readback the ring deferred (its slots unacknowledged) is drawn again once the client acknowledged one.
                if (TakeReadbackRedraw())
                    redraw = true;
            }
        }
        catch (GpuException ex) when (ex.IsDeviceLost)
        {
            control.LastError = ex.Code;
            AppLog.Write("Compositor worker: device lost", ex);
            Note(shared, FaultLine(ex));
            Volatile.Write(ref control.WorkerState, (int)CompositorWorkerState.DeviceLost);
            return CompositorProtocol.DeviceLostExitCode;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            control.LastError = ex is GpuException gpuFault ? gpuFault.Code : ex.HResult;
            AppLog.Write("Compositor worker failed", ex);
            Note(shared, FaultLine(ex));
            Volatile.Write(ref control.WorkerState, (int)CompositorWorkerState.Failed);
            return 1;
        }
        finally
        {
            Volatile.Write(ref session.ScopesWake, null); // F7: `wake` is disposed with this frame
            // Every queue idle (bounded) before what drew goes; what is retired meanwhile, every recorder and upload buffer go last.
            // v6.1.0 audit: the verdict (idle, or the device gone) decides whether what the GPU may still touch is freed or quarantined.
            session.GpuDrained = gpu?.D3D12 is not { } d3d12 || d3d12.CaptureRemoval() < 0 || d3d12.WaitIdle(2000);
            // F14: the warm-up thread uses the device and its pipeline cache; a thread that did not stop keeps them (ThreadStop).
            var warmStopped = session.PipelineWarm is not { } warm || ThreadStop.Join(warm, 5000, "Compositor worker");
            session.PipelineWarm = null;
            loopback?.Dispose();
            session.P010Picture?.Dispose();
            session.P010Picture = null;
            DrainReadbacks(shared, gpu, wait: true); // B4 (Pass 6.0A5): copies already submitted still reach the client
            ReleaseReadback(gpu);
            // v6.1.0 audit: a ring ReleaseReadback kept (deferred, or still filling) goes before the GPU: disposed, or quarantined after a
            // timed-out drain (never freed by session.Dispose under a disposed, live or hung device).
            _ = session.TeardownRing();
            DisposePresent(); // C (Pass 6.0A5): the worker's swap chain goes before the output ring it presented
            outputs?.Dispose();
            RetireRings(gpu, all: true);
            renderer?.Dispose();
            // v6.1.0 audit: the decoders before the cross-adapter inbox: DecoderPool.Dispose drains FrameCache's cross-adapter uploader, whose
            // copies read the inbox's shared heaps and buffers; decoders that did not stop (or a timed-out drain) quarantine the inbox.
            session.Decoders ??= decoders;
            _ = session.TeardownDecodersAndInbox();
            resources?.Dispose();
            scopes?.Dispose();
            streamer?.Dispose();
            shaders?.Dispose();
            if (gpu is not null && warmStopped && (decoders?.DisposedCleanly ?? true))
            {
                GpuFrame.Release(gpu);
                gpu.Dispose();
            }

            session.Dispose();
            _session = null;
        }
    }

    /// <summary>The frame cache's counters, for diagnostics and tools\SeekBench.</summary>
    private static void PublishCounters(ref ControlBlock control, DecoderPool decoders)
    {
        control.PresentedExact = decoders.LastFrameExact ? 1 : 0;
        control.CacheHits = decoders.CacheHits;
        control.CacheMisses = decoders.CacheMisses;
        if (!decoders.LastFrameExact)
            control.ApproximatePresents++;
        PublishCache(ref control, decoders.Cache);
        control.LastExactLatencyMs = decoders.LastExactLatencyMs;
        control.WorstExactLatencyMs = decoders.WorstExactLatencyMs;
        control.BusyDecodeThreads = decoders.BusyLanes;
        control.PredictedHits = decoders.PredictedHits;
        control.Evictions = decoders.Cache.Evictions;
    }

    // ----- Memory release -----

    /// <summary>Idle time (paused, no activity) before the worker releases everything but cached frames, seconds.</summary>
    internal const int IdleTrimSeconds = 30;

    /// <summary>Quiet seconds (no scene, hint, playback or decode) before the player's worker warms the 3D path (once per worker).</summary>
    internal const int ExplodedWarmSeconds = 2;

    /// <summary>True when the one-shot 3D warm-up may run: quiet for <see cref="ExplodedWarmSeconds"/>, not playing, no Live Encoded Preview. Pure.</summary>
    internal static bool ExplodedWarmDue(long now, long askedLast, bool playing, bool loopbackOn) =>
        !playing && !loopbackOn && now - askedLast > ExplodedWarmSeconds * Stopwatch.Frequency;

    /// <summary>
    /// True when the idle trim is due: no activity (scene, hint, playback or decode) for more than <see cref="IdleTrimSeconds"/> since
    /// <paramref name="askedLast"/> (Stopwatch ticks), not already trimmed, and the Live Encoded Preview off (<paramref name="loopbackOn"/>:
    /// the post-trim redraw would be an encode).
    /// </summary>
    internal static bool IdleTrimDue(long now, long askedLast, bool idleTrimmed, bool loopbackOn) =>
        !idleTrimmed && !loopbackOn && now - askedLast > IdleTrimSeconds * Stopwatch.Frequency;

    /// <summary>Quiet time required before a requested trim's final phase (<see cref="GiveBack"/>), ms.</summary>
    internal const int GiveBackQuietMs = 250;

    /// <summary>
    /// True when a requested trim's final phase may run: no activity (scene, hint or decode) for <see cref="GiveBackQuietMs"/> since
    /// <paramref name="askedLast"/> (Stopwatch ticks) and not <paramref name="playing"/> (a blocking pass during playback would make a
    /// frame late).
    /// </summary>
    internal static bool GiveBackDue(long now, long askedLast, bool playing) =>
        !playing && now - askedLast >= GiveBackQuietMs * Stopwatch.Frequency / 1000;

    // Periodic memory publish interval when nothing else publishes (Stopwatch ticks: 2 s).
    private static readonly long PublishMemoryTicks = 2 * Stopwatch.Frequency;

    /// <summary>Publishes frame cache usage and limits (bytes, frames, adaptive budget maximum, ceiling and steps).</summary>
    private static void PublishCache(ref ControlBlock control, FrameCache cache)
    {
        control.CacheBytes = cache.Bytes;
        control.CacheBudgetBytes = cache.BudgetBytes;
        control.CacheBudgetCap = cache.CapReason;
        control.CachedFrames = cache.Count;
        control.CacheFreeBytes = cache.FreeBytes;
        control.CacheMaximumBytes = cache.MaximumBytes;
        control.CacheCeilingBytes = cache.CeilingBytes;
        control.CacheGrowSteps = cache.GrowSteps;
    }

    /// <summary>Publishes private bytes and cache sizes for readers between frames (every 2 s and after a clear or trim).</summary>
    private static void PublishMemory(ref ControlBlock control, FrameCache cache)
    {
        PublishCache(ref control, cache);
        Volatile.Write(ref control.WorkerPrivateBytes, PrivateBytes());
    }

    /// <summary>
    /// True when a trim empties the frame cache. Background tabs stay warm: a requested trim (<paramref name="asked"/>, tab deactivated)
    /// keeps frames so the reactivated tab finds its playhead frames immediately, unless free RAM (AvailPhys) is below the floor
    /// (<paramref name="memoryShort"/>) and the frames live in system RAM (unified memory or low VRAM; a large VRAM cache,
    /// FrameCache.BigCard, keeps them within the DXGI budget). The idle trim never empties it.
    /// </summary>
    internal static bool TrimEmptiesCache(bool asked, bool bigCard, bool memoryShort) => asked && !bigCard && memoryShort;

    /// <summary>Free RAM (AvailPhys) floor below which a deactivated tab empties the cache (matches MainWindow.AvailableFloorBytes).</summary>
    internal const long AvailableFloorBytes = 2560L << 20;

    /// <summary>
    /// Releases everything beyond cached frames, between frames on the worker thread (requested via <see cref="ControlBlock.TrimRequests"/>
    /// when <paramref name="asked"/>, or idle): retires released sources (decoders disposed; frames parked with a large cache, else
    /// forgotten), empties the cache when <see cref="TrimEmptiesCache"/> says, drops the cache free list and frames retired while drawn, pool
    /// free textures, renderer textures kept between frames (SceneRenderer.ReleaseIdleTextures; frame-to-frame history only when asked, so
    /// the idle redraw matches what is shown), and readback staging/planes and the HDR export picture (recreated on demand): a few ms.
    /// Then publishes memory. Returning memory to Windows is <see cref="GiveBack"/>'s job.
    /// </summary>
    private static void TrimMemory(ref ControlBlock control, GpuDevice gpu, DecoderPool decoders, SceneRenderer renderer, bool asked)
    {
        TrimSources(ref control, gpu, decoders, asked);
        ReleaseWorkingSet(gpu, decoders, renderer, asked);
        RetireRings(gpu, all: false);
        PublishMemory(ref control, decoders.Cache);
    }

    /// <summary>
    /// Immediate first phase of a trim (all a requested trim does on the worker's next turn): retires released sources, empties the cache
    /// when <see cref="TrimEmptiesCache"/> says, and releases readback staging and the HDR export picture (never on the player path). Then
    /// publishes memory.
    /// </summary>
    private static void TrimSources(ref ControlBlock control, GpuDevice gpu, DecoderPool decoders, bool asked)
    {
        decoders.SyncSources();
        if (TrimEmptiesCache(asked, decoders.Cache.BigCard, SystemCommit.TryRead(out _, out _, out var available) && available < AvailableFloorBytes))
            decoders.Cache.Clear();
        ReleaseReadback(gpu);
        GpuFrame.Retire(gpu, Session.P010Picture);
        Session.P010Picture = null;
        GpuFrame.Sweep(gpu);
        PublishMemory(ref control, decoders.Cache);
    }

    /// <summary>
    /// Releases the player's working set: cache free list, pool free textures and renderer-kept textures. Done by the idle trim, and by a
    /// requested trim only when no scene followed it (the newly activated tab would recreate them on its first frames and first play).
    /// </summary>
    private static void ReleaseWorkingSet(GpuDevice gpu, DecoderPool decoders, SceneRenderer renderer, bool asked)
    {
        decoders.Cache.DropFree();
        gpu.Textures.ReleaseFree();
        renderer.ReleaseIdleTextures(history: asked);
        GpuFrame.Sweep(gpu);
    }

    /// <summary>
    /// Final trim phase returning released memory to Windows: driver-retained allocations (GpuDevice.Trim, tens of ms on unified memory) and a compacting
    /// collection of this process's heap (FFmpeg decoder pictures; the worker has no UI and nothing plays meanwhile). Immediate for the idle
    /// trim; for a requested trim once quiet (<see cref="GiveBackDue"/>) and only when no scene followed. Then publishes memory.
    /// </summary>
    private static void GiveBack(ref ControlBlock control, GpuDevice gpu, FrameCache cache)
    {
        gpu.Trim();
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        PublishMemory(ref control, cache);
    }

    // Pass 6.1.2C: single per-run session anchor holding all mutable worker state (deterministically disposed on exit/restart).
    private static CompositorSession? _session;
    private static CompositorSession Session => _session ??= new CompositorSession();
    internal static CompositorSession? ActiveSession => _session;

    /// <summary>
    /// Releases the readback section view, readback buffers and NV12/P010 planes (ReadBack recreates them by generation and size); the GPU
    /// resources once no submitted list uses them.
    /// </summary>
    private static void ReleaseReadback(GpuDevice? gpu)
    {
        var s = Session;
        s.ReadbackView?.Dispose();
        s.ReadbackFile?.Dispose();
        (s.ReadbackView, s.ReadbackFile, s.ReadbackGeneration) = (null, null, -1);
        if (gpu is not null)
        {
            GpuFrame.RetireBuffer(gpu, ref s.ReadbackBuffer);
            GpuFrame.RetireBuffer(gpu, ref s.ChromaBuffer);
            GpuFrame.Retire(gpu, s.Nv12Luma);
            GpuFrame.Retire(gpu, s.Nv12Chroma);
        }
        else
        {
            Com.Release(ref s.ReadbackBuffer);
            Com.Release(ref s.ChromaBuffer);
            s.Nv12Luma?.Dispose();
            s.Nv12Chroma?.Dispose();
        }

        (s.Nv12Luma, s.Nv12Chroma, s.ReadbackSize) = (null, null, default);
        ReleaseRing(gpu);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage,
            PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessMemoryInfo(nint process, ref ProcessMemoryCounters counters, uint size);

    /// <summary>This process's private bytes (PROCESS_MEMORY_COUNTERS_EX.PrivateUsage, i.e. commit); 0 when unavailable. No allocation.</summary>
    internal static long PrivateBytes()
    {
        var counters = new ProcessMemoryCounters { Size = (uint)sizeof(ProcessMemoryCounters) };
        return GetProcessMemoryInfo(-1, ref counters, counters.Size) ? (long)counters.PrivateUsage : 0;
    }

    private static void RenderScene(CompositorSharedMemory shared, int slot, GpuDevice gpu, SceneRenderer renderer, DecoderPool decoders, ref OutputRing? outputs,
        ref ExportLoopbackPreview? loopback)
    {
        ref var control = ref shared.Control;
        ref var header = ref shared.SceneHeader(slot);

        // Live Encoded Preview: created on the first scene requesting it, released on the first player scene that does not (readbacks in
        // between, e.g. Export Frame or a project thumbnail, leave it alone). One that failed at this canvas size is kept for its Failed
        // state while the plain picture is drawn.
        var wanted = ExportLoopbackPreview.Wants(header);
        var looped = wanted && loopback?.Broken(header) != true;
        if (wanted)
        {
            loopback ??= new ExportLoopbackPreview(gpu, renderer);
        }
        else if ((header.Flags & FrameSceneHeader.FlagReadback) == 0)
        {
            if (loopback is not null)
            {
                loopback.Dispose();
                loopback = null;
            }

            if (control.LoopbackState != 0 || (header.Flags & FrameSceneHeader.FlagLoopback) != 0)
                control.LoopbackState = (int)((header.Flags & FrameSceneHeader.FlagLoopback) != 0 ? ExportLoopbackState.Unavailable : ExportLoopbackState.Off);
        }

        // Exports, filmstrips and tests draw only exact frames: request and wait for every media layer's frame (up to 20 s, with
        // heartbeat) before touching the output.
        if ((header.Flags & FrameSceneHeader.FlagExactFrames) != 0)
            WaitForExactFrames(shared, slot, decoders);

        // C (Pass 6.0A5): the frame's output transform (the bound swap chain's color, a P010 export's project ColorSpace, else SDR).
        renderer.Output = OutputTargetFor(shared, slot);
        var width = Math.Clamp(header.OutputWidth > 0 ? header.OutputWidth : header.CanvasWidth, 16, 8192);
        var height = Math.Clamp(header.OutputHeight > 0 ? header.OutputHeight : header.CanvasHeight, 16, 8192);

        // Draw at (width, height) into the ring's top-left; recreate the ring only when the frame no longer fits or it is far too large
        // (dragging a dock splitter would otherwise recreate three shared textures and handles per pixel). Readback frames use an exact-size
        // ring.
        // A small BGRA readback (a project thumbnail, the Slice-Preview strip) that fits the current ring is drawn in place: the player's
        // ring is not recreated twice per readback (ReadsBackInPlace; ReadBack copies its region).
        var (ringWidth, ringHeight) = (outputs?.Width ?? 0, outputs?.Height ?? 0);
        var capacity = ReadsBackInPlace(header.Flags, ringWidth, ringHeight, width, height) ? (Width: ringWidth, Height: ringHeight)
            : OutputCapacity(ringWidth, ringHeight, width, height, (header.Flags & FrameSceneHeader.FlagReadback) != 0);
        if (outputs is null || (outputs.Width, outputs.Height) != capacity)
        {
            // Announce a new ring (generation and size) only after a frame is drawn in it; earlier readers would copy an empty texture
            // (black flash on every resize). The old ring is freed once the GPU is past the frames drawn in it.
            var s = Session;
            if (outputs is not null)
                s.RetiredRings.Add((outputs, gpu.D3D12?.Graphics.Fence.LastSignaled ?? 0));
            var generation = Math.Max(Volatile.Read(ref control.OutputGeneration), s.LastGeneration) + 1;
            s.LastGeneration = generation;
            outputs = new OutputRing(gpu, shared.BaseName, generation, capacity.Width, capacity.Height);
        }

        RetireRings(gpu, all: false);

        // The slot to draw into, claimed from readers (OutputSlotGate): never the newest presented slot nor one a reader is copying. A
        // preview frame owns the device from claim to submission: decode lanes hold back (DecoderPool.Drawing).
        var index = OutputSlotGate.ClaimWrite(ref control);
        var output = outputs[index];
        var published = false;
        try
        {
            ulong submitted;
            var drawn = false;
            if (looped)
            {
                submitted = DrawLoopback(shared, slot, gpu, renderer, decoders, loopback!, output, width, height, out var broke);
                drawn = !broke;
            }
            else
            {
                submitted = 0;
            }

            // Textures or render failed on this frame: draw the plain picture (never black) while Failed stays published.
            if (!drawn)
                submitted = RenderInto(shared, slot, gpu, renderer, decoders, output, width, height);

            // Frame commit barrier: this picture mixes videos from two times, so it is not presented; the screen keeps the previous frame
            // and this one is redrawn as missing frames arrive or when the barrier times out.
            // Pass 6.0B2: while scrubbing, a picture whose every layer is drawable is presented progressively (CompositorWorker.Turbo.cs).
            Session.Held = HoldAfterTurbo(decoders, decoders.HoldsForOthers(), (header.Flags & FrameSceneHeader.FlagExactFrames) != 0);
            if (Session.Held)
                return;

            // Set exactness before readback so readers can check the exact frame they received.
            var readback = (header.Flags & FrameSceneHeader.FlagReadback) != 0;
            control.PresentedExact = decoders.LastFrameExact ? 1 : 0;
            if (readback)
            {
                // B4 (Pass 6.0A5): the ring takes a FlagReadbackRing frame (or defers it); what it declines is read back serially.
                var (readNv12, readP010) = ((header.Flags & FrameSceneHeader.FlagReadbackNv12) != 0, (header.Flags & FrameSceneHeader.FlagReadbackP010) != 0 ? Session.P010Picture : null);
                if (!ReadBackRing(shared, gpu, renderer, output, width, height, header.FrameSequenceNumber, readNv12, readP010, (header.Flags & FrameSceneHeader.FlagReadbackRing) != 0))
                    ReadBack(shared, gpu, renderer, output, width, height, header.FrameSequenceNumber, readNv12, readP010);
            }
            // Pass 6.0.1: a FlagTimePasses frame without FlagWaitForTimings (Dynamic Preview Scaling's slow-slot ask) never waits: its stamps
            // resolve with it and are published here after a later frame, once the graphics queue has passed them (PassTimer.TryCollectResolved).
            var waited = (header.Flags & FrameSceneHeader.FlagTimePasses) != 0 && (header.Flags & FrameSceneHeader.FlagWaitForTimings) != 0;
            if (waited ? renderer.Timer.Collect() : renderer.Timer.TryCollectResolved())
            {
                for (var i = 0; i < 128; i++)
                {
                    control.SlotGpuMs[i] = renderer.Timer.SlotMs[i];
                    control.SlotRuns[i] = renderer.Timer.SlotRuns[i];
                }

                control.LastFrameGpuMs = renderer.Timer.FrameMs;
            }

            // The output fence carries the slot's sequence after the lists that drew it; then the slot is published and its claim released.
            outputs.Publish(gpu, ref control, index, width, height, readback, header.FrameSequenceNumber, submitted);
            published = true;
        }
        finally
        {
            if (!published)
                OutputSlotGate.AbandonWrite(ref control);
        }

        // A11 (Pass 6.0A4): a new ring's generation is announced first, then the index into it, so no reader indexes the old ring with it.
        if (!outputs.Announced)
        {
            control.OutputWidth = outputs.Width;
            control.OutputHeight = outputs.Height;
            Volatile.Write(ref control.OutputGeneration, outputs.Generation);
            outputs.Announced = true;
        }

        Volatile.Write(ref control.PresentedIndex, index);

        Interlocked.Increment(ref control.FramesRendered);
        Volatile.Write(ref control.PresentedSequence, header.FrameSequenceNumber);

        // C (Pass 6.0A5): a player frame also goes to the worker's own composition swap chain when the editor bound one (no editor copy
        // or cross-process fence wait); otherwise the editor-side present path shows the slot (kept as the fallback).
        if ((header.Flags & (FrameSceneHeader.FlagReadback | FrameSceneHeader.FlagExactFrames)) == 0)
            _ = PresentDirect(shared, gpu, renderer, output, width, height);
    }

    private static void RetireRings(GpuDevice? gpu, bool all)
    {
        var retired = Session.RetiredRings;
        for (var i = retired.Count - 1; i >= 0; i--)
        {
            var (ring, fence) = retired[i];
            if (all || gpu?.D3D12 is not { } d3d12 || d3d12.Graphics.IsDone(fence))
            {
                ring.Dispose();
                retired.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// Output ring size for a <paramref name="width"/> x <paramref name="height"/> frame: keep the current ring (<paramref name="ringWidth"/>
    /// x <paramref name="ringHeight"/>, 0 = none) while the frame fits and fills at least half its area; else a new one. The first ring and
    /// readback rings (<paramref name="exact"/>: readback copies the whole texture) are exactly frame-sized; grown or refitted rings round up
    /// to 128 px per side (max 8192), and growth keeps the old larger side, so a player drag creates a few rings, not one per pixel. Pure;
    /// covered by the player-resize-no-stretch golden.
    /// </summary>
    internal static (int Width, int Height) OutputCapacity(int ringWidth, int ringHeight, int width, int height, bool exact)
    {
        if (exact || ringWidth <= 0 || ringHeight <= 0)
            return (width, height);
        if (width > ringWidth || height > ringHeight)
            return (Math.Max(RoundUp(width), ringWidth), Math.Max(RoundUp(height), ringHeight));
        if ((long)width * height * 2 < (long)ringWidth * ringHeight)
            return (RoundUp(width), RoundUp(height));
        return (ringWidth, ringHeight);

        static int RoundUp(int side) => Math.Min((side + 127) / 128 * 128, 8192);
    }

    /// <summary>
    /// Draws the scene into the claimed output slot (all frames except the Live Encoded Preview's) and submits it; returns the graphics
    /// fence value marking it done. HDR exports read back as P010 render into a private RGBA16F picture to keep 10 bits.
    /// </summary>
    private static ulong RenderInto(CompositorSharedMemory shared, int slot, GpuDevice gpu, SceneRenderer renderer, DecoderPool decoders, GpuTexture output,
        int width, int height)
    {
        ref var control = ref shared.Control;
        ref var header = ref shared.SceneHeader(slot);

        decoders.Drawing((header.Flags & FrameSceneHeader.FlagExactFrames) == 0);
        var decodedBefore = decoders.FramesDecoded;
        try
        {
            var started = Stopwatch.GetTimestamp();
            var target = (header.Flags & (FrameSceneHeader.FlagReadback | FrameSceneHeader.FlagReadbackP010)) == (FrameSceneHeader.FlagReadback | FrameSceneHeader.FlagReadbackP010)
                ? P010Picture(gpu, width, height)
                : output;
            var count = Math.Clamp(header.ActiveLayerCount, 0, CompositorProtocol.MaxLayers);
            var layers = MemoryMarshal.CreateReadOnlySpan(ref shared.Layer(slot, 0), count);
            var extensions = MemoryMarshal.CreateReadOnlySpan(ref shared.LayerExtension(slot, 0), count);
            renderer.Render(header, layers, extensions, target, width, height, raw: (header.Flags & FrameSceneHeader.FlagRawOutput) != 0);
            Settle(gpu, output);

            var drawn = Stopwatch.GetTimestamp();
            var submitted = GpuFrame.Submit(gpu, endFrame: true);
            control.LastAcquireMs = 0;
            control.LastDrawMs = (float)Stopwatch.GetElapsedTime(started, drawn).TotalMilliseconds;
            control.LastFlushMs = (float)Stopwatch.GetElapsedTime(drawn).TotalMilliseconds;
            control.LastDrawDecodes = decoders.FramesDecoded - decodedBefore;
            control.TexturesMade = gpu.TexturesMade;
            return submitted;
        }
        finally
        {
            decoders.Drawing(false);
        }
    }

    // The slot leaves the frame in COMMON (the presenter's device copies it next; a simultaneous-access texture is promoted there).
    private static void Settle(GpuDevice gpu, GpuTexture output) => output.Use(GpuFrame.List(gpu), Dx12Usage.Common);

    /// <summary>
    /// Live Encoded Preview frame: render at canvas size and submit to the encoder while decode lanes hold back; bounded wait for the decoded
    /// picture with lanes free; then draw the compare into the claimed output slot. While an edge is tuned, or the Magnifier is on under the
    /// pointer, the loupe is overlaid: its point found alongside the render, its view (compare picture around that point) drawn first, and
    /// one quad composited after the compare. Returns the graphics fence value of the submitted frame; <paramref name="broke"/> when the
    /// render failed this frame (nothing drawn; the caller draws the plain picture).
    /// </summary>
    private static ulong DrawLoopback(CompositorSharedMemory shared, int slot, GpuDevice gpu, SceneRenderer renderer, DecoderPool decoders, ExportLoopbackPreview loopback,
        GpuTexture output, int width, int height, out bool broke)
    {
        broke = false;
        ref var control = ref shared.Control;
        ref var header = ref shared.SceneHeader(slot);
        var started = Stopwatch.GetTimestamp();
        var decodedBefore = decoders.FramesDecoded;
        var loupe = false;
        decoders.Drawing(true);
        try
        {
            var count = Math.Clamp(header.ActiveLayerCount, 0, CompositorProtocol.MaxLayers);
            var layers = MemoryMarshal.CreateReadOnlySpan(ref shared.Layer(slot, 0), count);
            loopback.Render(ref control, header, layers, decoders);

            // Loupe point (edge scan, a layer pass) computed here; the encoded frame was rendered without it (Render's flat copy has no
            // loupe key). Edge tuning takes priority; else the Magnifier at the pointer, converting output fractions to pixels.
            loupe = !loopback.Broken(header)
                && ((header.LoupeClipKey != 0 && renderer.PrepareLoupe(header, layers, width, height, drawLayer: false))
                    || ((header.Flags & FrameSceneHeader.FlagLoopbackLoupe) != 0
                        && renderer.PrepareLoupeAt(header, header.LoopbackLoupeX * width, header.LoopbackLoupeY * height, width, height)));
        }
        finally
        {
            decoders.Drawing(false);
        }

        if (loopback.Broken(header))
        {
            broke = true;
            return 0;
        }

        loopback.Collect(ref control);

        // Loupe view: the compare picture (encoded or difference) around the same point, point-sampled.
        if (loupe && renderer.LoupeFocus is { } focus)
            loupe = loopback.DrawLoupeView(header, focus.View, focus.Side, focus.X, focus.Y, focus.Scale);
        var collected = Stopwatch.GetTimestamp();
        loopback.Draw(header, output, width, height);
        if (loupe)
            renderer.CompositeLoupe(output, width, height);
        Settle(gpu, output);

        var drawn = Stopwatch.GetTimestamp();
        var submitted = GpuFrame.Submit(gpu, endFrame: true);
        control.LastAcquireMs = 0;
        control.LastDrawMs = (float)(Stopwatch.GetElapsedTime(started, collected).TotalMilliseconds + Stopwatch.GetElapsedTime(collected, drawn).TotalMilliseconds);
        control.LastFlushMs = (float)Stopwatch.GetElapsedTime(drawn).TotalMilliseconds;
        control.LastDrawDecodes = decoders.FramesDecoded - decodedBefore;
        control.TexturesMade = gpu.TexturesMade;
        return submitted;
    }

    private static GpuTexture P010Picture(GpuDevice gpu, int width, int height)
    {
        var s = Session;
        if (s.P010Picture is null || s.P010Picture.Width != width || s.P010Picture.Height != height)
        {
            GpuFrame.Retire(gpu, s.P010Picture);
            s.P010Picture = gpu.CreateTexture(width, height, DxgiFormat.R16G16B16A16Float, renderTarget: true);
        }

        return s.P010Picture;
    }

    /// <summary>B11: asks the worker for its async-compute scopes; they are made on its next turn after Frame 1 (F7: the request wakes it).</summary>
    internal static void RequestScopes()
    {
        var s = Session;
        Volatile.Write(ref s.ScopesWanted, true);
        try
        {
            Volatile.Read(ref s.ScopesWake)?.Set();
        }
        catch (ObjectDisposedException)
        {
            // The worker is stopping: nothing to wake.
        }
    }

    // A9 (Pass 6.0A4): properties forwarding into CompositorSession so worker state has no static fields.
    private static ResourceCache? _exactResources
    {
        get => Session.ExactResources;
        set => Session.ExactResources = value;
    }

    private static nint _readbackBuffer
    {
        get => Session.ReadbackBuffer;
        set => Session.ReadbackBuffer = value;
    }

    /// <summary>A9: the longest an exact scene waits for streamed masks, LUTs and stills, ms (as long as its frames may take).</summary>
    internal const int ExactStreamWaitMs = 20000;

    // ----- Readback (FlagReadback: exports, filmstrips) -----

    /// <summary>
    /// Copies the just-drawn frame into the client's readback section: a copy into a readback buffer, a bounded wait for the GPU, a row-by-row
    /// write, and the sequence number set last. A missing or too-small section is skipped (logged once). <paramref name="p010Picture"/>
    /// (FlagReadbackP010): the RGBA16F frame, read back as P010 instead (NV12 layout, two bytes per sample). The output slot is still the
    /// worker's own (claimed, not yet published), so no reader touches it meanwhile.
    /// </summary>
    private static void ReadBack(CompositorSharedMemory shared, GpuDevice gpu, SceneRenderer renderer, GpuTexture output, int width, int height, long sequence, bool nv12,
        GpuTexture? p010Picture)
    {
        var s = Session;
        ref var control = ref shared.Control;
        var generation = Volatile.Read(ref control.ReadbackGeneration);
        var capacity = Volatile.Read(ref control.ReadbackCapacity);
        var p010 = p010Picture is not null;
        nv12 &= !p010;
        var sample = p010 ? 2 : 1;
        var needed = p010 ? CompositorProtocol.P010Bytes(width, height) : nv12 ? CompositorProtocol.Nv12Bytes(width, height) : (long)width * height * 4;
        if (generation <= 0 || capacity < needed)
            return;

        try
        {
            if (generation != s.ReadbackGeneration || s.ReadbackView is null || s.ReadbackView.Capacity < needed)
            {
                s.ReadbackView?.Dispose();
                s.ReadbackFile?.Dispose();
                (s.ReadbackView, s.ReadbackFile, s.ReadbackGeneration) = (null, null, -1);
                s.ReadbackFile = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting(CompositorProtocol.ReadbackSection(shared.BaseName, generation), System.IO.MemoryMappedFiles.MemoryMappedFileRights.ReadWrite);
                s.ReadbackView = s.ReadbackFile.CreateViewAccessor(0, capacity, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite);
                s.ReadbackGeneration = generation;
            }

            // Raw-pointer write: never exceed the actually mapped view, whatever capacity the control block now claims (a capacity raised
            // without a new section would otherwise overrun it).
            if (needed > s.ReadbackView.Capacity)
                return;

            var (chromaWidth, chromaHeight) = ((width + 1) / 2, (height + 1) / 2);
            if (s.ReadbackBuffer == 0 || s.ReadbackSize != (width, height) || s.ReadbackIsNv12 != nv12 || s.ReadbackIsP010 != p010)
            {
                GpuFrame.RetireBuffer(gpu, ref s.ReadbackBuffer);
                GpuFrame.RetireBuffer(gpu, ref s.ChromaBuffer);
                GpuFrame.Retire(gpu, s.Nv12Luma);
                GpuFrame.Retire(gpu, s.Nv12Chroma);
                (s.Nv12Luma, s.Nv12Chroma) = (null, null);
                if (p010 || nv12)
                {
                    s.Nv12Luma = gpu.CreateTexture(width, height, p010 ? DxgiFormat.R16Unorm : DxgiFormat.R8Unorm, renderTarget: true);
                    s.Nv12Chroma = gpu.CreateTexture(chromaWidth, chromaHeight, p010 ? DxgiFormat.R16G16Unorm : DxgiFormat.R8G8Unorm, renderTarget: true);
                    s.ReadbackBuffer = ReadbackFor(gpu, s.Nv12Luma, 0, 0, out s.ReadbackFootprint);
                    s.ChromaBuffer = ReadbackFor(gpu, s.Nv12Chroma, 0, 0, out s.ChromaFootprint);
                }
                else
                {
                    s.ReadbackBuffer = ReadbackFor(gpu, output, width, height, out s.ReadbackFootprint);
                }

                (s.ReadbackSize, s.ReadbackIsNv12, s.ReadbackIsP010) = ((width, height), nv12, p010);
            }

            var list = GpuFrame.List(gpu);
            if (p010 || nv12)
            {
                if (p010)
                    renderer.ToP010(p010Picture!, s.Nv12Luma!, s.Nv12Chroma!);
                else
                    renderer.ToNv12(output, s.Nv12Luma!, s.Nv12Chroma!);
                CopyToReadback(gpu, list, s.Nv12Luma!, s.ReadbackBuffer, s.ReadbackFootprint);
                CopyToReadback(gpu, list, s.Nv12Chroma!, s.ChromaBuffer, s.ChromaFootprint);
            }
            else
            {
                // A small BGRA readback drawn in place in a larger ring (ReadsBackInPlace) copies just its top-left frame.
                CopyToReadback(gpu, list, output, _readbackBuffer, s.ReadbackFootprint);
            }

            Settle(gpu, output);
            GpuFrame.Finish(gpu);

            byte* into = null;
            s.ReadbackView.SafeMemoryMappedViewHandle.AcquirePointer(ref into);
            try
            {
                into += s.ReadbackView.PointerOffset;
                var row = nv12 || p010 ? width * sample : width * 4;
                GpuFrame.CopyOut(s.ReadbackBuffer, s.ReadbackFootprint, new Span<byte>(into, (int)Math.Min(needed, int.MaxValue)), row, row, height);
                if (nv12 || p010)
                {
                    // UV plane after the Y plane, rows packed.
                    var rowUv = chromaWidth * 2 * sample;
                    var start = (long)width * height * sample;
                    GpuFrame.CopyOut(s.ChromaBuffer, s.ChromaFootprint, new Span<byte>(into + start, (int)Math.Min(needed - start, int.MaxValue)), rowUv, rowUv, chromaHeight);
                }
            }
            finally
            {
                s.ReadbackView.SafeMemoryMappedViewHandle.ReleasePointer();
            }

            (control.ReadbackWidth, control.ReadbackHeight, control.ReadbackRowBytes) = (width, height, nv12 || p010 ? width * sample : width * 4);
            Volatile.Write(ref control.ReadbackSequence, sequence);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLog.Write("Compositor worker: readback", ex);
            Note(shared, "Readback: " + ex.Message);
        }
    }

    // A READBACK-heap buffer for the top-left width x height region of `texture` (0: the whole texture) at its footprint.
    private static nint ReadbackFor(GpuDevice gpu, GpuTexture texture, int width, int height, out PlacedSubresourceFootprint footprint)
    {
        var desc = texture.Dx12!.Desc;
        if (width > 0 && height > 0)
            (desc.Width, desc.Height) = ((ulong)width, (uint)height);
        PlacedSubresourceFootprint layout;
        ulong total;
        gpu.D3D12!.Device.GetCopyableFootprints(desc, 0, 1, 0, &layout, null, null, &total);
        footprint = layout;
        return gpu.CreateReadbackBuffer(total, "frame readback");
    }

    // Records the copy of the footprint's top-left region of `texture` into `buffer`.
    private static void CopyToReadback(GpuDevice gpu, Dx12CommandList list, GpuTexture texture, nint buffer, in PlacedSubresourceFootprint footprint)
    {
        GpuFrame.CopySource(gpu, texture);
        var to = new TextureCopyLocation
        {
            Resource = buffer,
            Type = TextureCopyLocation.TypePlacedFootprint,
            FootprintOffset = footprint.Offset,
            FootprintFormat = footprint.Format,
            FootprintWidth = footprint.Width,
            FootprintHeight = footprint.Height,
            FootprintDepth = 1,
            FootprintRowPitch = footprint.RowPitch,
        };
        var from = new TextureCopyLocation { Resource = texture.Resource, Type = TextureCopyLocation.TypeSubresourceIndex };
        var box = new Box { Right = footprint.Width, Bottom = footprint.Height, Back = 1 };
        list.FlushBarriers();
        list.List.CopyTextureRegion(&to, 0, 0, 0, &from, &box);
    }

    /// <summary>
    /// A9 (Pass 6.0A4): waits (bounded, <see cref="ExactStreamWaitMs"/>) while a GPU pack (mask, LUT, curve, still) streams to VRAM, adopting
    /// the landed ones and beating the heartbeat (F1: the client's watchdog never takes the wait for a hang), so a FlagExactFrames scene never
    /// skips an effect whose texture is not there yet. At the bound the scene draws with what landed and the miss is logged: the export is
    /// not failed for a stalled streamer while the resource sections still hold every pixel.
    /// </summary>
    private static void WaitForStreams(ResourceCache? resources)
    {
        if (resources is null || !resources.Streaming)
            return;
        var until = Environment.TickCount64 + ExactStreamWaitMs;
        while (resources.Streaming)
        {
            if (Environment.TickCount64 >= until)
            {
                GpuNativeBreadcrumbs.Mark("ExactResources", "an exact scene drew with GPU packs still streaming at the wait's bound");
                return;
            }

            Session.ExactBeat?.Invoke();
            if (!resources.StreamsLanded())
                Thread.Sleep(1);
        }
    }

    /// <summary>
    /// F1 (Pass 6.0A4): looks up each visible layer's mask, LUT, curve and still as SceneRenderer does, after the frame-start table sync, so a
    /// first-seen GPU pack starts streaming before the exact scene draws rather than mid-draw (where it would be skipped). True when a live
    /// resource-table entry is not there yet.
    /// </summary>
    private static bool ResolveResources(CompositorSharedMemory shared, int slot, ResourceCache resources)
    {
        resources.BeginFrame();
        ref var header = ref shared.SceneHeader(slot);
        var count = Math.Clamp(header.ActiveLayerCount, 0, CompositorProtocol.MaxLayers);
        var missing = false;
        for (var i = 0; i < count; i++)
        {
            ref var layer = ref shared.Layer(slot, i);
            if ((layer.Flags & GpuLayerDescriptor.FlagVisible) == 0)
                continue;
            missing |= Missing(shared, layer.MaskResourceId, resources.Texture(layer.MaskResourceId) is null);
            missing |= Missing(shared, layer.LutResourceId, resources.Lut(layer.LutResourceId) is null);
            missing |= Missing(shared, layer.CurveResourceId, resources.Texture(layer.CurveResourceId) is null);
            missing |= Missing(shared, layer.StillResourceId, resources.Texture(layer.StillResourceId) is null);
        }

        return missing;
    }

    // True when `id` names a live resource-table entry whose texture is absent.
    private static bool Missing(CompositorSharedMemory shared, int id, bool absent) =>
        absent && id is >= 0 and < CompositorProtocol.MaxResources && Volatile.Read(ref shared.Resource(id).Generation) != 0;

    private static void WaitForExactFrames(CompositorSharedMemory shared, int slot, DecoderPool decoders)
    {
        // A9 (Pass 6.0A4, F1): the scene's masks, LUTs, curves and stills are resolved first (a first-seen pack starts streaming now), then
        // waited for while any is in flight, so an exact frame never draws without them.
        if (_exactResources is { } resources && ResolveResources(shared, slot, resources))
            WaitForStreams(_exactResources);
        ref var header = ref shared.SceneHeader(slot);
        var count = Math.Clamp(header.ActiveLayerCount, 0, CompositorProtocol.MaxLayers);
        var missing = false;
        for (var i = 0; i < count; i++)
        {
            ref var layer = ref shared.Layer(slot, i);
            if (layer.SourceKind == (int)GpuSourceKind.Media && (layer.Flags & GpuLayerDescriptor.FlagVisible) != 0)
                missing |= !decoders.Request(layer.SourceId, layer.MediaSeconds, layer.SourcePathHash, layer.ClipKey);
        }

        if (!missing)
            return;
        var baseName = shared;
        _ = decoders.WaitForExact(() =>
        {
            // Pass 6.0B2: an offloaded layer's frame handed across while waiting is adopted before the cache is checked (enable bit first).
            _ = CrossAdapterTurn(baseName, decoders);
            for (var i = 0; i < count; i++)
            {
                ref var layer = ref baseName.Layer(slot, i);
                if (layer.SourceKind == (int)GpuSourceKind.Media && (layer.Flags & GpuLayerDescriptor.FlagVisible) != 0 &&
                    !decoders.HasExact(layer.SourceId, layer.MediaSeconds))
                    return false;
            }

            return true;
        }, 20_000, () => Interlocked.Increment(ref baseName.Control.Heartbeat));
    }

    private static void Note(CompositorSharedMemory shared, string message) =>
        CompositorSharedMemory.WriteString(shared.Control.Message, message);

    /// <summary>
    /// One-line fault summary for the shared note the client logs when the worker exits (max 511 chars): exception type, message and
    /// throwing frame. The full stack is in HandPeg.log, written by this process.
    /// </summary>
    internal static string FaultLine(Exception ex)
    {
        var top = ex.StackTrace?.TrimStart().Split('\n', 2)[0].Trim();
        return top is { Length: > 0 } ? $"{ex.GetType().Name}: {ex.Message} {top}" : $"{ex.GetType().Name}: {ex.Message}";
    }

    /// <summary>
    /// The three shared output slots of one worker generation (shared-heap render targets readers open by NT-handle name,
    /// CompositorProtocol.OutputTexture) and the generation's shared output fence (CompositorProtocol.OutputFence). The graphics queue
    /// signals the fence with a slot's sequence right after the lists that drew it (<see cref="Publish"/>); fence values only grow.
    /// </summary>
    internal sealed class OutputRing : IDisposable
    {
        private readonly GpuTexture?[] _ring = new GpuTexture?[CompositorProtocol.OutputRing];
        private readonly Dx12Fence? _fence;
        private nint _fenceHandle;

        // The newest value signalled on the output fence.
        private ulong _signaled;

        public int Width { get; }
        public int Height { get; }
        public int Generation { get; }

        /// <summary>True once its generation and size are published in the control block (after its first frame).</summary>
        public bool Announced { get; set; }

        public OutputRing(GpuDevice gpu, string baseName, int generation, int width, int height)
        {
            (Width, Height, Generation) = (width, height, generation);
            var d3d12 = gpu.D3D12 ?? throw new GpuException(Com.Unsupported, "No Direct3D 12 device");
            try
            {
                for (var i = 0; i < _ring.Length; i++)
                    _ring[i] = gpu.CreateSharedTexture(width, height, Dxgi12Format.B8G8R8A8Unorm, CompositorProtocol.OutputTexture(baseName, generation, i));
                _fence = Dx12Fence.Create(d3d12.Device, shared: true);
                _fenceHandle = _fence.Share(d3d12.Device, CompositorProtocol.OutputFence(baseName, generation));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public GpuTexture this[int index] => _ring[index]!;

        /// <summary>
        /// Signals the output fence on the graphics queue after the lists that drew <paramref name="slot"/> (<paramref name="submitted"/>) and
        /// publishes the slot (OutputSlotGate.PublishWritten). A10 (Pass 6.0A4): each publish signals a new value of the ring's own monotonic
        /// count (never below the scene sequence), written beside the slot (OutputSlotFences) before it is published; readers wait for the
        /// claimed slot's value, so a redraw of a sequence already shown (a held scene, a streamed-texture landing, an Instant Seek fill)
        /// raises the fence too and never CPU-waits here or times the worker out.
        /// </summary>
        public void Publish(GpuDevice gpu, ref ControlBlock control, int slot, int width, int height, bool readback, long sequence, ulong submitted)
        {
            _ = submitted;
            var d3d12 = GpuFrame.Dx12(gpu);
            var value = Math.Max(_signaled + 1, (ulong)Math.Max(sequence, 1));
            Com.Check(d3d12.Graphics.Queue.Signal(_fence!.Pointer, value), "ID3D12CommandQueue::Signal (output fence)");
            _signaled = value;
            OutputSlotFences.Write(ref control, slot, value);
            OutputSlotGate.PublishWritten(ref control, slot, width, height, Generation, readback, sequence);
        }

        public void Dispose()
        {
            for (var i = 0; i < _ring.Length; i++)
            {
                _ring[i]?.Dispose();
                _ring[i] = null;
            }

            if (_fenceHandle != 0)
            {
                HandPegApp.Native.Kernel32.CloseHandle(_fenceHandle);
                _fenceHandle = 0;
            }

            _fence?.Dispose();
        }
    }

    private sealed class ProcessHandleWait : WaitHandle
    {
        public ProcessHandleWait(SafeWaitHandle process) => SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
    }

    private const uint Synchronize = 0x00100000;

}
