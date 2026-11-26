using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HandPegApp.Services;

namespace HandPegApp.Tools.AvSync;

/// <summary>
/// The D3D11-baseline vs D3D12 A/B timing report of Pass 6.0A, shared by AvSync and SeekBench (linked into both):
/// <list type="bullet">
/// <item><c>--backend d3d11|d3d12</c> asks the compositor worker for an API (<see cref="Variable"/>, inherited by the worker the tool
/// starts); the API the worker reports (ControlBlock.RenderBackend) is what the sample is filed under, so a request the worker could not
/// meet is never reported as met.</item>
/// <item><c>--ab-out file.jsonl</c> appends one <see cref="Sample"/> per run: start-up (client made to worker ready), the frame GPU time
/// (ControlBlock.LastFrameGpuMs at each new frame: median, 95th percentile), late frames, the worker's dedicated VRAM (the GPU Process
/// Memory counter), its commit and the D3D12 heaps.</item>
/// <item><c>--ab-report file.jsonl</c> pairs the latest D3D11 and D3D12 samples of each tool and scenario and prints the deltas; exit 3
/// when the D3D12 run has more late frames than the baseline (Law 3) or its frame GPU median is more than <see cref="SlowerBy"/> slower.</item>
/// </list>
/// </summary>
internal static class BackendAb
{
    /// <summary>The worker's API request: d3d11 or d3d12 (anything else: the worker's own choice).</summary>
    public const string Variable = "HANDPEG_RENDER_BACKEND";

    /// <summary>How much slower the D3D12 frame GPU median may be than the baseline's before the report fails (fraction).</summary>
    public const double SlowerBy = 0.10;

    /// <summary>One run of one scenario on one API. Not measured: NaN (times) or -1 (counts, bytes).</summary>
    public sealed record Sample(
        string Tool, string Scenario, string Requested, string Backend, string Adapter, double StartupMs, double GpuMsMedian, double GpuMsP95,
        int GpuFrames, int Frames, int LateFrames, long VramBytes, long WorkerCommitBytes, long GpuHeapBytes, string When);

    private static readonly JsonSerializerOptions Json = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    /// <summary>Applies <c>--backend</c> (before the tool's worker starts); returns the request ("auto" when none).</summary>
    public static string Request(string? backend)
    {
        var wanted = (backend ?? "").Trim().ToLowerInvariant();
        if (wanted is not ("d3d11" or "d3d12"))
            return "auto";
        Environment.SetEnvironmentVariable(Variable, wanted);
        return wanted;
    }

    /// <summary>The API name of a ControlBlock.RenderBackend value (a worker from before Pass 6.0A reports 0 and is D3D11).</summary>
    public static string Name(int backend) => (GpuRenderBackend)backend switch
    {
        GpuRenderBackend.D3D12 => "d3d12",
        GpuRenderBackend.D3D11 or GpuRenderBackend.Unknown => "d3d11",
        _ => "unknown",
    };

    /// <summary>
    /// Samples the worker's frame GPU time on a background thread (every 2 ms: a new FramesRendered takes LastFrameGpuMs) until disposed.
    /// Zero and non-finite times (timing off, or a frame the worker skipped) are left out.
    /// </summary>
    public sealed class GpuClock : IDisposable
    {
        private readonly CompositorClient _client;
        private readonly Thread _thread;
        private readonly List<double> _times = [];
        private volatile bool _stop;

        public GpuClock(CompositorClient client)
        {
            _client = client;
            _thread = new Thread(Run) { IsBackground = true, Name = "A/B GPU clock" };
            _thread.Start();
        }

        private void Run()
        {
            var last = Volatile.Read(ref _client.Memory.Control.FramesRendered);
            while (!_stop)
            {
                var frames = Volatile.Read(ref _client.Memory.Control.FramesRendered);
                if (frames != last)
                {
                    last = frames;
                    var ms = (double)Volatile.Read(ref _client.Memory.Control.LastFrameGpuMs);
                    if (ms > 0 && double.IsFinite(ms))
                    {
                        lock (_times)
                            _times.Add(ms);
                    }
                }

                Thread.Sleep(2);
            }
        }

