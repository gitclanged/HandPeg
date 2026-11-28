using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;

namespace HandPegGoldenTests;

/// <summary>
/// HandPeg.AiWorker.exe end to end (Pass 6.0B, the AiWorker golden): spawned by AiWorkerHost only after Frame 1, in a process and capped job
/// of its own; a frame handed over through the compositor's shared VRAM ring by its names and fences (the bridge made here on this process's
/// device, the worker's own device on the same adapter, no copy); a stale ring generation refused; a mid-inference kill; the respawn, its
/// back-off and the fallback after three crashes. The worker comes from its own build (tools\AiWorker\bin), beside this program, or
/// AiWorkerHost.ProgramVariable.
/// </summary>
public static class AiWorker60BTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("ai-worker-spawn-ring-round-trip", "# HandPeg.AiWorker.exe: spawned after Frame 1 in its own capped job; a frame through the shared ring by name; stale rings refused.", SpawnAndRing);
        yield return GoldenKit.Case("ai-worker-kill-respawn-fallback", "# HandPeg.AiWorker.exe: a mid-inference kill ends the job WorkerLost; the next use respawns; three crashes in a minute fall back.", KillRespawnFallback);
    }

    private static void SpawnAndRing(Action<bool, string> expect)
    {
        if (WorkerProgram() is not { } program)
        {
            expect(false, "HandPeg.AiWorker.exe is built (tools\\AiWorker)");
            return;
        }

        Dx12Device gpu;
        try
        {
            gpu = Dx12Device.Create(new Dx12DeviceOptions { AllowWarp = true, PipelineCacheFolder = "" });
        }
        catch (Exception ex) when (ex is HandPegApp.Compositor.Native.GpuException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            expect(false, "a D3D12 device: " + ex.Message);
            return;
        }

        using (gpu)
        {
            var layout = new AiRingLayout(64, 32);
            var compositor = "HandPegAiGolden" + Environment.ProcessId + "_" + Environment.TickCount64;
            var frameOne = false;
            var arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
            using var host = new AiWorkerHost(program, () => frameOne, () => new AiHardware(-1, gpu.AdapterLuid, 0, false, arm64), () => compositor);
            expect(!host.EnsureStarted() && host.WorkerProcessId == 0 && host.State == AiWorkerState.Idle, "nothing starts before Frame 1 (lazy: the host exists, no process)");

            frameOne = true;
            var ping = Run(host, new AiJobRequest(AiJobKind.Ping));
            var name = host.WorkerProcessId is var id and > 0 ? ProcessName(id) : "";
            expect(ping.Status == AiJobStatus.Done && name == "HandPeg.AiWorker" && host.WorkerProcessId != Environment.ProcessId,
                "the first use spawns HandPeg.AiWorker.exe, a process of its own, and a ping round-trips");
            var header = host.Header;
            expect(header.WorkerProcessId == host.WorkerProcessId && header.MemoryCapBytes == host.MemoryCapBytes && host.MemoryCapBytes >= AiWorkerPolicy.MinimumCap
                   && header.AdapterLuid == gpu.AdapterLuid && (AiWorkerState)header.State is AiWorkerState.Ready or AiWorkerState.Busy,
                "the worker reports itself: process, the capped job's limit, the compositor's adapter, Ready");

            if (AiTensorBridge.Unavailable(gpu) is { } why)
            {
                expect(false, "the shared ring: " + why);
                return;
            }

            using var bridge = AiTensorBridge.Create(gpu, compositor, 1, layout);
            using var source = AiBridgeContract.UniformSource(gpu, layout);
            var packed = bridge.Pack(1, source.Srv, 0);
            var ring = Run(host, new AiJobRequest(AiJobKind.RingFrame, Width: layout.Width, Height: layout.Height, Flags: 1, RingFrame: 1));
            var finished = bridge.WaitFinished(1, 5000);
            var failures = finished ? AiBridgeContract.CheckStandIn(gpu, bridge, layout, 1) : ["the output fence never reached frame 1"];
            foreach (var failure in failures)
                expect(false, failure);
            expect(packed && ring.Status == AiJobStatus.Done && finished && failures.Count == 0,
                "a frame packed here crosses to the worker by the ring's names, runs on its own device and comes back through the output fence (no copy)");

            var stale = Run(host, new AiJobRequest(AiJobKind.RingFrame, Width: layout.Width, Height: layout.Height, Flags: 2, RingFrame: 2));
            expect(stale.Status == AiJobStatus.StaleRing, "a ring generation the compositor never made is refused StaleRing");

            // F21: a Smart Lasso still from the ring (RingFrame != 0) is read once packed, which frees its slot (the output fence passes it).
            var lassoPacked = bridge.Pack(2, source.Srv, 0);
            var lasso = Run(host, new AiJobRequest(AiJobKind.SegmentEmbed, AiModelId.EdgeSam, FrameKey: 7, Width: layout.Width, Height: layout.Height, Flags: 1, RingFrame: 2));
            expect(lassoPacked && lasso.Status is AiJobStatus.Done or AiJobStatus.ModelMissing or AiJobStatus.Failed && bridge.WaitFinished(2, 5000),
                "a SegmentEmbed of a packed ring frame reads it on the worker and frees its slot (was refused Unsupported)");
            var lassoStale = Run(host, new AiJobRequest(AiJobKind.SegmentEmbed, AiModelId.EdgeSam, FrameKey: 7, Width: layout.Width, Height: layout.Height, Flags: 2, RingFrame: 3));
            var lassoUnpacked = Run(host, new AiJobRequest(AiJobKind.SegmentEmbed, AiModelId.EdgeSam, FrameKey: 7, Width: layout.Width, Height: layout.Height, Flags: 1, RingFrame: 9));
            expect(lassoStale.Status == AiJobStatus.StaleRing && lassoUnpacked.Status == AiJobStatus.TimedOut,
                "a ring still of a gone generation answers StaleRing and one never packed TimedOut");
            var evict = Run(host, new AiJobRequest(AiJobKind.EvictEmbeddings, AiModelId.EdgeSam, FrameKey: 7));
            expect(evict.Status == AiJobStatus.Done, "EvictEmbeddings is served (SegmentationHandler, its sole owner)");

            // F20: Prepare of RIFE warms its session at the ring's size before answering (ModelMissing where RIFE is not downloaded).
            var warm = Run(host, new AiJobRequest(AiJobKind.Prepare, AiModelId.Rife, Width: 64, Height: 32));
            expect(warm.Status is AiJobStatus.Done or AiJobStatus.ModelMissing, "Prepare of RIFE answers Done once warmed, else ModelMissing");
            expect(!Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Any(m => m.ModuleName.StartsWith("onnxruntime", StringComparison.OrdinalIgnoreCase)
                       || m.ModuleName.Equals("DirectML.dll", StringComparison.OrdinalIgnoreCase)),
                "the editor side never loads ONNX Runtime or DirectML");
        }
    }

    private static void KillRespawnFallback(Action<bool, string> expect)
    {
        if (WorkerProgram() is not { } program)
        {
            expect(false, "HandPeg.AiWorker.exe is built (tools\\AiWorker)");
            return;
        }

        var arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        using var host = new AiWorkerHost(program, () => true, () => new AiHardware(-1, 0, 0, false, arm64), () => "HandPegAiGoldenNoRing");
        var hold = host.RunAsync(new AiJobRequest(AiJobKind.Ping, Param0: 20_000), Patience);
        var busy = Until(() => (AiWorkerState)host.Header.State == AiWorkerState.Busy, 15_000);
        var (firstProcess, firstGeneration) = (host.WorkerProcessId, host.Generation);
        var clock = Stopwatch.StartNew();
        host.Kill();
        var lost = hold.Wait(5000) ? hold.Result : null;
        expect(busy && lost?.Status == AiJobStatus.WorkerLost && clock.ElapsedMilliseconds < 5000 && host.State == AiWorkerState.Lost,
            "a kill mid-inference ends the job WorkerLost at once (the editor never waits for the dead worker)");

        var respawned = host.EnsureStarted();
        var pong = Run(host, new AiJobRequest(AiJobKind.Ping));
        expect(respawned && host.Generation == firstGeneration + 1 && host.WorkerProcessId != firstProcess && pong.Status == AiJobStatus.Done,
            "the next use respawns at once: a new generation and process, jobs served again");

        host.Kill();
        var backedOff = !host.EnsureStarted();
        Thread.Sleep((int)AiWorkerRespawn.BackOffMilliseconds + 150);
        var again = host.EnsureStarted() && Run(host, new AiJobRequest(AiJobKind.Ping)).Status == AiJobStatus.Done;
        expect(backedOff && again, "after a second crash the respawn waits its back-off, then serves again");

        host.Kill();
        var fallback = host.State == AiWorkerState.Fallback && !host.EnsureStarted();
        var refused = Run(host, new AiJobRequest(AiJobKind.Ping));
        expect(fallback && refused.Status == AiJobStatus.WorkerLost && host.WorkerProcessId == 0,
            "three crashes within a minute: Fallback, no respawn, jobs answer WorkerLost at once (native paths)");
    }

    // ----- Helpers -----

    private static AiJobResult Run(AiWorkerHost host, AiJobRequest request) => host.RunAsync(request, Patience).GetAwaiter().GetResult();

    private static bool Until(Func<bool> condition, int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                return false;
            Thread.Sleep(20);
        }

        return true;
    }

    private static string ProcessName(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.ProcessName;
        }
        catch (ArgumentException)
        {
            return "";
        }
    }

    // The worker: the override, beside this program, else the newest build under tools\AiWorker\bin (this program's configuration first).
    private static string? WorkerProgram()
    {
        if (Environment.GetEnvironmentVariable(AiWorkerHost.ProgramVariable) is { Length: > 0 } custom && File.Exists(custom))
            return custom;
        var beside = Path.Combine(AppContext.BaseDirectory, AiWorkerProtocol.ExecutableName);
        if (File.Exists(beside))
            return beside;
        var bin = Path.Combine(SourceProbe.Root, "tools", "AiWorker", "bin");
        if (!Directory.Exists(bin))
            return null;
        var configuration = AppContext.BaseDirectory.Contains(@"\Release\", StringComparison.OrdinalIgnoreCase) ? @"\Release\" : @"\Debug\";
        return Directory.GetFiles(bin, AiWorkerProtocol.ExecutableName, SearchOption.AllDirectories)
            .OrderByDescending(path => path.Contains(configuration, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }
}
