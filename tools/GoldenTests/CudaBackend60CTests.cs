using System.IO;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Tools.AiWorker;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0C optional CUDA pack backend policy: the control header's provider values stay as shipped (CUDA appended), only a DirectML
/// session off the shared ring on a CUDA-matched card tries CUDA, the HANDPEG_AI_CUDA switch turns it off, an absent pack resolves to
/// DirectML, and the editor's host reports the active backend (the placement's before any session).
/// </summary>
public static class CudaBackend60CTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("cuda-60c-backend-policy",
            "# CUDA pack policy: header values, DirectML-off-ring upgrade only, switch, labels, absent pack falls back to DirectML.",
            BackendPolicy);
        yield return GoldenKit.Case("cuda-60c-active-backend",
            "# The editor's AI host reports the active backend: the placement's until the worker's header names one.",
            ActiveBackend);
    }

    private static void BackendPolicy(Action<bool, string> expect)
    {
        expect((int)AiExecutionProvider.None == 0 && (int)AiExecutionProvider.DirectML == 1 && (int)AiExecutionProvider.Qnn == 2
               && (int)AiExecutionProvider.Cpu == 3 && (int)AiPlacements.CudaProvider == 4,
            "control header provider values: None 0, DirectML 1, QNN 2, CPU 3, CUDA 4 (appended)");
        expect(!AiPlacements.Shipped(false).Contains(AiPlacements.CudaProvider) && !AiPlacements.Shipped(true).Contains(AiPlacements.CudaProvider),
            "the runtime download never carries CUDA (an optional pack)");

        var upgrades = AiPlacements.TriesCuda(AiExecutionProvider.DirectML, onRing: false, cudaOrdinal: 0)
                       && AiPlacements.TriesCuda(AiExecutionProvider.DirectML, onRing: false, cudaOrdinal: 1);
        var keeps = !AiPlacements.TriesCuda(AiExecutionProvider.DirectML, onRing: true, cudaOrdinal: 0)
                    && !AiPlacements.TriesCuda(AiExecutionProvider.DirectML, onRing: false, cudaOrdinal: -1)
                    && new[] { AiExecutionProvider.None, AiExecutionProvider.Qnn, AiExecutionProvider.Cpu, AiPlacements.CudaProvider }
                        .All(asked => !AiPlacements.TriesCuda(asked, onRing: false, cudaOrdinal: 0));
        expect(upgrades && keeps, "only a DirectML session off the ring on a CUDA-matched card tries CUDA (ring, NPU, QNN, processor keep theirs)");

        expect(new[] { "0", " off ", "FALSE" }.All(AiPlacements.CudaSwitchedOff)
               && !new[] { null, "", "1", "on", "true" }.Any(AiPlacements.CudaSwitchedOff),
            AiPlacements.CudaVariable + " = 0 / off / false switches CUDA off; anything else leaves it on");
        expect(AiPlacements.Label(AiPlacements.CudaProvider) == "CUDA" && AiPlacements.Label(AiExecutionProvider.DirectML) == "DirectML"
               && AiPlacements.Label(AiExecutionProvider.Qnn) == "QNN" && AiPlacements.Label(AiExecutionProvider.Cpu) == "CPU"
               && AiPlacements.Label(AiExecutionProvider.None).Length == 0,
            "backend labels: CUDA, DirectML, QNN, CPU");

        var empty = Path.Combine(Path.GetTempPath(), "HandPegCudaBackend60C-" + Environment.ProcessId);
        Directory.CreateDirectory(empty);
        try
        {
            var probe = CudaPackManager.Probe(preferCuda: true, hasNvidiaDriver: true, isArm64: false, searchFolders: [empty]);
            expect(probe is { CudaAvailable: false, Resolution: CudaPackResolution.FallbackDirectMl, EffectiveProvider: AiExecutionProvider.DirectML },
                "an absent pack on an NVIDIA x64 machine resolves to DirectML, so sessions keep their placement");
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    private static void ActiveBackend(Action<bool, string> expect)
    {
        var arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        using var host = new AiWorkerHost(Path.Combine(Path.GetTempPath(), "HandPegNoSuchAiWorker.exe"), () => false,
            () => new AiHardware(-1, 0, 0, false, arm64), () => null);
        var placement = host.Placement.Provider;
        expect(host.WorkerProcessId == 0 && host.ActiveProvider == placement && host.ActiveBackend == AiPlacements.Label(placement),
            "with no worker running the active backend is the placement's provider and label");
    }
}
