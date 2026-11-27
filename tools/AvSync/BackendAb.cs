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
/// The D3D11-baseline vs D3D12 A/B timing report of Pass 6.0A, shared by AvSync and SeekBench (linked into both). Since the pure-D3D12
/// cutover (Pass 6.0A3) the D3D11 side is the archived baseline: samples a pre-cutover build wrote to the same file.
/// <list type="bullet">
/// <item><c>--backend d3d11|d3d12</c> asks the compositor worker for an API (<see cref="Variable"/>, inherited by the worker the tool
/// starts); the API the worker reports (ControlBlock.RenderBackend) is what the sample is filed under, so a request the worker could not
/// meet is never reported as met (<see cref="Unmet"/> warns), and a worker that reported no API is filed as unknown, never as the
/// baseline.</item>
/// <item><c>--ab-out file.jsonl</c> appends one <see cref="Sample"/> per run: start-up (client made to worker ready), the frame GPU time
/// (ControlBlock.LastFrameGpuMs at each new frame: median, 95th percentile), late frames, the worker's dedicated VRAM (the GPU Process
/// Memory counter), its commit and the D3D12 heaps.</item>
/// <item><c>--ab-report file.jsonl</c> pairs D3D11 and D3D12 samples only within one comparison key (Pass 6.0A2 F31: tool, scenario,
/// project content, the card's stable identity, output size and proxy mode), the latest D3D12 run with the latest D3D11 run of the same
/// measured workload, and prints the deltas; exit 3 when the D3D12 run has more late frames than the baseline (Law 3) or its frame GPU
/// median is more than <see cref="SlowerBy"/> slower, exit 2 when no key had a pair to compare (inconclusive).</item>
/// </list>
/// </summary>
internal static class BackendAb
{
    /// <summary>The worker's API request: d3d11 or d3d12 (anything else: the worker's own choice).</summary>
    public const string Variable = "HANDPEG_RENDER_BACKEND";

    /// <summary>How much slower the D3D12 frame GPU median may be than the baseline's before the report fails (fraction).</summary>
    public const double SlowerBy = 0.10;

    /// <summary>How far apart two runs' measured workloads may be and still pair (fraction of the larger, at least 2 frames).</summary>
    public const double WorkloadTolerance = 0.02;

    /// <summary>
    /// One run of one scenario on one API. Not measured: NaN (times) or -1 (counts, bytes). The comparison key's fields (F31) default for
    /// samples written before them, which then pair only with each other.
    /// </summary>
    public sealed record Sample(
        string Tool, string Scenario, string Requested, string Backend, string Adapter, double StartupMs, double GpuMsMedian, double GpuMsP95,
        int GpuFrames, int Frames, int LateFrames, long VramBytes, long WorkerCommitBytes, long GpuHeapBytes, string When,
        string AdapterId = "", string Project = "", int OutputWidth = 0, int OutputHeight = 0, string Proxies = "", long RenderedFrames = -1)
    {
        /// <summary>The work the run measured: the frames the tool counted, else the frames the worker rendered; -1 when unknown.</summary>
        [JsonIgnore]
        public long Workload => Frames >= 0 ? Frames : RenderedFrames;
    }

    // The comparison key (F31): runs pair only on the same project content, card, output size and proxy mode, as well as tool and scenario.
    private readonly record struct Family(string Tool, string Scenario, string Project, string AdapterId, int OutputWidth, int OutputHeight, string Proxies);

    private static Family FamilyOf(Sample s) => new(s.Tool, s.Scenario, s.Project ?? "", s.AdapterId ?? "", s.OutputWidth, s.OutputHeight, s.Proxies ?? "");

    /// <summary>True when two measured workloads are the same: both unknown, or within <see cref="WorkloadTolerance"/> (at least 2 frames).</summary>
    public static bool SameWorkload(long a, long b) => a < 0 || b < 0 ? a < 0 && b < 0 : Math.Abs(a - b) <= Math.Max(2, WorkloadTolerance * Math.Max(a, b));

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

    // ControlBlock.RenderBackend's D3D11 value (the API's version, as GpuRenderBackend numbers it). A literal, not the enum member, so the
    // archived baseline still reads once the cutover retires D3D11 from the app.
    private const int LegacyD3D11 = 11;

    /// <summary>
    /// The API name of a ControlBlock.RenderBackend value. 0 (not reported) is "unknown": every worker this tool starts is of its own
    /// build, so an unreported API is a worker that never got as far as its device, not a D3D11 one.
    /// </summary>
    public static string Name(int backend) => backend switch
    {
        (int)GpuRenderBackend.D3D12 => "d3d12",
        LegacyD3D11 => "d3d11",
        _ => "unknown",
    };