        /// <summary>The median, the 95th percentile and the count of the times so far.</summary>
        public (double Median, double P95, int Count) Stats()
        {
            double[] times;
            lock (_times)
                times = [.. _times];
            if (times.Length == 0)
                return (double.NaN, double.NaN, 0);
            Array.Sort(times);
            return (Percentile(times, 0.5), Percentile(times, 0.95), times.Length);
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join(1000);
        }
    }

    /// <summary>A sample of a finished run of <paramref name="client"/>'s worker.</summary>
    public static Sample Take(string tool, string scenario, string requested, CompositorClient client, double startupMs, GpuClock? clock, int frames, int late)
    {
        ref var control = ref client.Memory.Control;
        var (median, p95, count) = clock?.Stats() ?? (double.NaN, double.NaN, 0);
        var heaps = Volatile.Read(ref control.TransientHeapBytes) + Volatile.Read(ref control.UploadRingBytes) + Volatile.Read(ref control.CacheBytes);
        return new Sample(tool, scenario, requested, Name(Volatile.Read(ref control.RenderBackend)), client.Message, startupMs, median, p95, count, frames, late,
            DedicatedVram(client.WorkerProcessId), Volatile.Read(ref control.WorkerPrivateBytes), heaps, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
    }

    /// <summary>Appends <paramref name="sample"/> to <paramref name="path"/> (JSON lines) and prints it.</summary>
    public static void Write(string path, Sample sample)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder))
            Directory.CreateDirectory(folder);
        File.AppendAllText(path, JsonSerializer.Serialize(sample, Json) + Environment.NewLine);
        Console.WriteLine(Describe(sample));
        Console.WriteLine($"A/B sample written: {path}");
    }

    public static string Describe(Sample s) => string.Create(CultureInfo.InvariantCulture,
        $"A/B {s.Tool} {s.Scenario} on {s.Backend} (asked {s.Requested}): start-up {s.StartupMs:0.0} ms, frame GPU {s.GpuMsMedian:0.###} ms median / {s.GpuMsP95:0.###} p95 ({s.GpuFrames} frames), {s.LateFrames} of {s.Frames} late, VRAM {Mb(s.VramBytes)}, commit {Mb(s.WorkerCommitBytes)}, GPU heaps {Mb(s.GpuHeapBytes)}");

    /// <summary>Reads the samples of <paramref name="path"/> (lines that do not parse are skipped).</summary>
    public static List<Sample> Read(string path)
    {
        var samples = new List<Sample>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                if (JsonSerializer.Deserialize<Sample>(line, Json) is { } sample)
                    samples.Add(sample);
            }
            catch (JsonException)
            {
            }
        }

        return samples;
    }

    /// <summary>
    /// The comparison table of <paramref name="samples"/>: per tool and scenario, the latest D3D11 sample against the latest D3D12 one.
    /// <paramref name="regressed"/> is set when a pair's D3D12 run has more late frames or a frame GPU median more than
    /// <see cref="SlowerBy"/> slower; a scenario with one side only is listed as unpaired.
    /// </summary>
    public static string Compare(IReadOnlyList<Sample> samples, out bool regressed)
    {
        regressed = false;
        var report = new StringBuilder();
        report.AppendLine("tool        scenario                        metric            d3d11        d3d12        delta");
        foreach (var group in samples.GroupBy(s => (s.Tool, s.Scenario)).OrderBy(g => g.Key.Tool, StringComparer.Ordinal).ThenBy(g => g.Key.Scenario, StringComparer.Ordinal))
        {
            var baseline = group.LastOrDefault(s => s.Backend == "d3d11");
            var candidate = group.LastOrDefault(s => s.Backend == "d3d12");
            if (baseline is null || candidate is null)
            {
                report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{group.Key.Tool,-11} {Clip(group.Key.Scenario),-31} unpaired: only {(baseline ?? candidate)!.Backend} measured"));
                continue;
            }

            void Row(string metric, double a, double b, string format)
            {
                var delta = double.IsFinite(a) && double.IsFinite(b) ? (a != 0 ? string.Create(CultureInfo.InvariantCulture, $"{(b - a) / Math.Abs(a):+0.0%;-0.0%;0.0%}") : (b - a).ToString(format, CultureInfo.InvariantCulture)) : "-";
                report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{group.Key.Tool,-11} {Clip(group.Key.Scenario),-31} {metric,-17} {a.ToString(format, CultureInfo.InvariantCulture),12} {b.ToString(format, CultureInfo.InvariantCulture),12} {delta,12}"));
            }

            Row("start-up ms", baseline.StartupMs, candidate.StartupMs, "0.0");
            Row("frame GPU ms p50", baseline.GpuMsMedian, candidate.GpuMsMedian, "0.###");
            Row("frame GPU ms p95", baseline.GpuMsP95, candidate.GpuMsP95, "0.###");
            Row("late frames", baseline.LateFrames, candidate.LateFrames, "0");
            Row("VRAM MB", baseline.VramBytes < 0 ? double.NaN : baseline.VramBytes / 1048576.0, candidate.VramBytes < 0 ? double.NaN : candidate.VramBytes / 1048576.0, "0.0");
            Row("commit MB", baseline.WorkerCommitBytes / 1048576.0, candidate.WorkerCommitBytes / 1048576.0, "0.0");

            var later = candidate.LateFrames > Math.Max(baseline.LateFrames, 0);
            var slower = double.IsFinite(baseline.GpuMsMedian) && double.IsFinite(candidate.GpuMsMedian) && candidate.GpuMsMedian > baseline.GpuMsMedian * (1 + SlowerBy);
            if (later || slower)
            {
                regressed = true;
                report.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"  REGRESSION {group.Key.Tool} {group.Key.Scenario}:{(later ? $" late frames {baseline.LateFrames} -> {candidate.LateFrames}" : "")}{(slower ? $" frame GPU median +{(candidate.GpuMsMedian / baseline.GpuMsMedian - 1):0.0%}" : "")}"));
            }
        }

        report.AppendLine(regressed ? "A/B: D3D12 regressed against the D3D11 baseline." : "A/B: D3D12 holds the D3D11 baseline.");
        return report.ToString();
    }

    /// <summary>Prints the report of <paramref name="path"/>: exit 0 when D3D12 holds the baseline, 3 when it regressed, 2 for no file.</summary>
    public static int Report(string path)
    {
        if (!File.Exists(path))
        {
            Console.WriteLine($"No A/B samples: {path}");
            return 2;
        }

        Console.Write(Compare(Read(path), out var regressed));
        return regressed ? 3 : 0;
    }

    private static string Clip(string text) => text.Length <= 31 ? text : text[..30] + "~";

    private static string Mb(long bytes) => bytes < 0 ? "n/a" : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576.0:0.0} MB");

    private static double Percentile(double[] sorted, double p)
    {
        var at = p * (sorted.Length - 1);
        var low = (int)Math.Floor(at);
        var high = Math.Min(low + 1, sorted.Length - 1);
        return sorted[low] + (sorted[high] - sorted[low]) * (at - low);
    }

    // ----- The worker's dedicated VRAM: \GPU Process Memory(pid_<id>_*)\Dedicated Usage (PDH), summed over its adapters -----

    /// <summary>The process's dedicated video memory in bytes, -1 when the counter is not there (or the process is gone).</summary>
    public static long DedicatedVram(int processId)
    {
        if (processId <= 0)
            return -1;
        if (PdhOpenQueryW(null, 0, out var query) != 0)
            return -1;
        try
        {
            var path = string.Create(CultureInfo.InvariantCulture, $@"\GPU Process Memory(pid_{processId}_*)\Dedicated Usage");
            if (PdhAddEnglishCounterW(query, path, 0, out var counter) != 0 || PdhCollectQueryData(query) != 0)
                return -1;
            uint size = 0, count;
            var status = PdhGetFormattedCounterArrayW(counter, FormatLarge, ref size, out count, 0);
            if (status != MoreData || size == 0)
                return -1;
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArrayW(counter, FormatLarge, ref size, out count, buffer) != 0)
                    return -1;
                long total = 0;
                var item = Marshal.SizeOf<CounterItem>();
                for (var i = 0; i < count; i++)
                {
                    var entry = Marshal.PtrToStructure<CounterItem>(buffer + i * item);
                    if (entry.Status == 0)
                        total += entry.Value;
                }

                return total;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            _ = PdhCloseQuery(query);
        }
    }

    private const uint FormatLarge = 0x00000400;
    private const uint MoreData = 0x800007D2;

    // PDH_FMT_COUNTERVALUE_ITEM_W with a LONGLONG value: the name, then CStatus (with padding), then the value.
    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public nint Name;
        public uint Status;
        public long Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? source, nint userData, out nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint bufferSize, out uint itemCount, nint items);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint query);
}
