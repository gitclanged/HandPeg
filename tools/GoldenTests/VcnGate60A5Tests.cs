using System.Diagnostics;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A5 fix for BugCheck 0x119 (VIDEO_SCHEDULER_INTERNAL_ERROR, Param1 1) on AMD: (a) background strip workers never own a native
/// D3D12 Video decoder, (b) the viewport worker keeps native reference-only decode and on AMD submits every decode on one VideoDecode queue
/// with a bounded in-flight count, (c) nothing a decode may still touch is reset or released before its fence (retired on timeout), and
/// (d) strip work yields the decode engine during every playback and scrub.
/// </summary>
public static class VcnGate60A5Tests
{
    private const uint Amd = 0x1002, Nvidia = 0x10DE, Intel = 0x8086, Qualcomm = 0x5143;

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("vcn-gate-strip-no-native", "# Background strip workers never instantiate a native D3D12 Video decoder.", StripNoNative);
        yield return GoldenKit.Case("vcn-gate-amd-one-queue", "# AMD: one VideoDecode queue, bounded in-flight decodes; native reference-only decode stays on.", AmdOneQueue);
        yield return GoldenKit.Case("vcn-gate-fence-retire", "# Allocators, DPB, heap and outputs never go before their fences; a timeout retires them.", FenceRetire);
        yield return GoldenKit.Case("vcn-gate-strip-yield", "# Strip decode work yields during every playback and scrub hold.", StripYield);
    }

    private static int Index(string text, string token) => SourceProbe.IndexOf(text, token);

    private static bool Has(string text, string token) => SourceProbe.IndexOf(text, token) >= 0;

    // ----- (a) -----

    private static void StripNoNative(Action<bool, string> expect)
    {
        expect(!VideoDecodePolicy.NativeAllowed(backgroundWorker: true) && VideoDecodePolicy.NativeAllowed(backgroundWorker: false),
            "native D3D12 Video decode is the viewport worker's only, on every vendor");
        expect(!VideoDecodePolicy.CardDecodeAllowed(Amd, backgroundWorker: true) && VideoDecodePolicy.CardDecodeAllowed(Amd, backgroundWorker: false)
               && VideoDecodePolicy.CardDecodeAllowed(Nvidia, true) && VideoDecodePolicy.CardDecodeAllowed(Intel, true),
            "a background worker on AMD keeps off the decode engine through FFmpeg too");
        var flags = VideoDecodePolicy.SoftwareDecodeBit | VideoDecodePolicy.BackgroundWorkerBit;
        expect(VideoDecodePolicy.IsBackground(VideoDecodePolicy.BackgroundWorkerBit) && VideoDecodePolicy.HardwareRequested(VideoDecodePolicy.BackgroundWorkerBit)
               && !VideoDecodePolicy.HardwareRequested(flags) && VideoDecodePolicy.IsBackground(flags) && !VideoDecodePolicy.IsBackground(0) && VideoDecodePolicy.HardwareRequested(0),
            "the request bits: CPU decode and background worker apart");

        var strip = SourceProbe.Src("Services", "GpuProgramStrip.cs");
        var films = SourceProbe.Src("Services", "GpuFilmstrips.cs");
        var preview = SourceProbe.Src("Services", "GpuPreviewEngine.cs");
        var export = SourceProbe.Src("Services", "GpuExport.cs");
        expect(Has(strip, "backgroundDecode: true") && Has(films, "backgroundDecode: true") && !Has(preview, "backgroundDecode") && !Has(export, "backgroundDecode"),
            "the Overview Scrubber and filmstrip workers start as background workers; the viewport and export workers do not");
        var client = SourceProbe.Src("Services", "CompositorClient.cs");
        var lanes = SourceProbe.Src("Compositor", "DecoderPool.Lanes.cs");
        expect(Has(client, "(backgroundDecode ? VideoDecodePolicy.BackgroundWorkerBit : 0)")
               && SourceProbe.InOrder(SourceProbe.Member(lanes, "private MfVideoDecoder? OpenFor("), "VideoDecodePolicy.HardwareRequested(request)", "new MfVideoDecoder(",
                   "background: VideoDecodePolicy.IsBackground(request)"),
            "the client's flag reaches every decoder the worker opens");
        var mf = SourceProbe.Src("Compositor", "MfVideoDecoder.cs");
        var native = SourceProbe.Member(mf, "private void OpenNative(");
        var refused = Index(native, "if (!VideoDecodePolicy.NativeAllowed(Background))");
        expect(refused >= 0 && refused < Index(native, "D3D12VideoDecoder.TryCreate("),
            "OpenNative refuses a background worker before any ID3D12VideoDecoder is made (the one choke point)");
        expect(Has(mf, "VideoDecodePolicy.NativeAllowed(background) && D3D12VideoDecoder.Unavailable(gpu.D3D12) is null")
               && Has(mf, "Open(hardware && VideoDecodePolicy.NativeAllowed(Background) && D3D12VideoDecoder.Unavailable(_gpu.D3D12) is null);")
               && Has(mf, "FfmpegOnCard(gpu) && CardAllowed") && Has(SourceProbe.Member(mf, "private void OpenWithFfmpeg("), "_hardwareWanted && CardAllowed"),
            "every open path (first open, the FFmpeg preference's MF revert, FFmpeg on the card) asks the policy");
    }

    // ----- (b) -----

    private static void AmdOneQueue(Action<bool, string> expect)
    {
        expect(VideoDecodePolicy.SingleDecodeQueue(Amd) && !VideoDecodePolicy.SingleDecodeQueue(Nvidia) && !VideoDecodePolicy.SingleDecodeQueue(Intel)
               && !VideoDecodePolicy.SingleDecodeQueue(Qualcomm), "AMD alone funnels every decoder onto one VideoDecode queue");
        expect(VideoDecodePolicy.DecodesInFlight(Amd) is >= 1 and <= 2 && VideoDecodePolicy.DecodesInFlight(Nvidia) == 0 && VideoDecodePolicy.DecodesInFlight(Intel) == 0,
            "AMD caps the queue at 1-2 decodes in flight; other vendors are unbounded");
        expect(Dx12Queue.InFlightRoom(0, 2) == 0 && Dx12Queue.InFlightRoom(1, 2) == 0 && Dx12Queue.InFlightRoom(2, 2) == 1 && Dx12Queue.InFlightRoom(9, 2) == 8
               && Dx12Queue.InFlightRoom(9, 1) == 9 && Dx12Queue.InFlightRoom(9, 0) == 0,
            "with N in flight the next submission waits for the one N back (cap 1: the last; no cap: none)");

        var device = SourceProbe.Src("Compositor", "D3D12", "Dx12Device.cs");
        expect(SourceProbe.InOrder(SourceProbe.Member(device, "public Dx12Queue? NextVideoDecode("), "VideoDecodePolicy.SingleDecodeQueue(VendorId) ? VideoDecode", "VideoDecode2")
               && SourceProbe.InOrder(SourceProbe.Member(device, "private Dx12Queue MakeQueue("), "if (type == D3D12.CommandListVideoDecode)",
                   "made.MaxInFlight = VideoDecodePolicy.DecodesInFlight(VendorId);", "Volatile.Write(ref field, made);"),
            "on AMD every native decoder records for VideoDecode, whose cap is set before any decoder sees the queue");
        var queue = SourceProbe.Member(SourceProbe.Src("Compositor", "D3D12", "Dx12Queue.cs"), "public ulong SubmitDecode(");
        expect(SourceProbe.InOrder(queue, "lock (_submitGate)", "InFlightRoom(Fence.LastSignaled, MaxInFlight)", "!Fence.Wait(mustReach, 5000)", "TimedOut(_gpu",
                   "GpuWait(after, afterValue)", "Queue.ExecuteCommandLists(1, &list);", "value = SignalLocked();"),
            "under one lock: wait for room (bounded, a hang throws), the copy's GPU wait, execute, signal");
        var decoder = SourceProbe.Src("Compositor", "D3D12VideoDecoder.cs");
        var submit = SourceProbe.Member(decoder, "private void Submit(");
        expect(Has(submit, "_lastSubmitted = _queue.SubmitDecode(_list, copies, copied);") && !Has(submit, "_queue.Submit(") && !Has(submit, "_queue.GpuWait("),
            "every DecodeFrame / DecodeFrame1 goes through SubmitDecode (no GPU wait outside the queue's lock)");
        var configure = SourceProbe.Member(decoder, "private bool Configure(");
        expect(Has(configure, "var referenceOnly = (flags & D3D12Video.ConfigReferenceOnlyAllocations) != 0;") && Has(configure, "D3D12Video.ResourceFlagReferenceOnly")
               && !Has(decoder, "0x1002") && !Has(decoder, "AmdVendor") && !Has(SourceProbe.Member(decoder, "public static string? Unavailable("), "Vendor"),
            "the viewport worker keeps native reference-only decode on AMD (no vendor gate on the native path)");
    }

    // ----- (c) -----

    private static void FenceRetire(Action<bool, string> expect)
    {
        var decoder = SourceProbe.Src("Compositor", "D3D12VideoDecoder.cs");
        var submit = SourceProbe.Member(decoder, "private void Submit(");
        expect(SourceProbe.InOrder(submit, "!_queue.Fence.Wait(_allocatorDone[_current], 5000)", "Dx12Queue.TimedOut(", "EnsureBitstream(size);",
                   "ID3D12CommandAllocator::Reset (video)"), "an allocator (and its bitstream) is reset only after its last decode's fence; a timeout throws first");
        expect(SourceProbe.InOrder(SourceProbe.Member(decoder, "private bool Configure("), "WaitIdle();", "ReleaseDecoder();", "CreateDecoder(")
               && SourceProbe.InOrder(SourceProbe.Member(decoder, "public void Flush("), "WaitIdle();", "Array.Clear(_dpbState);", "ReleaseHandoff();"),
            "reconfigure and seek wait for the last decode and copy before the DPB, heap and decoder are forgotten or remade");
        var idle = SourceProbe.Member(decoder, "private void WaitIdle(");
        expect(SourceProbe.InOrder(idle, "_queue.Fence.Wait(_lastSubmitted, 5000)", "Dx12Queue.TimedOut(", "copies.Wait(_copyValue, 5000)", "Dx12Queue.TimedOut("),
            "WaitIdle throws on timeout (device hung, the worker restarts) instead of returning to a release");
        expect(SourceProbe.InOrder(SourceProbe.Member(decoder, "private void ReleaseHandoff("), "copies.Wait(_copyValue, 5000)", "Dx12Queue.TimedOut(", "Com.Release(ref _handoffDpb);"),
            "the handoff array goes only after its last copy");
        var dispose = SourceProbe.Member(decoder, "public void Dispose(");
        expect(SourceProbe.InOrder(dispose, "_queue.Fence.Wait(_lastSubmitted, 2000)", "copies.Wait(_copyValue, 2000)", "if (busy && _gpu.CaptureRemoval() >= 0)",
                   "RetireAll();", "return;", "ReleaseDecoder();") && !Has(dispose, "_queue.IsDone(") && !Has(dispose, "copies.Completed"),
            "Dispose retires a busy decoder's objects instead of releasing (or leaking) them, and never throws on a removed device");
        var retire = SourceProbe.Src("Compositor", "D3D12VideoDecoder.Retire.cs");
        var all = SourceProbe.Member(retire, "private void RetireAll(");
        var objects = new[] { "_list1", "_dpb", "_out", "_heap", "_decoder", "_handoffDpb", "_bitstreams[i]", "_allocators[i]", "_list", "_video" };
        expect(objects.All(o => Has(all, "Take(ref " + o + ");")) && SourceProbe.InOrder(all, "Com.AddRef(decode);", "Com.AddRef(copy);", "Retirement.Add("),
            "every decode object is retired, with its own references to the decode and copy fences");
        expect(SourceProbe.InOrder(SourceProbe.Member(retire, "internal static int SweepRetired("), "Passed(bundle.DecodeFence, bundle.DecodeValue)",
                   "Passed(bundle.CopyFence, bundle.CopyValue)", "Com.Release(ref bundle.Objects[i]);")
               && Has(SourceProbe.Member(decoder, "public static D3D12VideoDecoder? TryCreate("), "SweepRetired();") && Has(dispose, "SweepRetired();"),
            "retired objects go once both fences pass, swept at every decoder create and dispose");
        expect(D3D12VideoDecoder.SweepRetired() >= 0 && D3D12VideoDecoder.RetiredBundles == 0, "nothing is retired in a quiet process");
    }

    // ----- (d) -----

    private static void StripYield(Action<bool, string> expect)
    {
        WorkScheduler.IsPlaying = false;
        try
        {
            var quiet = !WorkScheduler.DecodeEnginePaused && WorkScheduler.WhenDecodeEngineFreeAsync(CancellationToken.None).IsCompleted;
            WorkScheduler.IsPlaying = true;
            var playing = WorkScheduler.DecodeEnginePaused;
            var wait = WorkScheduler.WhenDecodeEngineFreeAsync(CancellationToken.None);
            var waited = !wait.IsCompleted;
            WorkScheduler.IsPlaying = false;
            var resumed = wait.Wait(2000);
            expect(quiet && playing && waited && resumed && !WorkScheduler.DecodeEnginePaused,
                "strip decode yields for every playback, whatever Pause background work while playing says, and resumes after it");

            WorkScheduler.HoldBackground(TimeSpan.FromMilliseconds(150));
            var held = WorkScheduler.DecodeEnginePaused;
            var clock = Stopwatch.StartNew();
            while (WorkScheduler.DecodeEnginePaused && clock.ElapsedMilliseconds < 3000)
                Thread.Sleep(20);
            expect(held && !WorkScheduler.DecodeEnginePaused, "a scrub hold pauses strip decode too, and lets it go after");
        }
        finally
        {
            WorkScheduler.IsPlaying = false;
        }

        var strip = SourceProbe.Src("Services", "GpuProgramStrip.cs");
        var films = SourceProbe.Src("Services", "GpuFilmstrips.cs");
        expect(Has(strip, "var pause = WorkScheduler.DecodeEnginePausePoint();") && Has(strip, "await WorkScheduler.WhenDecodeEngineFreeAsync(work.Token);")
               && !Has(strip, "WorkScheduler.PausePoint()") && !Has(strip, "WhenBackgroundMayRunAsync"),
            "the Overview Scrubber pauses and waits on the decode-engine rule");
        expect(Has(films, "Pause = WorkScheduler.DecodeEnginePausePoint()") && Has(films, "await WorkScheduler.WhenDecodeEngineFreeAsync(token);")
               && !Has(films, "WorkScheduler.PausePoint()") && !Has(films, "WhenBackgroundMayRunAsync"),
            "the filmstrips pause and wait on the decode-engine rule");
        expect(SourceProbe.InOrder(SourceProbe.Member(strip, "private bool MayGoOn("), "if (job.Pause is not { } pause || !pause())")
               && Has(strip, "if (!MayGoOn(job))"), "the strip checks the pause before every cell it publishes");
    }
}
