using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using HandPegApp.Compositor;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Targeted goldens for Live Export Preview, off-thread MF.Dispose, and faster multi-track seek GOP catch-up.
/// </summary>
public static class ExportPreviewDecodePolishTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("export-live-preview-tap",
            "# Live Export Preview: throttled (~250 ms) drop-if-busy async preview tap, YUV/BGRA conversion, telemetry, Live Preview toggle and UI wiring.",
            LiveExportPreview);
        yield return GoldenKit.Case("off-thread-mf-dispose",
            "# Off-thread MF.Dispose: retired decoders drain on a background MTA worker without blocking the Compositor thread, with deterministic shutdown.",
            OffThreadMfDispose);
        yield return GoldenKit.Case("multitrack-seek-catchup",
            "# Multi-track seek catch-up: spec-safe non-ref B-frame skip, immediate landing IDR emission, multi-track IDR-first scheduling, and VFR fallback.",
            MultiTrackSeekCatchUp);
    }

    private static bool Has(string text, string part) => text.Contains(part, StringComparison.Ordinal);

    // ----- 1. Live Export Preview -----

    private static void LiveExportPreview(Action<bool, string> expect)
    {
        // Aspect-preserving even preview sizing, never upscaled.
        var (w169, h169) = ExportLivePreviewTap.PreviewSize(1920, 1080);
        var (w916, h916) = ExportLivePreviewTap.PreviewSize(1080, 1920);
        var (wSmall, hSmall) = ExportLivePreviewTap.PreviewSize(200, 100);
        expect(w169 == 320 && h169 == 180 && (w916 & 1) == 0 && (h916 & 1) == 0 && w916 <= 104 && h916 == 180 && wSmall == 200 && hSmall == 100,
            "preview sizing preserves aspect ratio with even dimensions capped at 320x180 and never upscales small frames");

        // Throttling (~250 ms) and non-blocking drop-if-busy under a stalled consumer.
        long nowTicks = 10 * Stopwatch.Frequency;
        var stepMs = Stopwatch.Frequency / 1000;
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var delivered = new List<BitmapSource>();
        using var done = new CountdownEvent(2);
        var tap = new ExportLivePreviewTap(
            bmp =>
            {
                if (delivered.Count == 0)
                {
                    entered.Set();
                    release.Wait(2000);
                }

                lock (delivered)
                    delivered.Add(bmp);
                done.Signal();
            },
            intervalMs: ExportLivePreviewTap.DefaultIntervalMs,
            clock: () => Volatile.Read(ref nowTicks));

        var bgra = new byte[16 * 16 * 4];
        for (var i = 0; i < bgra.Length; i += 4)
            (bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3]) = (20, 120, 240, 255);

        expect(ExportLivePreviewTap.DefaultIntervalMs == 250 && tap.TryCapture(bgra, 16, 16, ExportPreviewFormat.Bgra8),
            "first preview frame captures immediately at default 250 ms throttle interval");
        expect(entered.Wait(2000), "preview conversion runs asynchronously on the thread pool");

        // Inside 250 ms throttle window: rejected as throttled without waiting.
        Volatile.Write(ref nowTicks, nowTicks + 100 * stepMs);
        var throttledOk = !tap.TryCapture(bgra, 16, 16, ExportPreviewFormat.Bgra8);

        // Past throttle window while previous frame is still converting: dropped immediately (never blocks encoder pipe).
        Volatile.Write(ref nowTicks, nowTicks + 250 * stepMs);
        var sw = Stopwatch.StartNew();
        var droppedOk = !tap.TryCapture(bgra, 16, 16, ExportPreviewFormat.Bgra8);
        sw.Stop();
        expect(throttledOk && droppedOk && tap.ThrottledCount == 1 && tap.DroppedBusyCount == 1 && sw.ElapsedMilliseconds < 50,
            "frames inside the 250 ms window throttle and frames arriving while busy drop immediately without blocking");

        release.Set();
        // Wait until first callback clears _busy, then capture second frame past interval.
        var spin = Stopwatch.StartNew();
        var secondCaptured = false;
        Volatile.Write(ref nowTicks, nowTicks + 300 * stepMs);
        while (!secondCaptured && spin.ElapsedMilliseconds < 2000)
        {
            secondCaptured = tap.TryCapture(bgra, 16, 16, ExportPreviewFormat.Bgra8);
            if (!secondCaptured)
                Thread.Sleep(5);
        }

        expect(secondCaptured && done.Wait(2000) && delivered.Count == 2 && delivered.TrueForAll(static b => b.IsFrozen && b.PixelWidth == 16 && b.PixelHeight == 16),
            "after the busy conversion finishes, subsequent frames resume and deliver frozen BitmapSources");

        // Toggle off and Stop prevent further captures.
        tap.Enabled = false;
        Volatile.Write(ref nowTicks, nowTicks + 500 * stepMs);
        var disabledRejected = !tap.TryCapture(bgra, 16, 16, ExportPreviewFormat.Bgra8);
        tap.Enabled = true;
        tap.Stop();
        Volatile.Write(ref nowTicks, nowTicks + 500 * stepMs);
        var stoppedRejected = !tap.TryCapture(bgra, 16, 16, ExportPreviewFormat.Bgra8);
        expect(disabledRejected && stoppedRejected && tap.IsStopped,
            "disabling Live Preview or stopping the tap suppresses captures immediately");

        // Color conversion accuracy: BT.709 limited-range NV12 and BT.2020 limited-range P010 (plus PQ lift).
        byte[] yuv709 = [235, 128, 128, 16, 128, 128, 63, 102, 240];
        var out709 = new byte[3 * 4];
        ExportLivePreviewTap.ConvertYuv709LimitedToBgra(yuv709, out709);
        var whiteOk = out709[0] >= 250 && out709[1] >= 250 && out709[2] >= 250 && out709[3] == 255;
        var blackOk = out709[4] <= 5 && out709[5] <= 5 && out709[6] <= 5 && out709[7] == 255;
        var redOk = out709[10] >= 230 && out709[9] <= 25 && out709[8] <= 25 && out709[11] == 255;
        expect(whiteOk && blackOk && redOk,
            "BT.709 limited-range YUV conversion maps white, black and red accurately with opaque alpha");

        byte[] yuv2020 = [126, 128, 128];
        var outHlg = new byte[4];
        var outPq = new byte[4];
        ExportLivePreviewTap.ConvertYuv2020LimitedToBgra(yuv2020, outHlg, "arib-std-b67");
        ExportLivePreviewTap.ConvertYuv2020LimitedToBgra(yuv2020, outPq, "smpte2084");
        expect(outHlg[2] is >= 120 and <= 135 && outPq[2] > outHlg[2] + 25 && outPq[3] == 255,
            "BT.2020 limited-range conversion produces neutral mid-grey and applies gentle SDR lift for PQ");

        // End-to-end NV12 & P010 sampling through ExportLivePreviewTap.
        BitmapSource? nv12Bmp = null, p010Bmp = null;
        using var nv12Done = new ManualResetEventSlim(false);
        using var p010Done = new ManualResetEventSlim(false);
        var nv12Tap = new ExportLivePreviewTap(b => { nv12Bmp = b; nv12Done.Set(); }, intervalMs: 0);
        var nv12Buf = new byte[16 * 16 + 16 * 8];
        Array.Fill<byte>(nv12Buf, 235, 0, 16 * 16);
        Array.Fill<byte>(nv12Buf, 128, 16 * 16, 16 * 8);
        var p010Tap = new ExportLivePreviewTap(b => { p010Bmp = b; p010Done.Set(); }, intervalMs: 0);
        var p010Buf = new byte[16 * 16 * 2 + 16 * 8 * 2];
        for (var i = 0; i < 16 * 16; i++)
            p010Buf[i * 2 + 1] = 235;
        for (var i = 16 * 16; i < 16 * 16 + 16 * 8; i++)
            p010Buf[i * 2 + 1] = 128;
        expect(nv12Tap.TryCapture(nv12Buf, 16, 16, ExportPreviewFormat.Nv12) && nv12Done.Wait(2000) && nv12Bmp is { IsFrozen: true, PixelWidth: 16, PixelHeight: 16 }
               && p010Tap.TryCapture(p010Buf, 16, 16, ExportPreviewFormat.P010, "smpte2084") && p010Done.Wait(2000) && p010Bmp is { IsFrozen: true, PixelWidth: 16, PixelHeight: 16 },
            "NV12 and P010 GPU readback frames sample and convert asynchronously to frozen preview bitmaps");

        // Telemetry calculator: timecode, frames N/Total, encode FPS, real-time speed Nx, ETA, live file size.
        const long freq = 10_000_000;
        var calc = new ExportTelemetryCalculator(totalFrames: 300, outputFps: 30, totalDuration: TimeSpan.FromSeconds(10), startTicks: 100 * freq, frequency: freq);
        var snap = calc.Sample(framesDone: 150, position: TimeSpan.FromSeconds(5), outputBytes: 12L * 1024 * 1024, nowTicks: (long)(102.5 * freq));
        var tempFile = Path.Combine(Path.GetTempPath(), $"handpeg-preview-size-{Environment.ProcessId}.tmp");
        long? probedSize;
        try
        {
            File.WriteAllBytes(tempFile, new byte[4096]);
            probedSize = ExportTelemetryCalculator.TryFileSize(tempFile);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }

        expect(Math.Abs(snap.EncodeFps - 60.0) < 0.1 && Math.Abs(snap.SpeedFactor - 2.0) < 0.01 && snap.Eta is { TotalSeconds: >= 2.4 and <= 2.6 }
               && Math.Abs(snap.ProgressPercent - 50.0) < 0.01 && !snap.IsIndeterminate,
            "telemetry calculator computes smoothed encode FPS, real-time speed Nx, ETA and progress percentage");
        expect(ExportTelemetryCalculator.FormatTimecode(snap.Position, 30) == "00:00:05:00"
               && ExportTelemetryCalculator.FormatFrames(150, 300) == "150 / 300"
               && ExportTelemetryCalculator.FormatEncodeFps(snap.EncodeFps) == "60.0 fps"
               && ExportTelemetryCalculator.FormatSpeed(snap.SpeedFactor) == "2.00x"
               && ExportTelemetryCalculator.FormatEta(snap.Eta) == "00:03"
               && ExportTelemetryCalculator.FormatFileSize(snap.OutputBytes) == "12.0 MB"
               && ExportTelemetryCalculator.FormatFileSize(1536L * 1024) == "1.5 MB"
               && probedSize == 4096 && ExportTelemetryCalculator.TryFileSize(tempFile) is null,
            "telemetry formatter outputs timecode, frames N/Total, encode FPS, speed Nx, ETA and live file size");

        // Shared ExportProgressState lifecycle: default On toggle, cancel hook, clean reset on scope dispose.
        var state = new ExportProgressState();
        var cancelled = false;
        expect(state.IsLivePreviewEnabled && !state.IsExporting && !state.ShowPreviewImage,
            "ExportProgressState defaults Live Preview to On and starts idle");
        using (var scope = state.Begin("demo.mp4", 300, 30, TimeSpan.FromSeconds(10), hasVideoPreview: true, () => cancelled = true, out var activeTap))
        {
            expect(state.IsExporting && state.HasVideoPreview && state.ShowPreviewImage && activeTap is { Enabled: true },
                "Begin activates export state, video preview visibility and enabled tap");
            state.IsLivePreviewEnabled = false;
            var offOk = !state.ShowPreviewImage && !activeTap!.Enabled && state.PreviewFrame is null;
            state.CancelExport();
            expect(offOk && cancelled,
                "toggling Live Preview Off disables tap capture immediately and CancelExport invokes the active cancel action");
            scope.Dispose();
            expect(!state.IsExporting && activeTap!.IsStopped && !state.CanCancel,
                "disposing the export scope stops the tap and resets ExportProgressState cleanly");
        }

        // Source probes: headless/CLI null tap preserved, ExportProgressCard wired without breaking MainWindow ratchets.
        var gpuExport = SourceProbe.Src("Services", "GpuExport.cs");
        var mainXaml = SourceProbe.Src("MainWindow.xaml");
        var queueXaml = SourceProbe.Src("Views", "RenderQueuePane.xaml");
        var cardXaml = SourceProbe.Src("Controls", "ExportProgressCard.xaml");
        expect(Has(gpuExport, "RunAsync(progress, cancellationToken, previewTap: null)")
               && Has(gpuExport, "previewTap?.TryCapture(") && Has(gpuExport, "previewTap?.ReportProgress("),
            "GpuExport keeps the null-tap headless/CLI overload intact and wires TryCapture and ReportProgress on the readback pipe");
        expect(Has(mainXaml, "<local:ExportProgressCard") && !Has(mainXaml, "LivePreview")
               && Has(queueXaml, "<local:ExportProgressCard") && Has(cardXaml, "IsLivePreviewEnabled"),
            "ExportProgressCard is wired into MainWindow and RenderQueuePane with Live Preview toggle inside the card");
    }

    // ----- 2. Off-thread MF.Dispose -----

    private sealed record FakeDecoder(int Id);

    private static void OffThreadMfDispose(Action<bool, string> expect)
    {
        var callerThread = Environment.CurrentManagedThreadId;
        var disposedOrder = new List<int>();
        var disposeThreads = new List<int>();
        var queue = new DecoderDisposalQueue<FakeDecoder>(item =>
        {
            if (item.Id == 1)
                Thread.Sleep(45);
            if (item.Id == 2)
                throw new InvalidOperationException("simulated teardown failure");
            lock (disposedOrder)
            {
                disposedOrder.Add(item.Id);
                disposeThreads.Add(Environment.CurrentManagedThreadId);
            }
        }, initCom: true);

        expect(!queue.WorkerStarted && queue.PendingCount == 0 && queue.DisposedCount == 0,
            "disposal queue starts lazy without spawning a background worker until the first decoder retires");

        var sw = Stopwatch.StartNew();
        queue.EnqueueRange([new FakeDecoder(1), new FakeDecoder(2), new FakeDecoder(3)]);
        sw.Stop();
        expect(sw.ElapsedMilliseconds < 25 && queue.WorkerStarted,
            "enqueuing retired decoders returns immediately without blocking the Compositor thread on 45 ms teardown");

        var idle = queue.WaitIdle(2000);
        var queueStopped = queue.DrainAndDispose(2000);
        expect(idle && queueStopped && queue.PendingCount == 0 && queue.DisposedCount == 3
               && disposedOrder.SequenceEqual([1, 3])
               && queue.LastDisposerThreadId != 0 && queue.LastDisposerThreadId != callerThread
               && disposeThreads.TrueForAll(t => t != callerThread),
            "background MTA worker disposes retired decoders off the Compositor thread in FIFO order with fault isolation");

        // Deterministic shutdown drains all queued work before returning and never strands post-drain enqueues.
        var lateDisposed = 0;
        var drainQueue = new DecoderDisposalQueue<FakeDecoder>(item =>
        {
            Thread.Sleep(20);
            Interlocked.Add(ref lateDisposed, item.Id);
        }, initCom: true);
        drainQueue.EnqueueRange([new FakeDecoder(10), new FakeDecoder(20)]);
        var drained = drainQueue.DrainAndDispose(2000);
        drainQueue.Enqueue(new FakeDecoder(5));
        expect(drained && drainQueue.PendingCount == 0 && Volatile.Read(ref lateDisposed) == 35,
            "DrainAndDispose deterministically finishes queued disposals before DX12 teardown and disposes late items safely");

        // Source probes across DecoderPool, MfVideoDecoder, and CompositorWorker.
        var pool = SourceProbe.Src("Compositor", "DecoderPool.cs");
        var lanes = SourceProbe.Src("Compositor", "DecoderPool.Lanes.cs");
        var mf = SourceProbe.Src("Compositor", "MfVideoDecoder.cs");
        var worker = SourceProbe.Src("Compositor", "CompositorWorker.cs");
        var cross = SourceProbe.Src("Compositor", "CompositorWorker.CrossAdapter.cs");
        var disposeBuried = SourceProbe.Member(lanes, "private void DisposeBuried()");
        var poolDispose = SourceProbe.Member(pool, "public void Dispose()");

        expect(Has(mf, "Interlocked.Exchange(ref _disposed, 1)")
               && Has(disposeBuried, "_disposer.EnqueueRange(buried);") && !Has(disposeBuried, ".Dispose()")
               && Has(lanes, "_disposer.Enqueue(decoder);"),
            "MfVideoDecoder.Dispose is idempotent and DecoderPool retires decoders through the off-thread disposal queue");
        expect(SourceProbe.InOrder(poolDispose, "_disposer.DrainAndDispose(3000)", "DisposedCleanly = joined && disposerStopped;", "if (!joined)\n            return;", "ClosePaceTimers();"),
            "DecoderPool.Dispose deterministically drains off-thread MF.Dispose work before freeing DX12 resources");
        expect(Has(worker, "decoders.WaitDisposalsIdle(") && Has(worker, "decoders?.DisposedCleanly ?? true")
               && Has(cross, "decoders?.DisposedCleanly ?? true"),
            "CompositorWorker waits for idle disposals before quiet GiveBack and gates gpu.Dispose on DisposedCleanly");
    }

    // ----- 3. Faster Multi-Track Seek Catch-Up -----

    private static void MultiTrackSeekCatchUp(Action<bool, string> expect)
    {
        // Safe skip cutoff leaves at least 4 frames / 0.15 s before target.
        var cutoff30 = D3D12VideoDecoder.SkipCutoffSeconds(10.0, 1.0 / 30);
        var cutoff10 = D3D12VideoDecoder.SkipCutoffSeconds(10.0, 0.1);
        expect(Math.Abs(cutoff30 - 9.85) < 1e-6 && Math.Abs(cutoff10 - 9.6) < 1e-6
               && double.IsNegativeInfinity(D3D12VideoDecoder.SkipCutoffSeconds(0.1, 1.0 / 30))
               && double.IsNegativeInfinity(D3D12VideoDecoder.SkipCutoffSeconds(double.NaN, 1.0 / 30)),
            "SkipCutoffSeconds keeps a >= 4-frame / 0.15 s full-decode safety margin before target and disables for tiny or invalid times");

        // H.264 non-reference skip rule: strictly nal_ref_idc == 0 between landing key frame and cutoff, never IDR or first frame after flush.
        const long landingTicks = 10_000_000;
        const long cutoffTicks = 50_000_000;
        expect(D3D12VideoDecoder.CanSkipH264(nalRefIdc: 0, isKey: false, afterFlush: false, time: 40_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && !D3D12VideoDecoder.CanSkipH264(nalRefIdc: 2, isKey: false, afterFlush: false, time: 40_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && !D3D12VideoDecoder.CanSkipH264(nalRefIdc: 0, isKey: true, afterFlush: false, time: 40_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && !D3D12VideoDecoder.CanSkipH264(nalRefIdc: 0, isKey: false, afterFlush: true, time: 40_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && !D3D12VideoDecoder.CanSkipH264(nalRefIdc: 0, isKey: false, afterFlush: false, time: landingTicks, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && !D3D12VideoDecoder.CanSkipH264(nalRefIdc: 0, isKey: false, afterFlush: false, time: 50_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && !D3D12VideoDecoder.CanSkipH264(nalRefIdc: 0, isKey: false, afterFlush: false, time: 40_000_000, landingTime: landingTicks, skipBeforeTicks: long.MinValue),
            "CanSkipH264 skips only discardable nal_ref_idc==0 pictures strictly between landing IDR and cutoff");

        // HEVC non-reference skip rule: strictly even VCL NAL 0..8 at top temporal sub-layer (never lower temporal layer or ref/IRAP).
        expect(D3D12VideoDecoder.CanSkipHevc(nalType: 0, temporalId: 0, maxSubLayers: 1, isIrap: false, afterFlush: false, time: 40_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && D3D12VideoDecoder.CanSkipHevc(nalType: 8, temporalId: 2, maxSubLayers: 3, isIrap: false, afterFlush: false, time: 40_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && !D3D12VideoDecoder.CanSkipHevc(nalType: 0, temporalId: 1, maxSubLayers: 3, isIrap: false, afterFlush: false, time: 40_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && !D3D12VideoDecoder.CanSkipHevc(nalType: 1, temporalId: 2, maxSubLayers: 3, isIrap: false, afterFlush: false, time: 40_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && !D3D12VideoDecoder.CanSkipHevc(nalType: 19, temporalId: 0, maxSubLayers: 1, isIrap: true, afterFlush: false, time: 40_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && !D3D12VideoDecoder.CanSkipHevc(nalType: 0, temporalId: 0, maxSubLayers: 1, isIrap: false, afterFlush: true, time: 40_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks)
               && !D3D12VideoDecoder.CanSkipHevc(nalType: 0, temporalId: 0, maxSubLayers: 1, isIrap: false, afterFlush: false, time: 50_000_000, landingTime: landingTicks, skipBeforeTicks: cutoffTicks),
            "CanSkipHevc skips only highest-temporal-layer non-reference VCL NALs (0,2,4,6,8) before cutoff and protects all reference/IRAP layers");

        // DecoderPool catch-up policy: never active on exactOnly/fallback/PreRoll; active for visible seeks and CutEntry stretches before keepFrom.
        var visSkip = DecoderPool.CatchUpSkipBefore(exactOnly: false, playing: false, stretch: false, visible: true, cutEntry: false, allowFastSkip: true, target: 10.0, keepFrom: 8.5, frameDuration: 1.0 / 30);
        var cutSkip = DecoderPool.CatchUpSkipBefore(exactOnly: false, playing: true, stretch: true, visible: false, cutEntry: true, allowFastSkip: true, target: 10.2, keepFrom: 10.0, frameDuration: 1.0 / 30);
        expect(Math.Abs(visSkip - 9.85) < 1e-6 && Math.Abs(cutSkip - 9.85) < 1e-6 && cutSkip < 10.0
               && double.IsNegativeInfinity(DecoderPool.CatchUpSkipBefore(exactOnly: true, playing: false, stretch: false, visible: true, cutEntry: false, allowFastSkip: true, target: 10.0, keepFrom: 8.5, frameDuration: 1.0 / 30))
               && double.IsNegativeInfinity(DecoderPool.CatchUpSkipBefore(exactOnly: false, playing: false, stretch: false, visible: true, cutEntry: false, allowFastSkip: false, target: 10.0, keepFrom: 8.5, frameDuration: 1.0 / 30))
               && double.IsNegativeInfinity(DecoderPool.CatchUpSkipBefore(exactOnly: false, playing: false, stretch: true, visible: false, cutEntry: false, allowFastSkip: true, target: 10.0, keepFrom: 8.0, frameDuration: 1.0 / 30)),
            "CatchUpSkipBefore activates for interactive visible seeks and CutEntry prefixes only, never for exact-frame exports, PreRoll or fallback retries");

        // Multi-track keyframe-first priority & landing yield policy.
        expect(DecoderPool.PrefersUnlandedVisible(exactOnly: false, playing: false, candidateVisible: true, bestVisible: true, candidateLanded: false, bestLanded: true)
               && !DecoderPool.PrefersUnlandedVisible(exactOnly: false, playing: false, candidateVisible: true, bestVisible: true, candidateLanded: true, bestLanded: false)
               && !DecoderPool.PrefersUnlandedVisible(exactOnly: true, playing: false, candidateVisible: true, bestVisible: true, candidateLanded: false, bestLanded: true)
               && !DecoderPool.PrefersUnlandedVisible(exactOnly: false, playing: true, candidateVisible: true, bestVisible: true, candidateLanded: false, bestLanded: true)
               && DecoderPool.ShouldYieldAfterLanding(exactOnly: false, playing: false, keyframeOnly: false, stillChasing: true)
               && !DecoderPool.ShouldYieldAfterLanding(exactOnly: true, playing: false, keyframeOnly: false, stillChasing: true)
               && !DecoderPool.ShouldYieldAfterLanding(exactOnly: false, playing: true, keyframeOnly: false, stillChasing: true)
               && !DecoderPool.ShouldYieldAfterLanding(exactOnly: false, playing: false, keyframeOnly: true, stillChasing: true)
               && !DecoderPool.ShouldYieldAfterLanding(exactOnly: false, playing: false, keyframeOnly: false, stillChasing: false),
            "multi-track IDR-first priority and post-landing yield activate only on paused interactive multi-track seeks still chasing forward");

        // Source probes: immediate IDR emission, HEVC RPS unref before skip, CloseGap skip-bridge guard, WithinReach resume, and VFR fallback.
        var d3d12 = SourceProbe.Src("Compositor", "D3D12VideoDecoder.cs");
        var mf = SourceProbe.Src("Compositor", "MfVideoDecoder.cs");
        var lanes = SourceProbe.Src("Compositor", "DecoderPool.Lanes.cs");
        var decodeHevc = SourceProbe.Member(d3d12, "private void DecodeHevc(");
        var took = SourceProbe.Member(mf, "private double Took(");
        var workOn = SourceProbe.Member(lanes, "private void WorkOn(");

        expect(Has(d3d12, "Queue(slot, immediate: wasAfterFlush);")
               && SourceProbe.InOrder(decodeHevc, "Unref(", "if (CanSkipHevc(", "NoteSkippedPicture(time);"),
            "D3D12VideoDecoder emits seek-landing IDRs immediately (1 decode) and updates HEVC RPS unref before skipping non-ref pictures");
        expect(Has(mf, "!double.IsNaN(_lastSeekTarget) && seconds <= _lastSeekTarget + FrameDuration")
               && SourceProbe.InOrder(took, "var bridgedSkip = _native is { MaxSkippedTime: not long.MinValue }", "if (!double.IsNaN(_runTime) && time > _runTime && !bridgedSkip)", "_cache?.CloseGap("),
            "MfVideoDecoder avoids redundant re-seeks after multi-track IDR yield and never bridges FrameCache.CloseGap across skipped non-ref pictures");
        expect(SourceProbe.InOrder(workOn, "var skipBefore = CatchUpSkipBefore(", "decoder.Step(", "DwellOnLanding(demand, source, target);",
                   "if (ShouldYieldAfterLanding(", "WaitForSiblingLandings(demand, source, target);", "if (allowFastSkip && decoder.SkippedInRun)", "allowFastSkip = false;")
               && Has(SourceProbe.Member(lanes, "private Demand? MostUrgent(long pick)"), "PrefersUnlandedVisible("),
            "DecoderPool wires multi-track IDR-first scheduling, safe non-ref catch-up skip, and VFR fallback recovery");
    }
}
