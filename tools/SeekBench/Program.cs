using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using HandPegApp.Services;
using HandPegApp.Tools.AvSync;

namespace HandPegSeekBench;

/// <summary>
/// Instant Seek's bench (written in Pass 5.0-AudioAnd3D, run in Pass 5.0-Verify):
/// <c>HandPeg.SeekBench &lt;video&gt; [--ffprobe path] [--ffmpeg path] [--duration s] [--seeks n] [--cache-mb n] [--threads n] [--software-decode] [--out file.json]</c>.
/// <para>A real compositor worker (this program again, as HandPeg starts HandPeg.exe) draws one media layer of the file;
/// each scenario publishes scenes as HandPeg would and times, from the counters in the control block, how soon a frame
/// is presented (any: the stand-in Instant Seek shows at once) and how soon the exact frame is.</para>
/// <list type="number">
/// <item>Cold seeks: the cache emptied before each, to a random moment (the chase from a key frame).</item>
/// <item>Warm seeks: random moments within the last 10 s seen (the cache and the pre-roll).</item>
/// <item>Frame steps back: 30 steps of one frame back from a random moment (no decode at all expected).</item>
/// <item>Scrub: a drag over 4 s of the file in 1 s at 250 positions a second, then let go.</item>
/// <item>Hover then click: the pointer's hint left 150 ms and 300 ms before the seek.</item>
/// <item>Playback: 10 s at 60 frames a second, playing; frames shown late are counted.</item>
/// </list>
/// Targets (ROADMAP Pass 5.0-Verify): first feedback under 8 ms, exact under 16 ms when cached or predicted, a cold chase
/// no slower than its frames over the decode rate, back steps at 0 decodes.
/// <para>D3D11 vs D3D12 A/B (Pass 6.0A, <see cref="BackendAb"/>): <c>--backend d3d11|d3d12</c> asks the worker for an API,
/// <c>--ab-out file.jsonl</c> appends the run's start-up, frame GPU time, late frames and VRAM, and <c>--ab-report file.jsonl</c> compares
/// the latest run of each API (exit 3 on a D3D12 regression). Every mode takes them. Since Pass 6.0A3 the worker is pure D3D12, so the
/// D3D11 side is the archived baseline of a pre-cutover build (a d3d11 request now runs and is filed as d3d12, with a warning).</para>
/// </summary>
public static class Program
{
    private const int Output = 1280, OutputHeight = 720;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == HandPegApp.Compositor.CompositorWorker.Argument)
            return HandPegApp.Compositor.CompositorWorker.Run(args);

        string? Option(string name) => Array.IndexOf(args, name) is var at && at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        double Number(string name, double fallback) => double.TryParse(Option(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

        // The S-F hardware grade of a HandPeg.exe --hw-benchmark run (its JSON lines saved to a file), by the app's own tier rules: one line,
        // "System <letter> (<score>): <parts>", or "System -" when the run measured nothing.
        if (Option("--tier") is { } benchmark)
            return Tier(benchmark);

        // The A/B report of earlier runs (no worker started), and the API the runs below ask their worker for.
        if (Option("--ab-report") is { } samples)
            return BackendAb.Report(samples);
        var requested = BackendAb.Request(Option("--backend"));

        // A project played across its cuts (Pass 5.0-Release): its own mode, on the user's own data folder (the project's
        // seek indexes and proxies are what the app would use; the settings file is put back as it was).
        if (Option("--project") is { } project && File.Exists(project))
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            return ProjectPlayback.Run(args, Option, Number, requested);
        }

        if (args.Length == 0 || !File.Exists(args[0]))
        {
            Console.WriteLine("HandPeg.SeekBench <video> [--ffprobe path] [--ffmpeg path] [--duration s] [--seeks n] [--cache-mb n] [--threads n] [--software-decode] [--out file.json] [--compare before.json]");
            Console.WriteLine("HandPeg.SeekBench --tier <hw-benchmark output.jsonl>");
            Console.WriteLine("HandPeg.SeekBench --project <file.hproj> [--from s] [--seconds s] [--refresh hz] [--runs n] [--rest ms] [--hints horizon|legacy|none] [--cache-mb n] [--threads n] [--software-decode]");
            Console.WriteLine("  any mode: [--backend d3d12] [--ab-out samples.jsonl];  HandPeg.SeekBench --ab-report samples.jsonl");
            return 2;
        }

        // Nothing of the user's is touched: HandPeg's data folder is one of the bench's own.
        Environment.SetEnvironmentVariable("HANDPEG_DATA_DIR", Path.Combine(Path.GetTempPath(), "HandPeg.SeekBench", Environment.ProcessId.ToString(CultureInfo.InvariantCulture)));

        var video = Path.GetFullPath(args[0]);

        var ffprobe = Option("--ffprobe") ?? FindOnPath("ffprobe.exe");

        // The FFmpeg its worker decodes with where Media Foundation cannot (HEVC on a Windows without the HEVC Video Extensions,
        // 5.2-Release: such a PC's file runs decoded nothing): --ffmpeg, else the one beside ffprobe, else one on the PATH.
        // The bench's own data folder has no settings naming one.
        var beside = ffprobe is not null ? Path.Combine(Path.GetDirectoryName(ffprobe) ?? "", "ffmpeg.exe") : null;
        var ffmpeg = Option("--ffmpeg") ?? (beside is not null && File.Exists(beside) ? beside : FindOnPath("ffmpeg.exe"));
        if (ffmpeg is not null && ffprobe is not null)
            (AppSettings.Current.FfmpegPath, AppSettings.Current.FfprobePath) = (Path.GetFullPath(ffmpeg), Path.GetFullPath(ffprobe));
        var (duration, keys, rate) = ffprobe is not null ? Probe(ffprobe, video) : (0d, Array.Empty<double>(), 30.0);
        duration = Number("--duration", duration);
        if (duration <= 0)
        {
            Console.WriteLine("The file's length is not known: give --ffprobe or --duration.");
            return 2;
        }

        var seeks = (int)Number("--seeks", 40);
        var cacheMb = (long)Number("--cache-mb", 0);
        var threads = (int)Number("--threads", 0);
        Console.WriteLine(FormattableString.Invariant($"{Path.GetFileName(video)}: {duration:0.0} s, {rate:0.##} fps, {keys.Length} key frames (mean GOP {(keys.Length > 1 ? duration / keys.Length : double.NaN):0.00} s)"));

        // --software-decode: on the processor, as with Settings' hardware video decoding off (the card's decoding measured against it).
        using var client = new CompositorClient(-1, keepStandby: false, cacheMb switch { < 0 => -1, 0 => 0, _ => cacheMb << 20 }, threads,
            softwareDecode: Array.IndexOf(args, "--software-decode") >= 0);
        var clock = Stopwatch.StartNew();
        while (client.State == CompositorWorkerState.Starting && clock.ElapsedMilliseconds < 10_000)
            Thread.Sleep(5);
        if (client.State != CompositorWorkerState.Ready)
        {
            Console.WriteLine($"The worker did not start: {client.State} {client.Message}");
            return 1;
        }

        var startupMs = clock.Elapsed.TotalMilliseconds;
        Console.WriteLine($"Worker: {client.Message}");
        BackendAb.WarnIfUnmet(requested, client);
        using var gpuClock = new BackendAb.GpuClock(client);
        client.SetSource(0, video, 0, keys.Length > 0 ? keys : null);
        var bench = new Bench(client, duration, 1 / rate);
        var results = new List<Result>
        {
            bench.ColdSeeks(seeks),
            bench.WarmSeeks(seeks),
            bench.StepsBack(30),
            bench.Scrub(),
            bench.HoverThenClick(seeks / 2, 150),
            bench.HoverThenClick(seeks / 2, 300),
            bench.UrgentSeeks(seeks),
            bench.Playback(10),
        };

        var report = new StringBuilder();
        foreach (var result in results)
            report.AppendLine(result.Describe());
        var stats = client.CacheStats;
        var decoded = Volatile.Read(ref client.Memory.Control.DecodedFrames);
        report.AppendLine(FormattableString.Invariant(
            $"Cache: {stats.Frames} frames, {stats.Bytes >> 20} of {stats.BudgetBytes >> 20} MB, {stats.Hits} hits, {stats.Misses} misses, {stats.PredictedHits} decoded ahead, {stats.Evictions} evicted; worst exact {stats.WorstExactLatencyMs:0.0} ms"));
        report.AppendLine(UrgentSummary(results));
        if (Option("--compare") is { } before && File.Exists(before))
            report.Append(Compare(before, results));
        Console.Write(report.ToString());
        if (Option("--ab-out") is { } abOut)
        {
            var playback = results[^1];
            BackendAb.Write(abOut, BackendAb.Take("SeekBench", "seek " + Path.GetFileName(video), requested, client, startupMs, gpuClock, playback.Total, playback.Approximate));
        }

        if (Option("--out") is { } outPath)
        {
            // A scenario with nothing to time (playback has no exact-frame latency) writes NaN as "NaN".
            var options = new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
            };
            File.WriteAllText(outPath, System.Text.Json.JsonSerializer.Serialize(results.Select(r => r.ToJson()).ToList(), options));
            Console.WriteLine($"Written: {outPath}");
        }

        // Nothing decoded measures nothing (a file no decoder here reads, no FFmpeg for it): said with the worker's reason, and failed.
        if (decoded == 0)
        {
            Console.WriteLine($"The worker decoded no frame of the file: {(client.Message is { Length: > 0 } message ? message : "it gave no reason")}{(ffmpeg is null ? " (no FFmpeg was found: give --ffmpeg)" : "")}");
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// Seek-to-first-frame of a cold playhead click with the decode engine busy (pre-roll, hover play-ahead and a paused cut's first frames
    /// in flight) against one with it idle: what the urgent-seek yield (DecoderPool.Lanes, Pass 5.6.5) is meant to close.
    /// </summary>
    private static string UrgentSummary(List<Result> results)
    {
        var (urgent, cold) = (results.FirstOrDefault(r => r.Name == UrgentName), results.FirstOrDefault(r => r.Name == ColdName));
        if (urgent is null || cold is null)
            return "";
        string Line(string what, List<double> busy, List<double> idle)
        {
            var (b50, b95, i50, i95) = (Result.Percentile(busy, 0.5), Result.Percentile(busy, 0.95), Result.Percentile(idle, 0.5), Result.Percentile(idle, 0.95));
            return FormattableString.Invariant($"{what}: busy engine p50 {b50:0.0} / p95 {b95:0.0} ms vs idle p50 {i50:0.0} / p95 {i95:0.0} ms (contention {Signed(b50 - i50)} / {Signed(b95 - i95)} ms)");
        }

        static string Signed(double ms) => Math.Round(ms, 1) is var r && r >= 0 ? FormattableString.Invariant($"+{r:0.0}") : FormattableString.Invariant($"{r:0.0}");

        // The exact frame is the seek's own decode; first frames compare like for like (no cached frame near either run's target).
        return Line("Urgent seek to the exact frame", urgent.ExactMs, cold.ExactMs) + Environment.NewLine + Line("Urgent seek to any first frame", urgent.FirstMs, cold.FirstMs);
    }

    /// <summary>
    /// Before/after table against an earlier run's --out file (e.g. a build without the urgent-seek yield): first-frame and exact p50/p95
    /// per scenario both runs have.
    /// </summary>
    private static string Compare(string beforePath, List<Result> results)
    {
        var text = new StringBuilder().AppendLine($"Compared with {Path.GetFileName(beforePath)} (before -> after, ms):");
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(beforePath));
            foreach (var old in json.RootElement.EnumerateArray())
            {
                var name = old.GetProperty("Name").GetString();
                if (results.FirstOrDefault(r => r.Name == name) is not { } now)
                    continue;
                static double Read(System.Text.Json.JsonElement e, string p) =>
                    e.TryGetProperty(p, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetDouble() : double.NaN;
                var after = now.Summary();
                text.AppendLine(FormattableString.Invariant(
                    $"  {name,-26} first p50 {Read(old, "FirstP50"),6:0.0} -> {after.FirstP50,6:0.0}  p95 {Read(old, "FirstP95"),6:0.0} -> {after.FirstP95,6:0.0} | exact p50 {Read(old, "ExactP50"),7:0.0} -> {after.ExactP50,7:0.0}  p95 {Read(old, "ExactP95"),7:0.0} -> {after.ExactP95,7:0.0}"));
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException or IOException)
        {
            text.AppendLine("  (the earlier report could not be read: " + ex.Message + ")");
        }

        return text.ToString();
    }

    private static int Tier(string path)
    {
        if (!File.Exists(path))
        {
            Console.WriteLine("System - (no benchmark output)");
            return 1;
        }

        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        HardwareBenchmarkResult? result = null;
        foreach (var line in File.ReadLines(path))
        {
            try
            {
                if (line.TrimStart().StartsWith('{') && System.Text.Json.JsonSerializer.Deserialize<HardwareBenchmarkLine>(line, json) is { Type: "result", Result: { } found })
                    result = found;
            }
            catch (System.Text.Json.JsonException)
            {
                // A line that is not the benchmark's (a log line): skipped.
            }
        }

        if (result is null || PerformanceTiers.System(result) is not { } tier)
        {
            Console.WriteLine("System - (nothing measured)");
            return 1;
        }

        Console.WriteLine(PerformanceTiers.SystemTip(result, tier));
        return 0;
    }

    private const string ColdName = "cold seeks", UrgentName = "urgent seeks (engine busy)";

    private static string? FindOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(d => Path.Combine(d.Trim(), exe)).FirstOrDefault(File.Exists);

    /// <summary>The file's length, its key frames (seconds from its first video frame, as the worker counts) and its rate, by ffprobe.</summary>
    private static (double Duration, double[] Keys, double Rate) Probe(string ffprobe, string video)
    {
        static string Run(string exe, string arguments)
        {
            using var process = Process.Start(new ProcessStartInfo(exe, arguments) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return text;
        }

        var info = Run(ffprobe, $"-v error -select_streams v:0 -show_entries stream=avg_frame_rate:format=duration -of default=nw=1 \"{video}\"");
        double duration = 0, rate = 30;
        foreach (var line in info.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("duration=", StringComparison.Ordinal))
                _ = double.TryParse(line[9..], NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
            else if (line.StartsWith("avg_frame_rate=", StringComparison.Ordinal) && line[15..].Split('/') is [var n, var d]
                && double.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out var den) && den > 0)
                rate = num / den;
        }

        var times = Run(ffprobe, $"-v error -select_streams v:0 -skip_frame nokey -show_entries frame=pts_time -of csv=p=0 \"{video}\"")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => double.TryParse(t.TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
            .Where(double.IsFinite).Order().ToArray();
        if (times.Length > 0)
        {
            var first = times[0];
            for (var i = 0; i < times.Length; i++)
                times[i] -= first;
        }

        return (duration, times, rate);
    }

    private sealed record Result(string Name, List<double> FirstMs, List<double> ExactMs, int Decodes, int Approximate, int Total, string Note = "")
    {
        public static double Percentile(List<double> values, double p)
        {
            if (values.Count == 0)
                return double.NaN;
            var sorted = values.Order().ToList();
            return sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
        }

        public string Describe() => FormattableString.Invariant(
            $"{Name,-26} first p50 {Percentile(FirstMs, 0.5),6:0.0} p95 {Percentile(FirstMs, 0.95),6:0.0} | exact p50 {Percentile(ExactMs, 0.5),7:0.0} p95 {Percentile(ExactMs, 0.95),7:0.0} max {Percentile(ExactMs, 1),7:0.0} ms | {Decodes} decodes, {Approximate}/{Total} stand-ins {Note}");

        public (double FirstP50, double FirstP95, double ExactP50, double ExactP95) Summary() =>
            (Percentile(FirstMs, 0.5), Percentile(FirstMs, 0.95), Percentile(ExactMs, 0.5), Percentile(ExactMs, 0.95));

        public object ToJson() => new
        {
            Name,
            FirstP50 = Percentile(FirstMs, 0.5), FirstP95 = Percentile(FirstMs, 0.95),
            ExactP50 = Percentile(ExactMs, 0.5), ExactP95 = Percentile(ExactMs, 0.95), ExactMax = Percentile(ExactMs, 1),
            Decodes, Approximate, Total, Note,
        };
    }

    private sealed class Bench(CompositorClient client, double duration, double frame)
    {
        private readonly Random _random = new(5005);

        private double RandomMoment() => _random.NextDouble() * Math.Max(duration - 1, 0.1);

        /// <summary>A scene of one media layer at a moment of the file, published; its sequence number.</summary>
        private long Show(double seconds, bool playing = false)
        {
            client.ClearScene();
            ref var scene = ref client.Scene;
            (scene.CanvasWidth, scene.CanvasHeight, scene.OutputWidth, scene.OutputHeight) = (1920, 1080, Output, OutputHeight);
            (scene.PlayheadSeconds, scene.IsPlaying, scene.ActiveLayerCount) = (seconds, playing ? 1 : 0, 1);
            ref var layer = ref client.Layer(0);
            layer.SourceKind = (int)GpuSourceKind.Media;
            layer.SourceId = 0;
            layer.ClipKey = 1;
            layer.MediaSeconds = seconds;
            (layer.X, layer.Y, layer.Width, layer.Height) = (0, 0, 1920, 1080);
            (layer.AnchorX, layer.AnchorY, layer.Opacity) = (0.5f, 0.5f, 1);
            (layer.CropRight, layer.CropBottom) = (1, 1);
            (layer.MaskResourceId, layer.LutResourceId, layer.CurveResourceId, layer.StillResourceId) = (-1, -1, -1, -1);
            layer.Flags = GpuLayerDescriptor.FlagVisible;
            return client.Publish();
        }

        /// <summary>Times one moment: from the publish to the first frame presented for it, and to the exact one (at most 5 s).</summary>
        private (double First, double Exact, bool WasApproximate) Time(double seconds)
        {
            var started = Stopwatch.GetTimestamp();
            var sequence = Show(seconds);
            double first = double.NaN, exact = double.NaN;
            var approximate = false;
            ref var control = ref client.Memory.Control;
            var frames = Volatile.Read(ref control.FramesRendered);
            while (Stopwatch.GetElapsedTime(started).TotalSeconds < 5)
            {
                var now = Volatile.Read(ref control.FramesRendered);
                if (now != frames && Volatile.Read(ref control.PresentedSequence) >= sequence)
                {
                    frames = now;
                    var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (double.IsNaN(first))
                        first = ms;
                    if (Volatile.Read(ref control.PresentedExact) != 0)
                    {
                        exact = ms;
                        break;
                    }

                    approximate = true;
                }

                Thread.SpinWait(200);
            }

            return (first, exact, approximate);
        }

        private int Decoded => Volatile.Read(ref client.Memory.Control.DecodedFrames);

        private Result Seeks(string name, IEnumerable<double> moments, Action? before = null)
        {
            var (firsts, exacts) = (new List<double>(), new List<double>());
            var (approximate, total, decoded) = (0, 0, Decoded);
            foreach (var moment in moments)
            {
                before?.Invoke();
                var (first, exact, wasApproximate) = Time(moment);
                if (double.IsFinite(first))
                    firsts.Add(first);
                if (double.IsFinite(exact))
                    exacts.Add(exact);
                approximate += wasApproximate ? 1 : 0;
                total++;
            }

            return new Result(name, firsts, exacts, Decoded - decoded, approximate, total);
        }

        public Result ColdSeeks(int count) =>
            Seeks(ColdName, Enumerable.Range(0, count).Select(_ => RandomMoment()).ToList(), () =>
            {
                client.ClearFrameCache();
                Thread.Sleep(30);
            });

        public Result WarmSeeks(int count)
        {
            var around = RandomMoment();
            Time(around);
            Thread.Sleep(1500); // the pre-roll round it
            return Seeks("warm seeks (+-1.5 s)", Enumerable.Range(0, count).Select(_ => Math.Max(around + (_random.NextDouble() * 3 - 1.5), 0)).ToList());
        }

        public Result StepsBack(int steps)
        {
            var from = Math.Max(RandomMoment(), steps * frame + 1);
            Time(from);
            Thread.Sleep(800);
            return Seeks("frame steps back", Enumerable.Range(1, steps).Select(i => from - i * frame).ToList());
        }

        public Result Scrub()
        {
            var from = RandomMoment();
            var to = Math.Min(from + 4, duration - 0.1);
            var (firsts, exacts) = (new List<double>(), new List<double>());
            var decoded = Decoded;
            var approximate = 0;
            ref var control = ref client.Memory.Control;
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i <= 250; i++)
            {
                var at = from + (to - from) * i / 250.0;
                var publishedAt = Stopwatch.GetTimestamp();
                var sequence = Show(at);
                var frames = Volatile.Read(ref control.FramesRendered);
                while (Stopwatch.GetElapsedTime(publishedAt).TotalMilliseconds < 4)
                {
                    if (Volatile.Read(ref control.FramesRendered) != frames && Volatile.Read(ref control.PresentedSequence) >= sequence)
                    {
                        firsts.Add(Stopwatch.GetElapsedTime(publishedAt).TotalMilliseconds);
                        approximate += Volatile.Read(ref control.PresentedExact) == 0 ? 1 : 0;
                        break;
                    }

                    Thread.SpinWait(100);
                }
            }

            // Let go: the exact frame where it stopped.
            var (_, exact, _) = Time(to);
            if (double.IsFinite(exact))
                exacts.Add(exact);
            return new Result("scrub 4 s in 1 s", firsts, exacts, Decoded - decoded, approximate, 251,
                FormattableString.Invariant($"({Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms in all)"));
        }

        public Result HoverThenClick(int count, int restMs)
        {
            var (firsts, exacts) = (new List<double>(), new List<double>());
            var (approximate, decoded) = (0, Decoded);
            Span<GpuSeekHint> hint = stackalloc GpuSeekHint[1];
            for (var i = 0; i < count; i++)
            {
                client.ClearFrameCache();
                Thread.Sleep(30);
                var target = RandomMoment();
                hint[0] = new GpuSeekHint { SourceId = 0, Kind = (int)GpuSeekHintKind.Pointer, MediaSeconds = target };
                client.SetHints(hint);
                Thread.Sleep(restMs);
                var (first, exact, wasApproximate) = Time(target);
                if (double.IsFinite(first))
                    firsts.Add(first);
                if (double.IsFinite(exact))
                    exacts.Add(exact);
                approximate += wasApproximate ? 1 : 0;
            }

            client.SetHints([]);
            return new Result(FormattableString.Invariant($"hover {restMs} ms then click"), firsts, exacts, Decoded - decoded, approximate, count);
        }

        /// <summary>
        /// Cold clicks while the decode engine is busy: a click (its pre-roll starts), a resting pointer's play-ahead and a paused cut's first
        /// frames hinted elsewhere, then 40 ms later a click at a third far moment, timed to its first and exact frame.
        /// </summary>
        public Result UrgentSeeks(int count)
        {
            var (firsts, exacts) = (new List<double>(), new List<double>());
            var (approximate, decoded) = (0, Decoded);
            Span<GpuSeekHint> hints = stackalloc GpuSeekHint[2];
            for (var i = 0; i < count; i++)
            {
                client.ClearFrameCache();
                Thread.Sleep(30);
                // The target lies outside the busy, hover and cut reads' GOPs: no shared decode, no cached stand-in near it (as in ColdSeeks).
                var (busy, hover, cut) = (RandomMoment(), RandomMoment(), RandomMoment());
                var target = MomentApartFrom(UrgentApartSeconds, busy, hover, cut);

                // The click's exact frame first (its visible chase over, so nothing yields yet); then its pre-roll and the hover and cut
                // reads are in flight when the urgent click lands.
                Time(busy);
                hints[0] = new GpuSeekHint { SourceId = 0, Kind = (int)GpuSeekHintKind.HoverRoll, MediaSeconds = hover, Span = 2 };
                hints[1] = new GpuSeekHint { SourceId = 0, Kind = (int)GpuSeekHintKind.CutEntry, MediaSeconds = cut, Span = 2, At = 1 };
                client.SetHints(hints);
                Thread.Sleep(40);
                var (first, exact, wasApproximate) = Time(target);
                if (double.IsFinite(first))
                    firsts.Add(first);
                if (double.IsFinite(exact))
                    exacts.Add(exact);
                approximate += wasApproximate ? 1 : 0;
            }

            client.SetHints([]);
            return new Result(UrgentName, firsts, exacts, Decoded - decoded, approximate, count, "(pre-roll, hover and cut reads in flight)");
        }

        // Seconds between an urgent seek's target and every in-flight read's start (beyond a long GOP and the hinted 2 s spans).
        private const double UrgentApartSeconds = 12;

        // A random moment at least `apart` seconds from each taken one; on a short source, the farthest of 32 tries.
        private double MomentApartFrom(double apart, params double[] taken)
        {
            var (best, bestGap) = (0.0, -1.0);
            for (var tries = 0; tries < 32; tries++)
            {
                var moment = RandomMoment();
                var gap = double.MaxValue;
                foreach (var t in taken)
                    gap = Math.Min(gap, Math.Abs(moment - t));
                if (gap >= apart)
                    return moment;
                if (gap > bestGap)
                    (best, bestGap) = (moment, gap);
            }

            return best;
        }

        public Result Playback(double seconds)
        {
            var from = Math.Min(RandomMoment(), Math.Max(duration - seconds - 1, 0));
            var (late, total, decoded) = (0, 0, Decoded);
            var firsts = new List<double>();
            ref var control = ref client.Memory.Control;
            var started = Stopwatch.GetTimestamp();
            for (var n = 0; n < seconds * 60; n++)
            {
                var due = started + (long)(n / 60.0 * Stopwatch.Frequency);
                while (Stopwatch.GetTimestamp() < due)
                    Thread.SpinWait(100);
                var publishedAt = Stopwatch.GetTimestamp();
                var sequence = Show(from + n / 60.0, playing: true);
                var frames = Volatile.Read(ref control.FramesRendered);
                while (Stopwatch.GetElapsedTime(publishedAt).TotalMilliseconds < 16)
                {
                    if (Volatile.Read(ref control.FramesRendered) != frames && Volatile.Read(ref control.PresentedSequence) >= sequence)
                    {
                        firsts.Add(Stopwatch.GetElapsedTime(publishedAt).TotalMilliseconds);
                        late += Volatile.Read(ref control.PresentedExact) == 0 ? 1 : 0;
                        break;
                    }

                    Thread.SpinWait(100);
                }

                total++;
            }

            return new Result(FormattableString.Invariant($"playback {seconds:0} s at 60 fps"), firsts, [], Decoded - decoded, late, total, "(stand-ins = frames shown late)");
        }
    }
}