    /// <summary>The warning for a sample whose worker did not run the API <c>--backend</c> asked for; null when it did (or none was asked).</summary>
    public static string? Unmet(Sample s) => Unmet(s.Requested, s.Backend);

    /// <summary>The warning when the worker ran <paramref name="backend"/> for <paramref name="requested"/>; null when met (or none was asked).</summary>
    public static string? Unmet(string requested, string backend) => requested is "auto" || requested == backend ? null
        : requested == "d3d11"
            ? $"A/B warning: d3d11 asked, the worker ran {backend} (D3D11 is retired; compare against archived d3d11 samples instead)."
            : $"A/B warning: {requested} asked, the worker ran {backend}.";

    // Set once this run printed its unmet-request warning (WarnIfUnmet at worker Ready, or Write), so it is printed once per run.
    private static bool _unmetWarned;

    /// <summary>
    /// Checks <c>--backend</c> against the API the worker reports (ControlBlock.RenderBackend) and warns when it was not met, with or
    /// without <c>--ab-out</c>. Call once the worker is Ready: the field reads 0 (unknown) until the worker has its device.
    /// </summary>
    public static void WarnIfUnmet(string requested, CompositorClient client) =>
        WarnIfUnmet(requested, Name(Volatile.Read(ref client.Memory.Control.RenderBackend)));

    /// <summary>Prints the warning for <paramref name="requested"/> against the worker's <paramref name="backend"/> unless this run already did.</summary>
    internal static void WarnIfUnmet(string requested, string backend)
    {
        if (_unmetWarned || Unmet(requested, backend) is not { } warning)
            return;
        _unmetWarned = true;
        Console.WriteLine(warning);
    }

    /// <summary>
    /// Samples the worker's frame GPU time on a background thread (every 2 ms: a new FramesRendered takes LastFrameGpuMs) until disposed.
    /// Zero and non-finite times (timing off, or a frame the worker skipped) are left out.
    /// </summary>
    public sealed class GpuClock : IDisposable
    {
        private readonly CompositorClient _client;
        private readonly Thread _thread;
        private readonly List<double> _times = [];
        private readonly int _startFrames;
        private volatile bool _stop;

        public GpuClock(CompositorClient client)
        {
            _client = client;
            _startFrames = Volatile.Read(ref client.Memory.Control.FramesRendered);
            _thread = new Thread(Run) { IsBackground = true, Name = "A/B GPU clock" };
            _thread.Start();
        }

        /// <summary>Frames the worker rendered since the clock started (a run's measured workload); -1 when its worker restarted meanwhile.</summary>
        public long Rendered => unchecked(Volatile.Read(ref _client.Memory.Control.FramesRendered) - _startFrames) is var frames and >= 0 ? frames : -1;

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

    /// <summary>
    /// A sample of a finished run of <paramref name="client"/>'s worker, with its comparison key: the card's stable identity, the content
    /// of <paramref name="source"/> (the project or video played; default: the command-line file the scenario names), the output size the
    /// worker presented, <paramref name="proxies"/> (default: the tool's --proxies option, else its default) and the frames rendered.
    /// </summary>
    public static Sample Take(string tool, string scenario, string requested, CompositorClient client, double startupMs, GpuClock? clock, int frames, int late,
        string? source = null, string? proxies = null)
    {
        ref var control = ref client.Memory.Control;
        var (median, p95, count) = clock?.Stats() ?? (double.NaN, double.NaN, 0);
        var heaps = Volatile.Read(ref control.TransientHeapBytes) + Volatile.Read(ref control.UploadRingBytes) + Volatile.Read(ref control.CacheBytes);
        var (width, height) = control.OutputContentSize(Volatile.Read(ref control.PresentedIndex));
        var adapter = AdapterIdentity(Volatile.Read(ref control.AdapterLuid), Volatile.Read(ref control.IsSoftwareDevice) != 0, Volatile.Read(ref control.AdapterIndex));
        return new Sample(tool, scenario, requested, Name(Volatile.Read(ref control.RenderBackend)), client.Message, startupMs, median, p95, count, frames, late,
            DedicatedVram(client.WorkerProcessId), Volatile.Read(ref control.WorkerPrivateBytes), heaps, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            adapter, ProjectIdentity(scenario, source), width, height, ProxyMode(proxies), clock?.Rendered ?? -1);
    }

