using System.IO;
using HandPegApp.Tools.AvSync;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A3 (W3 F1, F2): the D3D11/D3D12 A/B report AvSync and SeekBench share (tools\AvSync\BackendAb.cs, compiled in here). A file
/// with no pair to compare (empty, D3D12 runs only, or no D3D11 run of the same workload) is inconclusive (exit 2), never "holds the
/// baseline"; an unpaired exploratory key beside a real pair does not fail the report; an unmet --backend warns once per run, with or
/// without --ab-out.
/// </summary>
public static class BackendAb60A3Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return Case("d3d12-60a3-ab-pairing",
            "# The D3D12 A/B report pairs runs or says it compared none, exit 2 (Pass 6.0A3 F1); an unmet --backend warns once per run (F2).",
            Pairing);
    }

    private static BackendAb.Sample Run(string backend, int frames, int late = 0, string scenario = "seek clip.mp4") =>
        new("SeekBench", scenario, backend, backend, "card", 300, 4.0, 6.0, frames, frames, late, -1, 100L << 20, 0, "2026-11-26T00:00:00.0000000Z",
            "PCI 1002:744C test card", "clip.mp4", 1920, 1080, "tool default");

    // The report's last line (its verdict), the keys it compared and its exit code.
    private static (string Verdict, string Report, int Pairs, int Exit) Judge(params BackendAb.Sample[] samples)
    {
        var report = BackendAb.Compare(samples, out var regressed, out var pairs);
        return (report.TrimEnd().Split('\n')[^1].Trim(), report, pairs, BackendAb.ExitCode(regressed, pairs));
    }

    private static void Pairing(Action<bool, string> expect)
    {
        const string None = "A/B: no paired D3D11/D3D12 runs to compare.";
        var empty = Judge();
        expect(empty is { Pairs: 0, Exit: 2, Verdict: None }, "an empty file compares no pair: inconclusive, exit 2");

        var only12 = Judge(Run("d3d12", 600));
        expect(only12 is { Pairs: 0, Exit: 2, Verdict: None } && only12.Report.Contains("unpaired: only d3d12 measured", StringComparison.Ordinal),
            "D3D12 runs only: unpaired, never 'holds the D3D11 baseline', exit 2");

        var mismatch = Judge(Run("d3d11", 300), Run("d3d12", 600));
        expect(mismatch is { Pairs: 0, Exit: 2, Verdict: None } && mismatch.Report.Contains("no d3d11 run of the same workload (600 frames)", StringComparison.Ordinal),
            "a D3D11 baseline of another workload does not pair: exit 2");

        var holds = Judge(Run("d3d11", 600), Run("d3d12", 600), Run("d3d12", 900, scenario: "seek other.mp4"));
        expect(holds is { Pairs: 1, Exit: 0, Verdict: "A/B: D3D12 holds the D3D11 baseline." },
            "one real pair holds (exit 0); an unpaired exploratory key beside it does not fail the report");

        var later = Judge(Run("d3d11", 600), Run("d3d12", 600, late: 3));
        expect(later is { Pairs: 1, Exit: 3, Verdict: "A/B: D3D12 regressed against the D3D11 baseline." }, "a pair with more late frames regresses: exit 3");

        expect(BackendAb.Compare([Run("d3d12", 600)], out var regressed) == only12.Report && !regressed,
            "the two-argument Compare overload still reports the same text");

        var folder = Path.Combine(Path.GetTempPath(), "HandPegGolden-ab-" + Environment.ProcessId);
        var file = Path.Combine(folder, "ab.jsonl");
        var console = Console.Out;
        var output = new StringWriter();
        try
        {
            Directory.CreateDirectory(folder);
            File.Delete(file);
            Console.SetOut(output);
            BackendAb.WarnIfUnmet("auto", "d3d12");
            BackendAb.WarnIfUnmet("d3d12", "d3d12");
            var quietWhenMet = !output.ToString().Contains("A/B warning", StringComparison.Ordinal);
            BackendAb.WarnIfUnmet("d3d11", "d3d12");
            var warnedAtReady = output.ToString().Contains("A/B warning: d3d11 asked, the worker ran d3d12", StringComparison.Ordinal);
            BackendAb.Write(file, Run("d3d12", 600) with { Requested = "d3d11" });
            var exit = BackendAb.Report(file);
            Console.SetOut(console);
            var text = output.ToString();
            var warnings = text.Split('\n').Count(line => line.StartsWith("A/B warning", StringComparison.Ordinal));
            expect(quietWhenMet, "no warning when --backend is met or not asked");
            expect(warnedAtReady, "an unmet --backend warns at worker Ready, without --ab-out");
            expect(warnings == 1, "the same run's --ab-out sample does not print the warning again");
            expect(exit == 2 && text.Contains(None, StringComparison.Ordinal), "the report of a D3D12-only file exits 2 (inconclusive)");
        }
        finally
        {
            Console.SetOut(console);
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
