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
        yield return GoldenKit.Case("vcn-gate-lane-table", "# Pure-C# PCI decode-lane table (NVIDIA/Intel/AMD/Qualcomm/unlisted) with sticky step-down on timeout or removal.", LaneTable);
        yield return GoldenKit.Case("vcn-gate-hardening", "# Deep-audit VCN hardening: AMD FFmpeg gate, handoff CopyToAsync, pooled fence wait, VideoEncode VCN serialization and retirement.", Hardening);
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

    // ----- (e) Pure-C# PCI decode-lane policy table & sticky step-down -----

    private static void LaneTable(Action<bool, string> expect)
    {
        VideoDecodePolicy.ResetStepDownForTests();
        try
        {
            // AMD (dual-VCN and single-VCN + unlisted default): always 1 queue, MaxInFlight = 2, no background D3D11VA, serialized VideoEncode.
            uint[] amdIds = [0x744C, 0x7550, 0x747E, 0x7480, 0x73BF, 0x15BF, 0x9999];
            expect(amdIds.All(id => VideoDecodePolicy.ForAdapter(Amd, id) is { Queues: 1, MaxInFlight: VideoDecodePolicy.AmdDecodesInFlight, AllowBackgroundD3D11Va: false, SerializeVideoEncode: true }),
                "every AMD GPU (including dual-VCN RX 7900 XTX / RX 9070 XT and unlisted) uses 1 queue, capped in-flight, no bg D3D11VA, serialized VideoEncode");

            // NVIDIA 1x / 2x / 3x+ NVDEC and conservative unlisted default.
            expect(VideoDecodePolicy.ForAdapter(Nvidia, 0x2684).Queues == 1 && VideoDecodePolicy.ForAdapter(Nvidia, 0x2704).Queues == 1
                   && VideoDecodePolicy.ForAdapter(Nvidia, 0x2C05).Queues == 1 && VideoDecodePolicy.ForAdapter(Nvidia, 0x2204).Queues == 1
                   && VideoDecodePolicy.ForAdapter(Nvidia, 0xFFFF).Queues == 1,
                "NVIDIA 1x NVDEC cards (RTX 4090/4080/5070 Ti/3090) and unlisted NVIDIA GPUs default conservatively to 1 queue");
            expect(VideoDecodePolicy.ForAdapter(Nvidia, 0x2B85).Queues == 2 && VideoDecodePolicy.ForAdapter(Nvidia, 0x2C02).Queues == 2,
                "NVIDIA 2x NVDEC cards (RTX 5090, RTX 5080) get 2 decode queues");
            expect(VideoDecodePolicy.ForAdapter(Nvidia, 0x26B1).Queues == 3 && VideoDecodePolicy.ForAdapter(Nvidia, 0x26B9).Queues == 3
                   && VideoDecodePolicy.ForAdapter(Nvidia, 0x27B8).Queues == 3 && VideoDecodePolicy.ForAdapter(Nvidia, 0x20B5).Queues == 3
                   && VideoDecodePolicy.ForAdapter(Nvidia, 0x2331).Queues == 3,
                "NVIDIA 3x+ NVDEC cards (RTX 6000 Ada, L40S, L4, A100, H100) get 3 decode queues");

            // Intel Arc 2x VDBox / MFX vs 1x VDBox and unlisted default.
            expect(VideoDecodePolicy.ForAdapter(Intel, 0xE20B).Queues == 2 && VideoDecodePolicy.ForAdapter(Intel, 0xE20C).Queues == 2
                   && VideoDecodePolicy.ForAdapter(Intel, 0x56A0).Queues == 2 && VideoDecodePolicy.ForAdapter(Intel, 0x56A1).Queues == 2
                   && VideoDecodePolicy.ForAdapter(Intel, 0x7D55).Queues == 2 && VideoDecodePolicy.ForAdapter(Intel, 0x7D51).Queues == 2
                   && VideoDecodePolicy.ForAdapter(Intel, 0x64A0).Queues == 2,
                "Intel 2x VDBox GPUs (Arc B580/B570, A770/A750, Meteor/Arrow/Lunar Lake) get 2 decode queues");
            expect(VideoDecodePolicy.ForAdapter(Intel, 0x56A5).Queues == 1 && VideoDecodePolicy.ForAdapter(Intel, 0xFFFF).Queues == 1,
                "Intel 1x VDBox (Arc A380) and unlisted Intel GPUs default conservatively to 1 queue");

            // Qualcomm Adreno (PCI and Windows on ARM ACPI 'QCOM') and unlisted vendor conservative default.
            expect(VideoDecodePolicy.ForAdapter(Qualcomm, 0x0001).Queues == 1 && VideoDecodePolicy.ForAdapter(VideoDecodePolicy.QualcommAcpiVendor, 0x0001).Queues == 1,
                "Qualcomm Adreno (PCI 0x5143 and ACPI QCOM) uses 1 decode queue");
            expect(VideoDecodePolicy.ForAdapter(0xCAFE, 0x1234) is { Queues: 1, MaxInFlight: > 0, AllowBackgroundD3D11Va: false, SerializeVideoEncode: true },
                "unlisted vendors fall back to conservative 1 queue, capped in-flight, no background D3D11VA, serialized VideoEncode");

            // Sticky runtime step-down keyed by AdapterLuid: collapses multi-queue GPUs to 1 queue (MaxInFlight = 1, serialized VideoEncode).
            const long luidA = 0x1001L, luidB = 0x2002L;
            expect(VideoDecodePolicy.EffectiveDecodeQueues(Nvidia, 0x26B1, luidA) == 3 && VideoDecodePolicy.EffectiveDecodesInFlight(Nvidia, 0x26B1, luidA) == 0
                   && !VideoDecodePolicy.EffectiveSerializeVideoEncode(Nvidia, 0x26B1, luidA),
                "before any fault RTX 6000 Ada runs 3 unbounded decode queues with independent VideoEncode");
            expect(VideoDecodePolicy.StepDown(luidA, "test timeout") && !VideoDecodePolicy.StepDown(luidA, "repeat")
                   && VideoDecodePolicy.IsSteppedDown(luidA) && !VideoDecodePolicy.IsSteppedDown(luidB),
                "StepDown latches stickily per adapter LUID once and leaves other adapters untouched");
            expect(VideoDecodePolicy.EffectiveDecodeQueues(Nvidia, 0x26B1, luidA) == 1 && VideoDecodePolicy.EffectiveDecodesInFlight(Nvidia, 0x26B1, luidA) == 1
                   && VideoDecodePolicy.EffectiveSerializeVideoEncode(Nvidia, 0x26B1, luidA)
                   && VideoDecodePolicy.EffectiveDecodeQueues(Intel, 0xE20B, luidB) == 2,
                "after step-down the faulted adapter collapses to 1 queue, MaxInFlight = 1 and serialized VideoEncode");

            var device = SourceProbe.Src("Compositor", "D3D12", "Dx12Device.cs");
            var queue = SourceProbe.Src("Compositor", "D3D12", "Dx12Queue.cs");
            expect(Has(SourceProbe.Member(queue, "internal static void TimedOut("), "gpu.StepDownDecodeLanes(what);")
                   && Has(SourceProbe.Member(device, "internal int CaptureRemoval("), "StepDownDecodeLanes(")
                   && Has(SourceProbe.Member(device, "public Dx12Queue? NextVideoDecode("), "var lanes = DecodeLanes;")
                   && Has(device, "MultiGpuPolicy.DecodeQueues(DecodeLanesOverride, VendorId, DeviceId, AdapterLuid)")
                   && Has(SourceProbe.Member(device, "public Dx12Queue? NextVideoDecode("), "VideoDecode3"),
                "TimedOut and CaptureRemoval trigger sticky step-down; NextVideoDecode dispatches across 1-3 queues by policy");
        }
        finally
        {
            VideoDecodePolicy.ResetStepDownForTests();
        }
    }

    // ----- (f) Deep-audit VCN hardening -----

    private static void Hardening(Action<bool, string> expect)
    {
        var amd = new GpuAdapter(0, "AMD Radeon RX 7900 XTX") { VendorId = Amd, DeviceId = 0x744C };
        var nv = new GpuAdapter(1, "NVIDIA GeForce RTX 4090") { VendorId = Nvidia, DeviceId = 0x2684 };
        var arc = new GpuAdapter(1, "Intel Arc B580") { VendorId = Intel, DeviceId = 0xE20B };
        expect(GpuAdapters.BackgroundDecodeArgumentsFor(-1, amd, [amd]).Count == 0
               && GpuAdapters.BackgroundDecodeArgumentsFor(-1, null, [amd]).Count == 0
               && GpuAdapters.BackgroundDecodeArgumentsFor(-2, nv, [nv]).Count == 0,
            "background FFmpeg never passes -hwaccel d3d11va or -hwaccel auto on AMD (nor when Processor Only)");
        expect(GpuAdapters.BackgroundDecodeArgumentsFor(-1, nv, [amd, nv]).SequenceEqual(["-hwaccel", "d3d11va", "-hwaccel_device", "1"])
               && GpuAdapters.BackgroundDecodeArgumentsFor(-1, arc, [amd, arc]).SequenceEqual(["-hwaccel", "d3d11va", "-hwaccel_device", "1"])
               && GpuAdapters.BackgroundDecodeArgumentsFor(-1, null, [nv]).SequenceEqual(["-hwaccel", "auto"]),
            "non-AMD background adapters (NVIDIA, Intel Arc) keep D3D11VA hardware decode arguments");

        var decoder = SourceProbe.Src("Compositor", "D3D12VideoDecoder.cs");
        expect(SourceProbe.InOrder(SourceProbe.Member(decoder, "public ulong CopyToAsync("), "if (picture.Slot is >= MaxSlots and < 2 * MaxSlots)", "return handoffValue;", "ref var s = ref _dpbState[picture.Slot];")
               && SourceProbe.InOrder(SourceProbe.Member(decoder, "private void ReleaseHandoff("), "_handoffDecoded != 0", "_queue.Fence.Wait(_handoffDecoded, 5000)", "copies.Wait(_copyValue, 5000)", "Com.Release(ref _handoffDpb);"),
            "CopyToAsync handles handed-off HEVC slots without out-of-bounds indexing; ReleaseHandoff waits for decode and copy");

        var cache = SourceProbe.Src("Compositor", "FrameCache.cs");
        expect(Has(SourceProbe.Member(cache, "internal bool WaitLanded("), "Dx12Fence.WaitRaw(") && !Has(SourceProbe.Member(cache, "internal bool WaitLanded("), "ManualResetEvent")
               && Has(SourceProbe.Member(cache, "private void Handed("), "gpu.Graphics.GpuWait(frame.ReadyFence, frame.ReadyValue"),
            "CachedFrame.WaitLanded uses pooled never-disposed fence events; FrameCache.Handed routes through Dx12Queue.GpuWait (DRED-checked)");

        var motion = SourceProbe.Src("Compositor", "HardwareMotion.cs");
        var sceneMotion = SourceProbe.Src("Compositor", "SceneRenderer.Motion.cs");
        var queue = SourceProbe.Src("Compositor", "D3D12", "Dx12Queue.cs");
        var device = SourceProbe.Src("Compositor", "D3D12", "Dx12Device.cs");
        var pool = SourceProbe.Src("Compositor", "DecoderPool.cs");
        expect(Has(SourceProbe.Member(motion, "public static HardwareMotion? TryCreate("), "gpu.VideoEncode")
               && !Has(motion, "Dx12Queue.Create(")
               && Has(SourceProbe.Member(motion, "public ulong Estimate("), "Dx12Queue.TimedOut(_gpu")
               && Has(SourceProbe.Member(motion, "public ulong Estimate("), "_queue.SubmitVideoEncode(_list,")
               && Has(SourceProbe.Member(queue, "public ulong SubmitVideoEncode("), "VideoDecodePolicy.EffectiveSerializeVideoEncode(")
               && Has(SourceProbe.Member(queue, "public ulong SubmitDecode("), "VideoDecodePolicy.EffectiveSerializeVideoEncode("),
            "HardwareMotion uses device-owned VideoEncode serialized with VideoDecode on VCN and throws TimedOut on allocator hang");
        expect(Has(SourceProbe.Member(sceneMotion, "private GpuTexture? HardwareFlowOf("), "GpuFrame.Retire(_gpu, _motion);")
               && Has(SourceProbe.Member(sceneMotion, "private GpuTexture? HardwareFlowOf("), "GpuFrame.Submit(_gpu);")
               && Has(SourceProbe.Member(sceneMotion, "private void DisposeMotion("), "GpuFrame.Retire(_gpu, _motion);")
               && Has(SourceProbe.Member(motion, "public void Dispose("), "RetireAll();")
               && HardwareMotion.SweepRetired() >= 0 && HardwareMotion.RetiredBundles == 0,
            "HardwareMotion disposal is fence-deferred through GpuFrame.Retire, same-frame reuse flushes Graphics, and busy motion bundles retire cleanly");
        expect(Has(SourceProbe.Member(pool, "public void Tidy("), "D3D12VideoDecoder.SweepRetired();")
               && Has(SourceProbe.Member(pool, "public void Tidy("), "HardwareMotion.SweepRetired();")
               && Has(SourceProbe.Member(device, "public void Dispose("), "D3D12VideoDecoder.SweepRetired();")
               && Has(SourceProbe.Member(device, "public void Dispose("), "HardwareMotion.SweepRetired();"),
            "DecoderPool.Tidy and Dx12Device.Dispose sweep retired decoder and motion bundles");
    }
}