    /// <summary>
    /// The worker's card as it stays across reboots and DXGI reorderings (its LUID and index do not): PCI vendor and device, name and
    /// driver (a driver update is another baseline). WARP by name; a card DXGI does not list keeps its index, marked unlisted.
    /// </summary>
    public static string AdapterIdentity(long luid, bool software, int index)
    {
        if (software)
            return "WARP (Microsoft Basic Render Driver)";
        var card = luid == 0 ? null : GpuAdapters.All.FirstOrDefault(a => a.Luid == luid);
        return card is null
            ? string.Create(CultureInfo.InvariantCulture, $"unlisted adapter {index}")
            : string.Create(CultureInfo.InvariantCulture, $"{card.VendorId:X4}:{card.DeviceId:X4} {card.Name} driver {card.DriverVersion}");
    }

    /// <summary>
    /// The project (or video) a run played, by content: its file name, size and a SHA-256 over the size and the first and last MiB, so a
    /// re-saved or different file of the same name is another project and a copy elsewhere the same one. "unresolved" when unreadable.
    /// </summary>
    public static string ProjectIdentity(string scenario, string? source)
    {
        var named = scenario[(scenario.IndexOf(' ') + 1)..];
        var path = source ?? SourceOf(named);
        if (path is null)
            return "unresolved " + named;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = file.Length;
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            hash.AppendData(BitConverter.GetBytes(length));
            var buffer = new byte[1 << 20];
            hash.AppendData(buffer, 0, file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
            if (length > buffer.Length)
            {
                file.Seek(length - buffer.Length, SeekOrigin.Begin);
                hash.AppendData(buffer, 0, file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
            }

            var digest = Convert.ToHexString(hash.GetHashAndReset())[..12].ToLowerInvariant();
            return string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(path)} ({length} bytes, sha256 {digest})");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "unresolved " + named;
        }
    }

    // The file a scenario names ("project X.hpb", "seek clip.mp4"): the command-line argument with that file name, as the tools pass it.
    private static string? SourceOf(string named)
    {
        if (named.Length == 0)
            return null;
        foreach (var argument in Environment.GetCommandLineArgs().Skip(1))
        {
            try
            {
                if (string.Equals(Path.GetFileName(argument), named, StringComparison.OrdinalIgnoreCase) && File.Exists(argument))
                    return Path.GetFullPath(argument);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return null;
    }

    // The run's proxy mode: as the tool says, else its --proxies option (AvSync's runs, as a sorted set), else "tool default" (AvSync: off
    // and on; SeekBench: what the app would use). The tool is part of the key, so its default is one mode.
    private static string ProxyMode(string? proxies)
    {
        var asked = proxies;
        if (asked is null)
        {
            var arguments = Environment.GetCommandLineArgs();
            var at = Array.FindIndex(arguments, 1, a => string.Equals(a, "--proxies", StringComparison.OrdinalIgnoreCase));
            asked = at > 0 && at + 1 < arguments.Length && !arguments[at + 1].StartsWith("--", StringComparison.Ordinal) ? arguments[at + 1] : null;
        }

        var modes = (asked ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(m => m.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal).ToList();
        return modes.Count == 0 ? "tool default" : string.Join(",", modes);
    }

    /// <summary>Appends <paramref name="sample"/> to <paramref name="path"/> (JSON lines) and prints it.</summary>
    public static void Write(string path, Sample sample)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder))
            Directory.CreateDirectory(folder);
        File.AppendAllText(path, JsonSerializer.Serialize(sample, Json) + Environment.NewLine);
        Console.WriteLine(Describe(sample));
        WarnIfUnmet(sample.Requested, sample.Backend);
        Console.WriteLine($"A/B sample written: {path}");
    }

    public static string Describe(Sample s) => string.Create(CultureInfo.InvariantCulture,
        $"A/B {s.Tool} {s.Scenario} on {s.Backend} (asked {s.Requested}), {KeyText(FamilyOf(s))}: start-up {s.StartupMs:0.0} ms, frame GPU {s.GpuMsMedian:0.###} ms median / {s.GpuMsP95:0.###} p95 ({s.GpuFrames} frames), workload {s.Workload} frames, {s.LateFrames} of {s.Frames} late, VRAM {Mb(s.VramBytes)}, commit {Mb(s.WorkerCommitBytes)}, GPU heaps {Mb(s.GpuHeapBytes)}");

    // The comparison key as the report prints it; "?" for a field a sample from before F31 does not have.
    private static string KeyText(Family key) => string.Create(CultureInfo.InvariantCulture,
        $"card {Known(key.AdapterId)}, project {Known(key.Project)}, output {key.OutputWidth} x {key.OutputHeight}, proxies {Known(key.Proxies)}");

