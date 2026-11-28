using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services;
using HandPegApp.Services.Audio;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0B Wave 0 executable contract (HandPeg.AiWorker.exe, RIFE frame generation, DeepFilterNet3 ahead of the mixer, NPU Whisper).
/// Runtime lines check the frozen spine (AppSettings' AI section, AiPlacements, AiWorkerPolicy, AiWorkerRespawn, AiModels,
/// AiWorkerProtocol / AiWorkerArguments / AiControlLayout, FrameGeneration / RifeGovernor / RifeRingLayout, VoiceRing / VoiceRingLayout);
/// lines marked "Wave 1" read code Wave 0 does not own and stay red until it lands.
/// </summary>
public static class WaveContract6_0BTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("wave-contract-6-0b-settings", "# 1: AI worker settings (on/off, AI adapter, memory cap), Smart Lasso and voice models, the RIFE engine.", Settings);
        yield return GoldenKit.Case("wave-contract-6-0b-placement", "# 1: where AI runs (DirectML + QNN only), the memory cap, lazy start, respawn and fallback, models by device tier.", Placement);
        yield return GoldenKit.Case("wave-contract-6-0b-worker-protocol", "# 1: the worker's arguments, shared-object names and control mapping (header, job slots, payload windows).", Protocol);
        yield return GoldenKit.Case("wave-contract-6-0b-worker-wiring", "# Wave 1 (1): HandPeg.AiWorker.exe, its host in the editor, pinned downloads and the AiWorker golden.", WorkerWiring);
        yield return GoldenKit.Case("wave-contract-6-0b-rife-policy", "# 3: RIFE live only within the frame budget, exact when paused or exporting, the shader otherwise; its ring.", RifePolicy);
        yield return GoldenKit.Case("wave-contract-6-0b-rife-wiring", "# Wave 1 (3): the compositor's RIFE ring, the per-frame choice in SceneRenderer.Interpolate and the Speed & Time list.", RifeWiring);
        yield return GoldenKit.Case("wave-contract-6-0b-voice-ring", "# 3: lock-free single-producer single-consumer voice rings: whole-or-nothing, wrap-around, no allocation, two threads.", VoiceRings);
        yield return GoldenKit.Case("wave-contract-6-0b-voice-whisper-wiring", "# Wave 1 (3): DeepFilterNet3 ahead of the mixer in Studio Voice and Whisper on the NPU through the AI worker.", VoiceWiring);
    }

    // ----- 1: settings -----

    private static void Settings(Action<bool, string> expect)
    {
        var fresh = new AppSettings();
        expect(fresh.AiWorkerEnabled && fresh.AiAdapter == HardwareRoles.Auto && fresh.AiWorkerMemoryCapMb == 0,
            "defaults: AI on, AI adapter Auto (-1), memory cap Auto (0)");
        expect(fresh.SmartLassoModel == AppSettings.SmartLassoAuto && fresh.StudioVoiceModel == AppSettings.VoiceModelAuto && fresh.FrameInterpolationEngine == AppSettings.InterpolationAuto,
            "defaults: Smart Lasso model Auto by device tier (user decision), Studio Voice model Auto, interpolation Auto");
        expect(AppSettings.FrameInterpolationEngines.SequenceEqual(["auto", "shader", "vendor", "rife"]) && AppSettings.SmartLassoModels.SequenceEqual(["auto", "edgesam", "sam2"]),
            "the engine list adds rife after auto, shader and vendor; the lasso list is auto, edgesam, sam2");
        expect(AppSettings.AiAdapterNpu == -3 && HardwareRoles.Auto == -1 && HardwareRoles.ProcessorOnly == -2, "AI adapter values: -1 Auto, -2 Processor, -3 NPU, else a DXGI index");

        var changed = new AppSettings
        {
            AiWorkerEnabled = false, AiAdapter = AppSettings.AiAdapterNpu, AiWorkerMemoryCapMb = 3072, SmartLassoModel = AppSettings.SmartLassoSam2,
            StudioVoiceModel = AppSettings.VoiceModelNative, FrameInterpolationEngine = AppSettings.InterpolationRife,
        };
        var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(changed, AppSettingsJsonContext.Default.AppSettings), AppSettingsJsonContext.Default.AppSettings);
        expect(back is { AiWorkerEnabled: false, AiAdapter: AppSettings.AiAdapterNpu, AiWorkerMemoryCapMb: 3072, SmartLassoModel: AppSettings.SmartLassoSam2,
                StudioVoiceModel: AppSettings.VoiceModelNative, FrameInterpolationEngine: AppSettings.InterpolationRife },
            "every AI setting survives a save and load (appsettings.json)");

        var window = Concat(Path.Combine("src", "Dialogs"), "SettingsWindow*", SearchOption.TopDirectoryOnly);
        expect(Has(window, "AiAdapter") && Has(window, "AiWorkerMemoryCapMb") && Has(window, "AiWorkerEnabled"),
            "Wave 1: Settings > Export & Hardware shows AI on/off, the AI adapter and the memory cap (Settings Parity Ledger)");
        expect(Has(window, "SmartLassoModel") && Has(window, "StudioVoiceModel"), "Wave 1: Settings shows the Smart Lasso and Studio Voice models");
    }

    // ----- 1: placement, memory, start, respawn, models -----

    private static void Placement(Action<bool, string> expect)
    {
        var desktop = new AiHardware(0, 0x1111, 0, false, false);
        var vision = AiPlacements.Resolve(AiWorkload.Vision, HardwareRoles.Auto, desktop);
        var audio = AiPlacements.Resolve(AiWorkload.Audio, HardwareRoles.Auto, desktop);
        expect(vision is { Provider: AiExecutionProvider.DirectML, Device: AiDeviceKind.Gpu, AdapterIndex: 0, Luid: 0x1111, ZeroCopy: true } && audio == vision with { Why = audio.Why },
            "Auto without an NPU: DirectML on the Compositor GPU, zero-copy, for vision and audio");
        expect(AiPlacements.Resolve(AiWorkload.Vision, HardwareRoles.Auto, desktop with { CompositorAdapter = 1, CompositorLuid = 0x2222 }) is { AdapterIndex: 1, Luid: 0x2222, ZeroCopy: true },
            "Auto follows the compositor's adapter, never an automatic secondary GPU (Section 8)");

        var snapdragon = new AiHardware(0, 0x10, 0x20, true, true);
        expect(AiPlacements.Resolve(AiWorkload.Audio, HardwareRoles.Auto, snapdragon) is { Provider: AiExecutionProvider.Qnn, Device: AiDeviceKind.Npu, Luid: 0x20, ZeroCopy: false }
               && AiPlacements.Resolve(AiWorkload.Vision, HardwareRoles.Auto, snapdragon) is { Provider: AiExecutionProvider.DirectML, Device: AiDeviceKind.Gpu, ZeroCopy: true },
            "Auto on a Snapdragon: audio on the NPU through QNN, vision on the Compositor GPU");
        expect(AiPlacements.Resolve(AiWorkload.Audio, HardwareRoles.Auto, new AiHardware(0, 0x10, 0x30, false, false)) is { Provider: AiExecutionProvider.DirectML, Device: AiDeviceKind.Npu, Luid: 0x30 },
            "Auto with another NPU (x64): audio on it through DirectML");
        expect(AiPlacements.Resolve(AiWorkload.Audio, AppSettings.AiAdapterNpu, desktop) is { Device: AiDeviceKind.Gpu, ZeroCopy: true } npuless && npuless.Why.Contains("no NPU", StringComparison.Ordinal)
               && AiPlacements.Resolve(AiWorkload.Vision, AppSettings.AiAdapterNpu, snapdragon) is { Device: AiDeviceKind.Npu, Provider: AiExecutionProvider.Qnn },
            "NPU as chosen runs every workload there; without an NPU it is Auto, saying why");
        expect(AiPlacements.Resolve(AiWorkload.Vision, HardwareRoles.ProcessorOnly, snapdragon) is { Provider: AiExecutionProvider.Cpu, Device: AiDeviceKind.Processor, AdapterIndex: -1, ZeroCopy: false },
            "Processor as chosen: the CPU provider");
        expect(AiPlacements.Resolve(AiWorkload.Vision, 1, desktop) is { Provider: AiExecutionProvider.DirectML, AdapterIndex: 1, Luid: 0, ZeroCopy: false }
               && AiPlacements.Resolve(AiWorkload.Vision, 0, desktop) is { AdapterIndex: 0, Luid: 0x1111, ZeroCopy: true },
            "a card as chosen: honoured, zero-copy only when it is the compositor's");
        expect(AiPlacements.Shipped(arm64: false).SequenceEqual([AiExecutionProvider.DirectML, AiExecutionProvider.Cpu])
               && AiPlacements.Shipped(arm64: true).SequenceEqual([AiExecutionProvider.DirectML, AiExecutionProvider.Qnn, AiExecutionProvider.Cpu])
               && !Enum.GetNames<AiExecutionProvider>().Any(n => n.Contains("Cuda", StringComparison.OrdinalIgnoreCase) || n.Contains("Tensor", StringComparison.OrdinalIgnoreCase)),
            "providers per RID: DirectML (+ QNN on ARM64) and the processor; no CUDA (user decision)");

        const long Gb = 1L << 30, Mb = 1L << 20;
        expect(AiWorkerPolicy.MemoryCapBytes(0, 16 * Gb) == 4 * Gb && AiWorkerPolicy.MemoryCapBytes(0, 2 * Gb) == 1 * Gb && AiWorkerPolicy.MemoryCapBytes(0, 64 * Gb) == 8 * Gb
               && AiWorkerPolicy.MemoryCapBytes(0, 0) == 2 * Gb, "memory cap Auto: a quarter of RAM within 1-8 GB (8 GB of RAM assumed when unknown)");
        expect(AiWorkerPolicy.MemoryCapBytes(100, 16 * Gb) == 512 * Mb && AiWorkerPolicy.MemoryCapBytes(3072, 16 * Gb) == 3 * Gb && AiWorkerPolicy.MemoryCapBytes(65536, 16 * Gb) == 8 * Gb,
            "memory cap N MB: at least 512 MB, at most half of RAM");
        expect(!AiWorkerPolicy.MayStart(true, false, AiWorkerState.Idle) && !AiWorkerPolicy.MayStart(false, true, AiWorkerState.Idle)
               && AiWorkerPolicy.MayStart(true, true, AiWorkerState.Idle) && AiWorkerPolicy.MayStart(true, true, AiWorkerState.Lost)
               && !AiWorkerPolicy.MayStart(true, true, AiWorkerState.Fallback) && !AiWorkerPolicy.MayStart(true, true, AiWorkerState.Off) && !AiWorkerPolicy.MayStart(true, true, AiWorkerState.Ready),
            "lazy start: never before Frame 1, never with AI off or in Fallback; Idle or Lost start on use");

        const long now = 1_000_000;
        expect(AiWorkerRespawn.DelayMilliseconds([now], now) == 0 && AiWorkerRespawn.DelayMilliseconds([now - 1000, now], now) == AiWorkerRespawn.BackOffMilliseconds
               && AiWorkerRespawn.DelayMilliseconds([now - 2000, now - 1000, now], now) is null && AiWorkerRespawn.DelayMilliseconds([now - 70_000, now - 1000, now], now) == AiWorkerRespawn.BackOffMilliseconds,
            "respawn: at once after a crash, backed off after two, Fallback at three within 60 s (older crashes forgotten)");

        var big = new AiPlacement(AiExecutionProvider.DirectML, AiDeviceKind.Gpu, 0, 1, true, "");
        var npu = big with { Provider = AiExecutionProvider.Qnn, Device = AiDeviceKind.Npu, ZeroCopy = false };
        var cpu = big with { Provider = AiExecutionProvider.Cpu, Device = AiDeviceKind.Processor, ZeroCopy = false };
        expect(AiModels.PickSegmentation("auto", big, bigCard: true) == AiModelId.Sam2 && AiModels.PickSegmentation("auto", big, bigCard: false) == AiModelId.EdgeSam
               && AiModels.PickSegmentation("auto", npu, bigCard: true) == AiModelId.EdgeSam && AiModels.PickSegmentation("auto", cpu, bigCard: true) == AiModelId.EdgeSam
               && AiModels.PickSegmentation("bogus", big, bigCard: true) == AiModelId.Sam2,
            "Smart Lasso Auto by device tier: SAM-2 on a big discrete card, EdgeSAM elsewhere (unknown values are Auto)");
        expect(AiModels.PickSegmentation("sam2", npu, bigCard: false) == AiModelId.Sam2 && AiModels.PickSegmentation("edgesam", big, bigCard: true) == AiModelId.EdgeSam,
            "a model as chosen is honoured on any device");

        var ids = Enum.GetValues<AiModelId>().Where(id => id != AiModelId.None).ToArray();
        expect(ids.All(id => AiModels.All.Count(m => m.Id == id) == 1 && AiModels.Of(id).Files.Count > 0) && AiModels.All.Count == ids.Length,
            "the catalog has each model once (EdgeSAM, SAM-2, RIFE, DeepFilterNet3, Whisper), each with its files");
        expect(AiModels.Of(AiModelId.DeepFilterNet3).Files.All(f => f.Name.StartsWith("DeepFilterNet3", StringComparison.Ordinal) && f.Name.EndsWith(".onnx", StringComparison.Ordinal))
               && VoiceModels.ModelPattern == "DeepFilterNet3*.onnx"
               && AiModels.Folder == Path.Combine(AppPaths.Deps, "models") && AiModels.RuntimeFolder == Path.Combine(AppPaths.Deps, "onnxruntime"),
            "models in deps\\models and the runtime in deps\\onnxruntime, where Studio Voice already looks");
        expect(AiModels.RuntimeFiles(arm64: true).Any(f => f.Name == "onnxruntime_providers_qnn.dll") && !AiModels.RuntimeFiles(arm64: false).Any(f => f.Name.Contains("qnn", StringComparison.OrdinalIgnoreCase))
               && AiModels.RuntimeFiles(false).Any(f => f.Name == "DirectML.dll"), "the runtime download: DirectML everywhere, the QNN provider on ARM64 only");

        var folder = Path.Combine(Path.GetTempPath(), "HandPegAiModels" + Environment.ProcessId + "_" + Environment.TickCount64);
        Directory.CreateDirectory(folder);
        try
        {
            var rife = AiModels.Of(AiModelId.Rife).Files;
            var before = AiModels.Installed(AiModelId.Rife, folder);
            foreach (var file in rife)
                File.WriteAllBytes(Path.Combine(folder, file.Name), [1, 2, 3]);
            var after = AiModels.Installed(AiModelId.Rife, folder);
            File.WriteAllBytes(Path.Combine(folder, AiModels.Of(AiModelId.EdgeSam).Files[0].Name), [1]);
            expect(!before && after && !AiModels.Installed(AiModelId.EdgeSam, folder), "a model is installed only when all its files are there");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ----- 1: protocol -----

    private static void Protocol(Action<bool, string> expect)
    {
        const string Base = "HandPegAi1234", Compositor = "HandPegCompositor1234";
        string[] Names(int generation) =>
        [
            AiWorkerProtocol.Control(Base, generation), AiWorkerProtocol.JobEvent(Base, generation), AiWorkerProtocol.DoneEvent(Base, generation, AiRequester.Editor),
            AiWorkerProtocol.DoneEvent(Base, generation, AiRequester.Compositor), AiWorkerProtocol.VoiceRings(Base, generation), AiWorkerProtocol.RifeRingHeap(Compositor, generation), AiWorkerProtocol.RifeInputFence(Compositor, generation),
            AiWorkerProtocol.RifeOutputFence(Compositor, generation),
        ];
        string[] ring = [CompositorProtocol.AiRingHeap(Compositor, 1), CompositorProtocol.AiInputFence(Compositor, 1), CompositorProtocol.AiOutputFence(Compositor, 1)];
        expect(Names(1).Concat(Names(2)).Concat(ring).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2 * Names(1).Length + ring.Length,
            "every shared object's name is distinct per generation and from the AI ring's (no collision across a respawn)");
        expect(AiWorkerProtocol.ExecutableName == "HandPeg.AiWorker.exe" && AiWorkerProtocol.Argument == "--ai-worker" && AiWorkerProtocol.Magic == 0x49415048,
            "the worker is HandPeg.AiWorker.exe --ai-worker; the mapping starts with HPAI");

        var arguments = new AiWorkerArguments(Base, 3, 4321, Compositor, AiExecutionProvider.Qnn, -1, 0x0000_0001_0000_ABCD, 4L << 30);
        var line = arguments.Format();
        expect(AiWorkerArguments.Parse(line.Split(' ')) == arguments && AiWorkerArguments.Parse(["HandPeg.AiWorker.exe", .. line.Split(' ')]) == arguments,
            "arguments round-trip (after the program path too)");
        expect(AiWorkerArguments.Parse(line.Replace("Qnn", "Cuda", StringComparison.Ordinal).Split(' ')) is null && AiWorkerArguments.Parse(line.Replace(" " + (4L << 30), " 0", StringComparison.Ordinal).Split(' ')) is null
               && AiWorkerArguments.Parse(["--ai-worker", Base]) is null && AiWorkerArguments.Parse([]) is null,
            "malformed arguments parse to null (an unknown provider, no cap, missing values)");
        expect(Throws(() => (arguments with { BaseName = "two words" }).Format()) && Throws(() => (arguments with { CompositorBaseName = "-x" }).Format()),
            "names are single tokens: Format refuses spaces and option-like names");

        expect(Unsafe.SizeOf<AiControlHeader>() == AiControlLayout.HeaderBytes && Marshal.SizeOf<AiControlHeader>() == AiControlLayout.HeaderBytes
               && Unsafe.SizeOf<AiJobSlot>() == AiControlLayout.JobSlotBytes && Marshal.SizeOf<AiJobSlot>() == AiControlLayout.JobSlotBytes
               && Unsafe.SizeOf<AiSegmentPrompt>() == 12, "header 512 bytes, job slot 128, prompt point 12 (managed and marshalled alike)");
        expect(Disjoint(typeof(AiControlHeader), AiControlLayout.HeaderBytes) && Disjoint(typeof(AiJobSlot), AiControlLayout.JobSlotBytes),
            "no two header or job-slot fields overlap, and all fit their struct");
        expect(Marshal.OffsetOf<AiJobSlot>(nameof(AiJobSlot.Sequence)) == 0 && Marshal.OffsetOf<AiControlHeader>(nameof(AiControlHeader.Magic)) == 0
               && Marshal.OffsetOf<AiControlHeader>(nameof(AiControlHeader.Heartbeat)) % 8 == 0 && Marshal.OffsetOf<AiJobSlot>(nameof(AiJobSlot.FrameKey)) % 8 == 0
               && Marshal.OffsetOf<AiJobSlot>(nameof(AiJobSlot.RingFrame)) % 8 == 0,
            "Sequence and Magic lead; 64-bit fields are 8-byte aligned (atomic across processes)");

        var pages = true;
        for (var slot = 0; slot < AiControlLayout.JobSlots; slot++)
        {
            pages &= AiControlLayout.PayloadWindowOffset(slot) % AiControlLayout.PageBytes == 0 && AiControlLayout.JobSlotOffset(slot) + AiControlLayout.JobSlotBytes <= AiControlLayout.PayloadOffset
                     && AiControlLayout.JobSlotOffset(slot) >= AiControlLayout.HeaderBytes
                     && (slot == 0 || AiControlLayout.PayloadWindowOffset(slot) == AiControlLayout.PayloadWindowOffset(slot - 1) + AiControlLayout.PayloadWindowBytes);
        }

        expect(pages && AiControlLayout.PayloadWindowOffset(AiControlLayout.JobSlots - 1) + AiControlLayout.PayloadWindowBytes == AiControlLayout.MappingBytes
               && AiControlLayout.JobSlotOffset(AiControlLayout.JobSlots) == AiControlLayout.JobSlotOffset(0),
            "job slots follow the header; payload windows are page aligned, back to back, and end the mapping");
        expect(AiControlLayout.PayloadWindowBytes >= 1024 * 1024 && AiControlLayout.PayloadWindowBytes >= 60 * 16_000 * 2 && AiControlLayout.MappingBytes <= 32L << 20,
            "a window holds a 1024 x 1024 mask or 60 s of 16 kHz PCM16; the mapping stays within 32 MB");
        expect(SegmentRoundTrip(), "a 1024 x 1024 Smart Lasso round trip through an editor slot: the picture as NV12 in the window or by ring frame and generation, prompts in, the mask out");
        var (editorStart, editorCount) = AiControlLayout.SlotsOf(AiRequester.Editor);
        var (compositorStart, compositorCount) = AiControlLayout.SlotsOf(AiRequester.Compositor);
        expect(editorStart == 0 && editorCount > 0 && compositorStart == editorStart + editorCount && compositorCount > 0 && compositorStart + compositorCount == AiControlLayout.JobSlots
               && Enumerable.Range(0, AiControlLayout.JobSlots).All(s => AiControlLayout.RequesterOf(s) == (s < compositorStart ? AiRequester.Editor : AiRequester.Compositor)),
            "the editor's and the compositor worker's slots are disjoint and cover every slot (one producer per slot)");
        expect(Enum.GetValues<AiJobStatus>().All(s => s.IsFinal() == s >= AiJobStatus.Done) && !AiJobStatus.Running.IsFinal() && AiJobStatus.WorkerLost.IsFinal()
               && AiJobStatus.StaleRing.IsFinal() && AiJobStatus.NoEmbedding.IsFinal(),
            "Done and every failure (WorkerLost, TimedOut, ...) are final; Free, Pending and Running are not");
        expect(Enum.GetValues<AiModelId>().All(id => (int)id < 31), "every model has a bit in LoadedModels");
    }

    // A 1024 x 1024 Smart Lasso exchange through an editor slot of a real control mapping, each side through the slot's fields only:
    // SegmentEmbed with the picture as NV12 in the window (or, zero-copy, by ring frame and generation), then SegmentDecode with three
    // prompt points in and the worker's 8-bit mask back in the same window.
    private static unsafe bool SegmentRoundTrip()
    {
        const int Side = AiControlLayout.SegmentSide;
        var picture = AiControlLayout.Nv12Bytes(Side, Side);
        var mapping = (byte*)NativeMemory.AllocZeroed((nuint)AiControlLayout.MappingBytes);
        try
        {
            var (slot, _) = AiControlLayout.SlotsOf(AiRequester.Editor);
            ref var job = ref *(AiJobSlot*)(mapping + AiControlLayout.JobSlotOffset(slot));
            var window = mapping + AiControlLayout.PayloadWindowOffset(slot);
            var fits = picture == Side * Side * 3 / 2 && picture <= AiControlLayout.PayloadWindowBytes && AiControlLayout.RequesterOf(slot) == AiRequester.Editor;

            new Span<byte>(window, (int)picture).Fill(0x5A);
            job = new AiJobSlot { Kind = (int)AiJobKind.SegmentEmbed, Status = (int)AiJobStatus.Pending, Model = (int)AiModelId.Sam2, FrameKey = 0x1234, Width = Side, Height = Side, InputBytes = (int)picture };
            Volatile.Write(ref job.Sequence, 1);
            var embedded = Volatile.Read(ref job.Sequence) == 1 && (AiJobKind)job.Kind == AiJobKind.SegmentEmbed && job.InputBytes == picture && window[picture - 1] == 0x5A;
            Volatile.Write(ref job.Status, (int)AiJobStatus.Done);
            (job.InputBytes, job.RingFrame, job.Flags) = (0, 42, 3);
            var byRing = job.RingFrame == 42 && job.Flags == 3 && job.FrameKey == 0x1234 && job.InputBytes == 0;

            ReadOnlySpan<AiSegmentPrompt> prompts = [new(512, 512, 1), new(100, 900, 0), new(900, 100, 1)];
            MemoryMarshal.AsBytes(prompts).CopyTo(new Span<byte>(window, AiControlLayout.PayloadWindowBytes));
            job = new AiJobSlot { Kind = (int)AiJobKind.SegmentDecode, Status = (int)AiJobStatus.Pending, Model = (int)AiModelId.Sam2, FrameKey = 0x1234, Width = Side, Height = Side,
                InputBytes = prompts.Length * sizeof(AiSegmentPrompt) };
            Volatile.Write(ref job.Sequence, 2);
            var prompted = MemoryMarshal.Cast<byte, AiSegmentPrompt>(new ReadOnlySpan<byte>(window, job.InputBytes)).SequenceEqual(prompts) && job.RingFrame == 0;
            new Span<byte>(window, Side * Side).Fill(0xFF);
            job.OutputBytes = Side * Side;
            Volatile.Write(ref job.Status, (int)AiJobStatus.Done);
            var masked = ((AiJobStatus)Volatile.Read(ref job.Status)).IsFinal() && job.OutputBytes <= AiControlLayout.PayloadWindowBytes && window[job.OutputBytes - 1] == 0xFF;
            Volatile.Write(ref job.Sequence, 0);
            return fits && embedded && byRing && prompted && masked;
        }
        finally
        {
            NativeMemory.Free(mapping);
        }
    }

    private static void WorkerWiring(Action<bool, string> expect)
    {
        var projects = Projects().Select(File.ReadAllText).ToArray();
        expect(projects.Any(p => Has(p, "<AssemblyName>HandPeg.AiWorker</AssemblyName>")), "Wave 1: a project builds HandPeg.AiWorker.exe");
        var app = File.ReadAllText(Path.Combine(SourceProbe.Root, "HandPegApp.csproj"));
        var src = Code(Concat("src", "*.cs", SearchOption.AllDirectories));
        expect(!Has(app, "OnnxRuntime") && !Regex.IsMatch(src, @"(LibraryImport|DllImport)\(\s*""(onnxruntime|DirectML)", RegexOptions.IgnoreCase),
            "HandPeg.exe never links ONNX Runtime or DirectML (the AI stays in the worker)");

        var worker = WorkerCode();
        expect(Has(worker, "AiWorkerArguments.Parse(") && Has(worker, "AiWorkerEndpoint.Open("), "Wave 1: the worker parses its arguments and opens the shared ring by name (AiWorkerEndpoint.Open)");
        expect(Regex.IsMatch(src, @"[:,]\s*IAiWorkerHost\b") && Has(src, "AiWorkerPolicy.MayStart(") && Has(src, "AiWorkerRespawn.DelayMilliseconds("),
            "Wave 1: the editor's IAiWorkerHost starts the worker lazily and respawns it by AiWorkerRespawn");
        expect(Has(src, "AiWorkerPolicy.MemoryCapBytes(") && Has(src, "ProcessMemoryLimit ="), "Wave 1: the worker's job object enforces the memory cap");
        expect(AiModels.All.SelectMany(m => m.Files).Concat(AiModels.RuntimeFiles(false)).Concat(AiModels.RuntimeFiles(true)).All(f => f.Pinned),
            "Wave 1: every model and runtime file is pinned (https, SHA-256, size) for the optional first-use download");
        var goldens = Code(Concat(Path.Combine("tools", "GoldenTests"), "*.cs", SearchOption.TopDirectoryOnly).Replace(File.ReadAllText(ThisFile()), "", StringComparison.Ordinal));
        expect(Has(goldens, "\"ai-worker"), "Wave 1: the AiWorker golden (spawn, ring round trip, mid-inference kill, respawn, fallback)");
    }

    // ----- 3: RIFE -----

    private static void RifePolicy(Action<bool, string> expect)
    {
        const string Rife = AppSettings.InterpolationRife;
        expect(FrameGeneration.Choose(Rife, FrameGenMode.Live, rifeReady: true, liveFits: true, vendorUsable: false) == FrameGenPath.Rife,
            "rife live within the budget: RIFE");
        expect(FrameGeneration.Choose(Rife, FrameGenMode.Live, rifeReady: true, liveFits: false, vendorUsable: false) == FrameGenPath.Shader,
            "rife live over the budget: the shader for that frame (never a dropped frame)");
        expect(FrameGeneration.Choose(Rife, FrameGenMode.Paused, true, false, false) == FrameGenPath.RifeExact && FrameGeneration.Choose(Rife, FrameGenMode.Export, true, false, false) == FrameGenPath.RifeExact,
            "rife paused or exporting: exact RIFE, waited for");
        expect(Enum.GetValues<FrameGenMode>().All(mode => FrameGeneration.Choose(Rife, mode, rifeReady: false, liveFits: true, vendorUsable: true) == FrameGenPath.Shader),
            "rife not ready (AI off, worker lost, model missing): the shader in every mode");
        expect(FrameGeneration.Choose("auto", FrameGenMode.Paused, true, true, true) == FrameGenPath.Shader && FrameGeneration.Choose("shader", FrameGenMode.Live, true, true, true) == FrameGenPath.Shader
               && FrameGeneration.Choose(null, FrameGenMode.Export, true, true, true) == FrameGenPath.Shader && FrameGeneration.Choose("bogus", FrameGenMode.Live, true, true, true) == FrameGenPath.Shader,
            "auto, shader and unknown engines: the shader (Auto never starts the AI worker)");
        expect(FrameGeneration.Choose("vendor", FrameGenMode.Live, false, false, vendorUsable: true) == FrameGenPath.Vendor && FrameGeneration.Choose("vendor", FrameGenMode.Live, true, true, vendorUsable: false) == FrameGenPath.Shader,
            "vendor: the hardware when usable, else the shader");
        expect(FrameGeneration.Normalize("rife") == "rife" && FrameGeneration.Normalize("RIFE") == "auto" && FrameGeneration.Normalize(null) == "auto", "engine names are exact; anything else is auto");

        var governor = default(RifeGovernor);
        var probe = governor.LiveAllowed(1000 / 60.0, 0) && double.IsNaN(governor.LatencyMs);
        governor.Observe(10, onTime: true, now: 0);
        var fits = governor.LiveAllowed(1000 / 60.0, 1) && governor.LatencyMs == 10;
        governor.Observe(30, onTime: true, now: 10);
        var slow = !governor.LiveAllowed(1000 / 60.0, 20) && governor.LiveAllowed(1000 / 30.0, 20) && Math.Abs(governor.LatencyMs - 14) < 1e-9;
        expect(probe && fits && slow, "the governor: unmeasured RIFE may run (it measures itself); the average must stay within 75% of the frame interval");
        governor.Observe(5, onTime: false, now: 1000);
        var cooling = !governor.LiveAllowed(1000, 1000 + FrameGeneration.CoolDownMilliseconds - 1) && governor.LiveAllowed(1000, 1000 + FrameGeneration.CoolDownMilliseconds);
        expect(cooling && !governor.LiveAllowed(0, 1_000_000) && !governor.LiveAllowed(double.NaN, 1_000_000), "a late result pauses live RIFE for 2 s (no flicker between engines); no budget, no RIFE");
        governor.Reset();
        expect(double.IsNaN(governor.LatencyMs) && governor.LiveAllowed(16, 0), "Reset forgets the measurements and the cool-down");

        expect(RifeRingLayout.For(1920, 1080, RifeRingLayout.LivePixels) == new RifeRingLayout(1024, 576) && RifeRingLayout.For(1080, 1920, RifeRingLayout.LivePixels) == new RifeRingLayout(576, 1024)
               && RifeRingLayout.For(3840, 2160, RifeRingLayout.ExportPixels) == new RifeRingLayout(3840, 2176) && RifeRingLayout.For(640, 360, RifeRingLayout.LivePixels) == new RifeRingLayout(640, 352),
            "inference sizes: 1080p live 1024 x 576, UHD export full size padded to 2176, small sources never upscaled");
        var snapped = true;
        foreach (var (w, h) in new[] { (1920, 1080), (1280, 720), (1000, 1000), (3840, 1600), (720, 480), (7680, 4320), (1, 1), (321, 181) })
        {
            foreach (var cap in new[] { RifeRingLayout.LivePixels, RifeRingLayout.ExportPixels })
            {
                var size = RifeRingLayout.For(w, h, cap);
                snapped &= size.Width % RifeRingLayout.Multiple == 0 && size.Height % RifeRingLayout.Multiple == 0 && size.Width >= 32 && size.Height >= 32
                           && (w < 320 || h < 320 || Math.Abs((double)size.Width / size.Height / ((double)w / h) - 1) < 0.05);
            }
        }

        expect(snapped, "every inference size is a multiple of 32 and keeps the source's aspect within 5%");
        var layout = RifeRingLayout.For(1920, 1080, RifeRingLayout.LivePixels);
        var aligned = true;
        for (var slot = 0; slot < RifeRingLayout.Slots; slot++)
        {
            aligned &= new[] { layout.FrameAOffset(slot), layout.FrameBOffset(slot), layout.TimestepOffset(slot), layout.OutputOffset(slot) }.All(o => o % 65536 == 0)
                       && layout.OutputOffset(slot) + layout.OutputBytes == (slot + 1 < RifeRingLayout.Slots ? layout.FrameAOffset(slot + 1) : layout.HeapBytes);
        }

        expect(aligned && layout.FrameBytes >= 3UL * 1024 * 576 * 2 && layout.TimestepBytes >= 1024UL * 576 * 2 && RifeRingLayout.SlotOf(RifeRingLayout.Slots + 1) == 1,
            "RIFE ring: FrameA, FrameB, Timestep, Output per slot, 64 KB aligned, back to back, slots wrap");
    }

    private static void RifeWiring(Action<bool, string> expect)
    {
        var interpolate = Code(Source("Compositor", "SceneRenderer.Interpolate.cs"));
        expect(Has(interpolate, "FrameGeneration.Choose(") && Has(interpolate, "RifeGovernor"), "Wave 1: SceneRenderer.Interpolate asks FrameGeneration.Choose per frame and keeps a RifeGovernor");
        var src = Code(Concat("src", "*.cs", SearchOption.AllDirectories));
        expect(Has(src, "RifeRingLayout.For(") && Has(src, "AiWorkerProtocol.RifeRingHeap(") && Has(src, "AiWorkerProtocol.RifeOutputFence("),
            "Wave 1: the compositor worker makes the RIFE ring and its fences on its adapter");
        expect(Has(WorkerCode(), "AiJobKind.Interpolate"), "Wave 1: the worker runs RIFE on Interpolate jobs");
        var speed = Code(Source("Views", "EffectsPane.Speed.cs"));
        expect(Has(speed, "AppSettings.InterpolationRife") || Has(speed, "AppSettings.FrameInterpolationEngines"), "Wave 1: the Speed & Time engine list offers RIFE");
    }

    // ----- 3: voice rings -----

    private static unsafe void VoiceRings(Action<bool, string> expect)
    {
        expect(VoiceRing.BytesFor(VoiceRingLayout.Capacity) == VoiceRing.HeaderBytes + VoiceRingLayout.Capacity * 4L && VoiceRingLayout.InputOffset(0) == 0
               && VoiceRingLayout.OutputOffset(0) == VoiceRingLayout.RingBytes && VoiceRingLayout.InputOffset(1) == 2 * VoiceRingLayout.RingBytes
               && VoiceRingLayout.OutputOffset(1) == 3 * VoiceRingLayout.RingBytes && VoiceRingLayout.MappingBytes == 4 * VoiceRingLayout.RingBytes,
            "the voice mapping: per channel an input ring, then an output ring");
        expect(System.Numerics.BitOperations.IsPow2(VoiceRingLayout.Capacity) && VoiceRingLayout.Capacity >= 8 * StudioVoiceEffect.Latency && VoiceRing.HeaderBytes >= 128,
            "16384-sample rings (a power of two, many times Studio Voice's latency); the two counters on separate cache lines");

        var buffer = NativeMemory.AllocZeroed((nuint)VoiceRing.BytesFor(8));
        try
        {
            expect(Throws(() => new VoiceRing(buffer, 6)) && Throws(() => new VoiceRing(null, 8)), "a ring needs memory and a power-of-two capacity");
            var ring = new VoiceRing(buffer, 8);
            Span<float> five = [1, 2, 3, 4, 5], four = [6, 7, 8, 9], out3 = stackalloc float[3], out8 = stackalloc float[8], one = stackalloc float[1];
            var wrote = ring.TryWrite(five) && ring.Available == 5 && ring.Space == 3;
            var refused = !ring.TryWrite(four) && ring.Available == 5;
            var read = ring.TryRead(out3) && out3.SequenceEqual([1f, 2, 3]) && ring.Available == 2;
            Span<float> six = [10, 11, 12, 13, 14, 15];
            var wrapped = ring.TryWrite(six) && ring.Available == 8 && ring.TryRead(out8) && out8.SequenceEqual([4f, 5, 10, 11, 12, 13, 14, 15]);
            var empty = !ring.TryRead(one) && ring.Available == 0 && ring.Written == 11 && ring.Read == 11;
            expect(wrote && refused && read && wrapped && empty, "whole or nothing: a block that does not fit is refused untouched; reads wrap in order; an empty ring refuses");

            Span<float> block = stackalloc float[4];
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                ring.TryWrite(block);
                ring.TryRead(block);
            }

            expect(GC.GetAllocatedBytesForCurrentThread() == allocated, "TryWrite and TryRead never allocate (the mixer thread's rule)");
        }
        finally
        {
            NativeMemory.Free(buffer);
        }

        expect(TwoThreads(), "two threads: a million samples cross in order, the producer and consumer never wait on each other");
    }

    // A producer writing 1..N in blocks of 96 and a consumer reading blocks of 64 through a 1024-sample ring, spinning (never locking) on
    // full and empty. Every exit (done, a mismatch, the deadline, a throw) stops and joins the producer before the ring's memory is freed;
    // a producer that does not end in time keeps it (a leak, never a use after free).
    private static unsafe bool TwoThreads()
    {
        const int Total = 1 << 20, Capacity = 1024;
        var memory = NativeMemory.AllocZeroed((nuint)VoiceRing.BytesFor(Capacity));
        var ring = new VoiceRing(memory, Capacity);
        var stop = 0;
        var producer = new Thread(() =>
        {
            Span<float> block = stackalloc float[96];
            var next = 1;
            while (next <= Total && Volatile.Read(ref stop) == 0)
            {
                var count = Math.Min(block.Length, Total - next + 1);
                for (var i = 0; i < count; i++)
                    block[i] = next + i;
                if (ring.TryWrite(block[..count]))
                    next += count;
                else
                    Thread.SpinWait(8);
            }
        }) { IsBackground = true };
        var ok = true;
        var expected = 1;
        var joined = false;
        try
        {
            producer.Start();
            Span<float> take = stackalloc float[64];
            var deadline = Environment.TickCount64 + 20_000;
            while (expected <= Total && Environment.TickCount64 < deadline)
            {
                var count = Math.Min(take.Length, Total - expected + 1);
                if (!ring.TryRead(take[..count]))
                {
                    Thread.SpinWait(8);
                    continue;
                }

                for (var i = 0; i < count; i++)
                    ok &= take[i] == expected + i;
                expected += count;
            }
        }
        finally
        {
            Volatile.Write(ref stop, 1);
            joined = !producer.IsAlive || producer.Join(5000);
            if (joined)
                NativeMemory.Free(memory);
        }

        return ok && expected == Total + 1 && joined;
    }

    private static void VoiceWiring(Action<bool, string> expect)
    {
        var src = Code(Concat("src", "*.cs", SearchOption.AllDirectories));
        expect(Regex.IsMatch(src, @"[:,]\s*IAheadVoiceModel\b") && Has(src, "AiWorkerProtocol.VoiceRings("), "Wave 1: a DeepFilterNet3 IAheadVoiceModel streams over the voice rings");
        var voice = Code(Source("Services", "Audio", "StudioVoice.cs"));
        expect(Has(voice, ".TryClean(") && Has(src, "AppSettings.Current.StudioVoiceModel"),
            "Wave 1: Studio Voice takes the model's block when it came back, else the native result, as AppSettings.StudioVoiceModel says");
        expect(Has(WorkerCode(), "AiJobKind.VoiceStart") && Has(WorkerCode(), "AiJobKind.Transcribe"), "Wave 1: the worker streams DeepFilterNet3 and transcribes with Whisper");
        var updater = Code(Source("Services", "DependencyUpdater.cs"));
        expect(Has(updater, "NpuSpeechBuildInstalled") && !Has(updater, "NpuSpeechBuildInstalled => false") && Has(src, "AiJobKind.Transcribe"),
            "Wave 1: NPU captions run Whisper in the AI worker (CaptionGenerator's NPU choice is real)");
    }

    // ----- Helpers -----

    private static bool Has(string text, string token) => text.Contains(token, StringComparison.Ordinal);

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    // True when no two instance fields of an explicit-layout struct overlap and every field ends within its size.
    private static bool Disjoint(Type type, int size)
    {
        var spans = new List<(int At, int Bytes)>();
        foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var at = OffsetOf(type, field.Name);
            var bytes = field.GetCustomAttribute<FixedBufferAttribute>() is { } fixedBuffer
                ? fixedBuffer.Length * Marshal.SizeOf(fixedBuffer.ElementType == typeof(char) ? typeof(short) : fixedBuffer.ElementType)
                : Marshal.SizeOf(field.FieldType);
            if (at < 0)
                return false;
            spans.Add((at, bytes));
        }

        spans.Sort();
        for (var i = 0; i < spans.Count; i++)
        {
            if (spans[i].At + spans[i].Bytes > size || (i > 0 && spans[i - 1].At + spans[i - 1].Bytes > spans[i].At))
                return false;
        }

        return spans.Count > 0;
    }

    private static int OffsetOf(Type type, string field)
    {
        try
        {
            return (int)Marshal.OffsetOf(type, field);
        }
        catch (ArgumentException)
        {
            return -1;
        }
    }

    // The repository's own projects: the root's, and every one under src and tools (never bin, obj or local).
    private static IEnumerable<string> Projects() =>
        Directory.GetFiles(SourceProbe.Root, "*.csproj", SearchOption.TopDirectoryOnly)
            .Concat(new[] { "src", "tools" }.Select(folder => Path.Combine(SourceProbe.Root, folder)).Where(Directory.Exists)
                .SelectMany(folder => Directory.GetFiles(folder, "*.csproj", SearchOption.AllDirectories)))
            .Where(p => !Generated(p));

    private static bool Generated(string path) =>
        path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || path.Contains(Path.DirectorySeparatorChar + "local" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    // The AI worker's own sources: every .cs of a project whose assembly is HandPeg.AiWorker, plus its compiled-in links under src.
    private static string WorkerCode()
    {
        var text = new System.Text.StringBuilder();
        foreach (var project in Projects())
        {
            if (!Has(File.ReadAllText(project), "<AssemblyName>HandPeg.AiWorker</AssemblyName>"))
                continue;
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(project)!, "*.cs", SearchOption.AllDirectories).Where(p => !Generated(p)))
                text.Append(File.ReadAllText(file)).Append('\n');
        }

        return Code(text.ToString());
    }

    private static string ThisFile() => Path.Combine(SourceProbe.Root, "tools", "GoldenTests", "WaveContract6_0BTests.cs");

    private static string Source(params string[] parts)
    {
        var path = Path.GetFullPath(Path.Combine([SourceProbe.Root, "src", .. parts]));
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static string Concat(string folder, string pattern, SearchOption option)
    {
        var path = Path.Combine(SourceProbe.Root, folder);
        return Directory.Exists(path) ? string.Concat(Directory.GetFiles(path, pattern, option).Where(p => !Generated(p)).Select(File.ReadAllText)) : "";
    }

    // The text with its // and /* */ comments removed (string and character literals kept whole).
    private static string Code(string text)
    {
        var code = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : ' ';
            if (ch == '/' && next == '/')
            {
                while (i < text.Length && text[i] != '\n')
                    i++;
                code.Append('\n');
            }
            else if (ch == '/' && next == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? text.Length : close + 1;
                code.Append(' ');
            }
            else if (ch is '"' or '\'')
            {
                var verbatim = ch == '"' && i > 0 && (text[i - 1] == '@' || (text[i - 1] == '$' && i > 1 && text[i - 2] == '@'));
                var at = i;
                for (i++; i < text.Length && text[i] != '\n'; i++)
                {
                    if (!verbatim && text[i] == '\\')
                        i++;
                    else if (text[i] == ch && !(verbatim && i + 1 < text.Length && text[i + 1] == '"'))
                        break;
                    else if (verbatim && text[i] == '"')
                        i++;
                }

                code.Append(text, at, Math.Min(i + 1, text.Length) - at);
            }
            else
            {
                code.Append(ch);
            }
        }

        return code.ToString();
    }
}
