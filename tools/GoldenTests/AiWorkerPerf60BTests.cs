using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using HandPegApp.Compositor.AiBridge;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0B W3 perf contract (F8, F18, F20, F21): RIFE's session on the ring's device and queue with FrameA / FrameB / Timestep / Output
/// bound zero-copy and staging buffers made once per layout; Prepare warming RIFE before frame 1; the Smart Lasso's ring stills and its
/// NV12 conversion off the UI thread; one handler per job kind in HandPeg.AiWorker.exe (EvictEmbeddings is SegmentationHandler's alone).
/// </summary>
public static class AiWorkerPerf60BTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("ai-worker-rife-zero-copy", "# F18: RIFE runs on the ring's queue with its buffers bound zero-copy; staging allocates once per layout.", RifeZeroCopy);
        yield return GoldenKit.Case("ai-worker-rife-prepare-warm", "# F20: Prepare of RIFE warms its session at the ring's size; paused waits stay 2000 ms.", PrepareWarm);
        yield return GoldenKit.Case("ai-worker-handler-ownership", "# F8: one handler per job kind; EvictEmbeddings is SegmentationHandler's alone.", HandlerOwnership);
        yield return GoldenKit.Case("ai-worker-lasso-ring-off-ui", "# F21: Smart Lasso stills from the ring; NV12 made on the thread pool, not the UI thread.", LassoRingOffUi);
    }

    private static void RifeZeroCopy(Action<bool, string> expect)
    {
        var handler = Code(Worker("RifeHandler.cs"));
        var ring = Code(Worker("RifeHandler.Ring.cs"));
        expect(handler.Contains("OrtSession.Create(path, AiExecutionProvider.DirectML, Adapter(context), context.Device.DevicePointer, queue.Pointer)", StringComparison.Ordinal),
            "the RIFE session runs DirectML on the ring's device and the handler's own queue");
        expect(Has(ring, @"_queue\.GpuWait\(Input, frame\);\s*if \(!WriteTimestep\(slot, t\)\)") && ring.Contains("AiTensorBridge.Signal(_queue, Output, frame);", StringComparison.Ordinal),
            "the queue GPU-waits the input fence before the run and signals the output fence after it");
        expect(Has(ring, @"if \(_timestepCopied != 0 && !_queue\.Fence\.Wait\(_timestepCopied, PackedWithinMilliseconds\)\)\s*return false;\s*Com\.Check\(new D3D12ResourceRef\(_timestepUpload\)\.Map")
               && ring.Contains("_timestepCopied = _list.Submit();", StringComparison.Ordinal),
            "F38: the timestep upload buffer is rewritten only once its last copy's fence value completed");
        expect(Has(ring, @"finally\s*\{[^}]*if \(!done\)\s*_slotTimesteps\[slot\] = float\.NaN;"),
            "F38: a RunBound that timed out or threw never trusts the slot's timestep copy");
        expect(ring.Contains("layout.TimestepOffset(slot), layout.TimestepBytes", StringComparison.Ordinal) && ring.Contains("session.RunBound(", StringComparison.Ordinal)
               && ring.Contains("OrtSession.Wrap(timestep, [1, 1, h, w], OrtSession.TensorFloat16)", StringComparison.Ordinal),
            "the slot's Timestep part is placed beside FrameA / FrameB / Output and all four bind through IO binding");
        expect(Has(handler, @"session\.OnQueue && session\.Inputs\.Count == 3 && session\.InputTypes\.All\(type => type == OrtSession\.TensorFloat16\)")
               && Has(handler, @"if \(Bindable\(session\) && !_bindingFailed\)"),
            "zero-copy only when the session is on the queue and the model's signature and element types match the ring's FP16 buffers");
        var dispose = ring.IndexOf("public void Dispose()", ring.IndexOf("private sealed class Ring", StringComparison.Ordinal), StringComparison.Ordinal);
        expect(dispose > 0 && Has(ring[dispose..], @"_queue\.WaitIdle\(2000\)[\s\S]*OrtSession\.Unwrap\(tensor\)"),
            "bound tensors are unwrapped only after the queue is idle (ring recreation and Dispose)");
        var perFrame = ring.IndexOf("public bool RunBound(", StringComparison.Ordinal) is var from and > 0 && dispose > from ? ring[from..dispose] : "";
        expect(!handler.Contains("new float[", StringComparison.Ordinal) && !handler.Contains(".Concat(", StringComparison.Ordinal) && !ring.Contains(".Concat(", StringComparison.Ordinal)
               && perFrame.Contains("public void ReadFrames(", StringComparison.Ordinal) && !perFrame.Contains("new float[", StringComparison.Ordinal),
            "no float[] or Concat per frame: staging arrays are made once per layout (StagedInputs)");
        expect(Has(handler, @"_staging is \{ \} kept && kept\.Layout == layout && ReferenceEquals\(kept\.Session, session\) \? kept"),
            "the staged inputs are kept while the layout and session stay");
    }

    private static void PrepareWarm(Action<bool, string> expect)
    {
        var handlers = Code(Worker("AiJobHandlers.cs"));
        var rife = Code(Worker("RifeHandler.cs"));
        expect(Has(handlers, @"model == AiModelId\.Rife[\s\S]*rife\.Warm\(context, job\.Width, job\.Height\) is var warmed and not AiJobStatus\.Done[\s\S]*return warmed;"),
            "Prepare of RIFE answers Done only once RifeHandler.Warm made and compiled the session (else its status)");
        expect(Has(rife, @"internal AiJobStatus Warm\([\s\S]*Session\(context\)[\s\S]*session\.Run\(staging\.Tensors\)[\s\S]*_warmed = layout;"),
            "Warm makes the session and runs it once at the ring's size");
        expect(Has(rife, @"internal AiJobStatus Warm\([\s\S]*?if \(width < RifeRingLayout\.Multiple \|\| height < RifeRingLayout\.Multiple\)\s*return AiJobStatus\.Failed;"),
            "F39: a dimensionless or undersized Prepare never reports RIFE warmed");
        expect(FrameGeneration.ExactTimeoutMilliseconds == 2000, "paused frames still wait at most 2000 ms for the exact in-between");
        var interpolate = Code(Source("Compositor", "SceneRenderer.Interpolate.cs"));
        expect(interpolate.Contains("ring.WaitReady(FrameGeneration.ExactTimeoutMilliseconds, whileAlive: mode == FrameGenMode.Export, ceiling)", StringComparison.Ordinal),
            "exports keep waiting while the worker's heartbeat advances");
    }

    private static void HandlerOwnership(Action<bool, string> expect)
    {
        var service = Code(Worker("AiWorkerService.cs"));
        expect(Has(service, @"if \(!_handlers\.TryAdd\(kind, handler\)\)\s*throw new InvalidOperationException"),
            "a second handler of a kind throws instead of being dropped silently");

        // The worker's handlers by reflection over its own build: every kind has one owner, EvictEmbeddings SegmentationHandler.
        if (WorkerAssembly() is not { } worker)
        {
            expect(false, "HandPeg.AiWorker.dll is built (tools\\AiWorker\\bin)");
            return;
        }

        var contract = worker.GetType("HandPegApp.Tools.AiWorker.IAiJobHandler");
        var kindsProperty = contract?.GetProperties().Single(p => p.PropertyType == typeof(IReadOnlyList<AiJobKind>));
        var owners = new Dictionary<AiJobKind, List<string>>();
        foreach (var type in worker.GetTypes().Where(t => contract is not null && !t.IsAbstract && !t.IsInterface && contract.IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) is not null))
        {
            var handler = Activator.CreateInstance(type)!;
            var kinds = (IEnumerable<AiJobKind>)kindsProperty!.GetValue(handler)!;
            foreach (var kind in kinds)
            {
                if (!owners.TryGetValue(kind, out var list))
                    owners[kind] = list = [];
                list.Add(type.Name);
            }

            (handler as IDisposable)?.Dispose();
        }

        var doubled = owners.Where(o => o.Value.Count > 1).Select(o => o.Key + ": " + string.Join(", ", o.Value)).ToList();
        expect(owners.Count > 0 && doubled.Count == 0, "every job kind has one handler" + (doubled.Count > 0 ? " (two: " + string.Join("; ", doubled) + ")" : ""));
        expect(owners.TryGetValue(AiJobKind.EvictEmbeddings, out var evict) && evict.SequenceEqual(["SegmentationHandler"])
               && owners.TryGetValue(AiJobKind.Trim, out var trim) && trim.SequenceEqual(["HousekeepingHandler"]),
            "EvictEmbeddings is SegmentationHandler's alone; Trim stays HousekeepingHandler's");
    }

    private static void LassoRingOffUi(Action<bool, string> expect)
    {
        var segmentation = Code(Worker("SegmentationHandler.cs"));
        expect(Has(segmentation, @"if \(job\.RingFrame != 0\)[\s\S]*context\.ZeroCopy[\s\S]*context\.Ring\(job\.Flags, new AiRingLayout\(w, h\)\)[\s\S]*AiJobStatus\.StaleRing[\s\S]*ReadPacked\([\s\S]*AiJobStatus\.TimedOut")
               && segmentation.Contains("Normalised(window[..(w * h * 3 / 2)], w, h, scale)", StringComparison.Ordinal),
            "SegmentEmbed reads a ring still once packed (StaleRing, TimedOut) and keeps the payload NV12 path");
        var lasso = Code(Source("Dialogs", "MaskDrawWindow.SmartLasso.cs"));
        expect(Has(lasso, @"await Task\.Run\(\(\) => Nv12Of\([\s\S]*?\)\)[^;]*;\s*if \(ticket != _lassoTicket \|\| _closing\.IsCancellationRequested\)\s*return \(LassoOutcome\.Cancelled, null\);\s*_lassoPicture = picture;"),
            "SegmentAsync converts a new still to NV12 on the thread pool, then drops a superseded or closing request");
        var take = lasso.IndexOf("TakeLassoPixels()\n", StringComparison.Ordinal);
        var end = take >= 0 ? lasso.IndexOf("LassoKey(BitmapSource", take, StringComparison.Ordinal) : -1;
        var body = end > take ? lasso[take..end] : "";
        expect(body.Contains("CopyPixels(", StringComparison.Ordinal) && !body.Contains("Nv12Of(", StringComparison.Ordinal),
            "the UI thread only reads the still's pixels (FormatConvertedBitmap / CopyPixels)");
    }

    private static bool Has(string text, string pattern) => Regex.IsMatch(text, pattern);

    private static Assembly? WorkerAssembly()
    {
        var bin = Path.Combine(SourceProbe.Root, "tools", "AiWorker", "bin");
        if (!Directory.Exists(bin))
            return null;
        var configuration = AppContext.BaseDirectory.Contains(@"\Release\", StringComparison.OrdinalIgnoreCase) ? @"\Release\" : @"\Debug\";
        var path = Directory.GetFiles(bin, "HandPeg.AiWorker.dll", SearchOption.AllDirectories)
            .OrderByDescending(p => p.Contains(configuration, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        return path is null ? null : Assembly.LoadFrom(path);
    }

    private static string Worker(string file)
    {
        var path = Path.Combine(SourceProbe.Root, "tools", "AiWorker", file);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static string Source(params string[] parts)
    {
        var path = Path.GetFullPath(Path.Combine([SourceProbe.Root, "src", .. parts]));
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    // The text with its // comments removed (enough for these sources: no /* */ blocks, no // inside the strings matched).
    private static string Code(string text) =>
        string.Join("\n", text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(line => line.TrimStart().StartsWith("//", StringComparison.Ordinal) ? "" : line));
}