    private static string Known(string text) => text.Length > 0 ? text : "?";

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
    /// The comparison table of <paramref name="samples"/>: per comparison key (tool, scenario, project content, card, output size, proxy
    /// mode), the latest D3D12 sample against the latest D3D11 one of the same measured workload (<see cref="SameWorkload"/>).
    /// <paramref name="regressed"/> is set when a pair's D3D12 run has more late frames or a frame GPU median more than
    /// <see cref="SlowerBy"/> slower; a key without such a pair is listed as unpaired, with why.
    /// </summary>
    public static string Compare(IReadOnlyList<Sample> samples, out bool regressed) => Compare(samples, out regressed, out _);

    /// <summary>
    /// <see cref="Compare(IReadOnlyList{Sample}, out bool)"/>, also counting the keys whose D3D12 run was compared with a baseline in
    /// <paramref name="pairs"/>: 0 (an empty file, D3D12 runs only, or no D3D11 run of the same workload) is inconclusive.
    /// </summary>
    public static string Compare(IReadOnlyList<Sample> samples, out bool regressed, out int pairs)
    {
        regressed = false;
        pairs = 0;
        var report = new StringBuilder();
        report.AppendLine("tool        scenario                        metric            d3d11        d3d12        delta");
        var families = samples.GroupBy(FamilyOf).OrderBy(g => g.Key.Tool, StringComparer.Ordinal).ThenBy(g => g.Key.Scenario, StringComparer.Ordinal)
            .ThenBy(g => g.Key.AdapterId, StringComparer.Ordinal).ThenBy(g => g.Key.Project, StringComparer.Ordinal).ThenBy(g => g.Key.OutputWidth)
            .ThenBy(g => g.Key.OutputHeight).ThenBy(g => g.Key.Proxies, StringComparer.Ordinal);
        foreach (var group in families)
        {
            report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{group.Key.Tool,-11} {Clip(group.Key.Scenario),-31} {KeyText(group.Key)}"));
            var candidate = group.LastOrDefault(s => s.Backend == "d3d12");
            var baseline = candidate is null
                ? group.LastOrDefault(s => s.Backend == "d3d11")
                : group.LastOrDefault(s => s.Backend == "d3d11" && SameWorkload(s.Workload, candidate.Workload));
            if (baseline is null || candidate is null)
            {
                var why = candidate is not null && group.Any(s => s.Backend == "d3d11")
                    ? string.Create(CultureInfo.InvariantCulture, $"no d3d11 run of the same workload ({candidate.Workload} frames)")
                    : $"only {(baseline ?? candidate ?? group.Last()).Backend} measured";
                report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{group.Key.Tool,-11} {Clip(group.Key.Scenario),-31} unpaired: {why}"));
                continue;
            }

            pairs++;

            void Row(string metric, double a, double b, string format)
            {
                var delta = double.IsFinite(a) && double.IsFinite(b) ? (a != 0 ? string.Create(CultureInfo.InvariantCulture, $"{(b - a) / Math.Abs(a):+0.0%;-0.0%;0.0%}") : (b - a).ToString(format, CultureInfo.InvariantCulture)) : "-";
                report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{group.Key.Tool,-11} {Clip(group.Key.Scenario),-31} {metric,-17} {a.ToString(format, CultureInfo.InvariantCulture),12} {b.ToString(format, CultureInfo.InvariantCulture),12} {delta,12}"));
            }

            Row("workload frames", baseline.Workload < 0 ? double.NaN : baseline.Workload, candidate.Workload < 0 ? double.NaN : candidate.Workload, "0");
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

        report.AppendLine(pairs == 0 ? "A/B: no paired D3D11/D3D12 runs to compare."
            : regressed ? "A/B: D3D12 regressed against the D3D11 baseline." : "A/B: D3D12 holds the D3D11 baseline.");
        return report.ToString();
    }

    /// <summary>
    /// Prints the report of <paramref name="path"/>: exit 0 when D3D12 holds the baseline, 3 when it regressed, 2 for no file or no pair
    /// compared (inconclusive: an empty file, D3D12 runs only, or no D3D11 run of the same workload).
    /// </summary>
    public static int Report(string path)
    {
        if (!File.Exists(path))
        {
            Console.WriteLine($"No A/B samples: {path}");
            return 2;
        }

        Console.Write(Compare(Read(path), out var regressed, out var pairs));
        return ExitCode(regressed, pairs);
    }

    /// <summary>The report's exit code: 2 when no pair was compared (inconclusive), 3 when a pair regressed, else 0.</summary>
    internal static int ExitCode(bool regressed, int pairs) => pairs == 0 ? 2 : regressed ? 3 : 0;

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
