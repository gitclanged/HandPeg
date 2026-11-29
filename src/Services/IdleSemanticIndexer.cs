using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HandPegApp.Services;

// ----- Pass 6.0C: Low-priority --idle-indexer background semantic clip indexer -----
//
// Indexes Personal Clip Library items and media folders in the background at idle priority so semantic search stays instant
// without ever competing with Cold Boot (Law 1), Idle Memory (Law 2), or live Viewport Playback / Export (Law 3).
// Pauses cooperatively before each clip when playback is active, an export is running, a background hold (scrub/drag) is active,
// the user paused the Idle lane, the machine is on battery (configurable), or Frame 1 has not yet been drawn.
// Persists the index atomically through AtomicFile.WriteAllText to <Cache>\semantic-index.json.

/// <summary>Reasons why the idle semantic indexer is currently paused.</summary>
[Flags]
public enum IdleIndexerPauseReason
{
    None = 0,
    Playing = 1 << 0,
    Exporting = 1 << 1,
    BackgroundHold = 1 << 2,
    OnBattery = 1 << 3,
    UserPaused = 1 << 4,
    BeforeFrameOne = 1 << 5,
    MemoryPressure = 1 << 6,
}

/// <summary>Lifecycle state of <see cref="IdleSemanticIndexer"/>.</summary>
public enum IdleIndexerState
{
    Stopped = 0,
    Idle = 1,
    Indexing = 2,
    Paused = 3,
}

/// <summary>Command-line options for <c>HandPeg.exe --idle-indexer</c> worker mode.</summary>
public sealed record IdleIndexerArguments(
    string WatchFolder,
    string IndexPath,
    int ParentProcessId = 0,
    int MaxClipsPerBatch = IdleSemanticIndexer.DefaultBatchSize,
    int ThrottleDelayMs = IdleSemanticIndexer.DefaultThrottleMs,
    bool RunOnce = true,
    bool PauseOnBattery = true)
{
    private const string FolderOpt = "--folder";
    private const string IndexOpt = "--index";
    private const string ParentOpt = "--parent";
    private const string BatchOpt = "--batch";
    private const string ThrottleOpt = "--throttle-ms";
    private const string ContinuousOpt = "--continuous";
    private const string AllowBatteryOpt = "--allow-battery";

    /// <summary>Formats arguments for launching the low-priority idle indexer mode.</summary>
    public string Format()
    {
        if (string.IsNullOrWhiteSpace(WatchFolder) || string.IsNullOrWhiteSpace(IndexPath))
            throw new ArgumentException("WatchFolder and IndexPath are required.");
        if (MaxClipsPerBatch <= 0 || ThrottleDelayMs < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxClipsPerBatch), "Batch size must be positive and throttle non-negative.");

        var parts = new List<string>
        {
            IdleSemanticIndexer.Argument,
            FolderOpt, Quote(WatchFolder),
            IndexOpt, Quote(IndexPath),
            ParentOpt, ParentProcessId.ToString(CultureInfo.InvariantCulture),
            BatchOpt, MaxClipsPerBatch.ToString(CultureInfo.InvariantCulture),
            ThrottleOpt, ThrottleDelayMs.ToString(CultureInfo.InvariantCulture),
        };
        if (!RunOnce)
            parts.Add(ContinuousOpt);
        if (!PauseOnBattery)
            parts.Add(AllowBatteryOpt);
        return string.Join(' ', parts);
    }

    /// <summary>Parses <c>--idle-indexer</c> CLI arguments; returns null when missing or malformed.</summary>
    public static IdleIndexerArguments? Parse(IReadOnlyList<string> args)
    {
        var at = -1;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == IdleSemanticIndexer.Argument)
            {
                at = i;
                break;
            }
        }

        if (at < 0)
            return null;

        string? folder = null, index = null;
        var parentPid = 0;
        var batch = IdleSemanticIndexer.DefaultBatchSize;
        var throttle = IdleSemanticIndexer.DefaultThrottleMs;
        var runOnce = true;
        var pauseOnBattery = true;

        for (var i = at + 1; i < args.Count; i++)
        {
            var token = args[i];
            switch (token)
            {
                case FolderOpt when i + 1 < args.Count:
                    folder = Unquote(args[++i]);
                    break;
                case IndexOpt when i + 1 < args.Count:
                    index = Unquote(args[++i]);
                    break;
                case ParentOpt when i + 1 < args.Count:
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out parentPid) || parentPid < 0)
                        return null;
                    break;
                case BatchOpt when i + 1 < args.Count:
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out batch) || batch <= 0 || batch > 10_000)
                        return null;
                    break;
                case ThrottleOpt when i + 1 < args.Count:
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out throttle) || throttle < 0 || throttle > 60_000)
                        return null;
                    break;
                case ContinuousOpt:
                    runOnce = false;
                    break;
                case AllowBatteryOpt:
                    pauseOnBattery = false;
                    break;
                default:
                    return null;
            }
        }

        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(index))
            return null;

        return new IdleIndexerArguments(folder, index, parentPid, batch, throttle, runOnce, pauseOnBattery);
    }

    private static string Quote(string value) => "\"" + value.Trim().Trim('"') + "\"";
    private static string Unquote(string value) => value.Trim().Trim('"');
}

/// <summary>Input metadata describing a clip to be semantically indexed.</summary>
public sealed record SemanticClipInput(
    string ClipId,
    string Path,
    string Title,
    IReadOnlyList<string> Tags,
    double DurationSeconds = 0,
    string? TranscriptSummary = null,
    long FileLength = 0,
    long LastWriteUtcTicks = 0);

/// <summary>One persisted semantic index record for a media clip.</summary>
public sealed class SemanticClipRecord
{
    public string ClipId { get; set; } = "";
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public double DurationSeconds { get; set; }
    public long FileLength { get; set; }
    public long LastWriteUtcTicks { get; set; }
    public float[] Embedding { get; set; } = [];
    public List<string> Terms { get; set; } = [];
    public DateTime IndexedUtc { get; set; }
}

/// <summary>One ranked semantic search match.</summary>
public sealed record SemanticSearchHit(
    string ClipId,
    string Path,
    string Title,
    double Score,
    IReadOnlyList<string> MatchedTerms);

/// <summary>Point-in-time operational snapshot of <see cref="IdleSemanticIndexer"/>.</summary>
public sealed record IdleIndexerTelemetry(
    IdleIndexerState State,
    IdleIndexerPauseReason PauseReason,
    int IndexedCount,
    int PendingCount,
    int SkippedUnchangedCount,
    int CompletedCycles,
    int PausedCycles,
    string LastIndexedPath);

/// <summary>Environment probes consulted by the idle indexer's pause/throttling guards (injectable for deterministic tests).</summary>
public sealed record IdleIndexerEnvironment
{
    public Func<bool> IsPlaying { get; init; } = static () => WorkScheduler.IsPlaying;
    public Func<bool> IsExporting { get; init; } = static () => WorkScheduler.LaneForTests(WorkLane.Foreground).Running > 0;
    public Func<bool> IsBackgroundHeld { get; init; } = static () => WorkScheduler.IsHeld;
    public Func<bool> IsUserPaused { get; init; } = static () => WorkScheduler.IsPausedByUser(WorkLane.Idle);
    public Func<bool> IsOnBattery { get; init; } = static () => PowerStatus.OnBattery;
    public Func<bool> IsFrameOneDrawn { get; init; } = static () => StartupTrace.FirstFrameDrawn;
    public Func<bool> IsUnderMemoryPressure { get; init; } = static () => false;
}

/// <summary>
/// Low-priority background semantic clip indexer (<c>--idle-indexer</c>) with strict pause-on-playback, pause-on-export,
/// batch throttling, incremental change detection, and atomic index persistence.
/// </summary>
public sealed class IdleSemanticIndexer : IDisposable
{
    public const string Argument = "--idle-indexer";
    public const string DefaultIndexFileName = "semantic-index.json";
    public const string FormatName = "handpeg-semantic-index";
    public const int CurrentVersion = 1;
    public const int EmbeddingDim = 64;
    public const int DefaultBatchSize = 8;
    public const int DefaultThrottleMs = 150;
    public const int ExitOk = 0, ExitParentGone = 2, ExitBadArguments = 6;

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".ts", ".m2ts", ".flv", ".wav", ".flac", ".mp3", ".ogg", ".m4a",
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly Queue<SemanticClipInput> _pending = new();
    private readonly HashSet<string> _pendingKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SemanticClipRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly IdleIndexerEnvironment _env;
    private readonly Func<SemanticClipInput, CancellationToken, Task<float[]?>>? _embeddingProvider;

    private int _explicitExportGuards;
    private int _explicitPlaybackGuards;
    private int _skippedUnchanged;
    private int _completedCycles;
    private int _pausedCycles;
    private string _lastIndexedPath = "";
    private IdleIndexerState _state = IdleIndexerState.Stopped;
    private bool _disposed;

    /// <summary>Raised when an explicit playback or export guard changes state.</summary>
    public event Action? GuardChanged;

    public IdleSemanticIndexer(
        string? indexPath = null,
        IdleIndexerEnvironment? environment = null,
        Func<SemanticClipInput, CancellationToken, Task<float[]?>>? embeddingProvider = null)
    {
        IndexPath = string.IsNullOrWhiteSpace(indexPath) ? Path.Combine(AppPaths.Cache, DefaultIndexFileName) : indexPath;
        _env = environment ?? new IdleIndexerEnvironment();
        _embeddingProvider = embeddingProvider;
    }

    public string IndexPath { get; }
    public int MaxClipsPerBatch { get; set; } = DefaultBatchSize;
    public int ThrottleDelayMs { get; set; } = DefaultThrottleMs;
    public bool PauseOnBattery { get; set; } = true;
    public bool RequireFrameOne { get; set; } = true;

    /// <summary>Returns the exact set of active pause guards; <see cref="IdleIndexerPauseReason.None"/> when indexing may proceed.</summary>
    public IdleIndexerPauseReason CurrentPauseReason()
    {
        var reason = IdleIndexerPauseReason.None;
        if (Volatile.Read(ref _explicitPlaybackGuards) > 0 || _env.IsPlaying())
            reason |= IdleIndexerPauseReason.Playing;
        if (Volatile.Read(ref _explicitExportGuards) > 0 || _env.IsExporting())
            reason |= IdleIndexerPauseReason.Exporting;
        if (_env.IsBackgroundHeld())
            reason |= IdleIndexerPauseReason.BackgroundHold;
        if (PauseOnBattery && _env.IsOnBattery())
            reason |= IdleIndexerPauseReason.OnBattery;
        if (_env.IsUserPaused())
            reason |= IdleIndexerPauseReason.UserPaused;
        if (RequireFrameOne && !_env.IsFrameOneDrawn())
            reason |= IdleIndexerPauseReason.BeforeFrameOne;
        if (_env.IsUnderMemoryPressure())
            reason |= IdleIndexerPauseReason.MemoryPressure;
        return reason;
    }

    /// <summary>True when no pause guard is active.</summary>
    public bool CanRunNow => CurrentPauseReason() == IdleIndexerPauseReason.None;

    /// <summary>Engages a ref-counted export guard until disposed: indexing pauses immediately while any export runs.</summary>
    public IDisposable BeginExportGuard()
    {
        Interlocked.Increment(ref _explicitExportGuards);
        RaiseGuardChanged();
        return new GuardScope(() =>
        {
            Interlocked.Decrement(ref _explicitExportGuards);
            RaiseGuardChanged();
        });
    }

    /// <summary>Engages a ref-counted playback guard until disposed: indexing pauses immediately during live playback.</summary>
    public IDisposable BeginPlaybackGuard()
    {
        Interlocked.Increment(ref _explicitPlaybackGuards);
        RaiseGuardChanged();
        return new GuardScope(() =>
        {
            Interlocked.Decrement(ref _explicitPlaybackGuards);
            RaiseGuardChanged();
        });
    }

    /// <summary>Enqueues one clip for lazy semantic indexing (deduplicated by canonical path).</summary>
    public bool EnqueueClip(SemanticClipInput clip)
    {
        if (string.IsNullOrWhiteSpace(clip.Path))
            return false;

        var key = CanonicalPath(clip.Path);
        lock (_gate)
        {
            if (!_pendingKeys.Add(key))
                return false;
            _pending.Enqueue(clip);
            return true;
        }
    }

    /// <summary>Scans a folder for supported media files and enqueues them for incremental indexing.</summary>
    public int EnqueueFolder(string folder, bool recursive = false)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return 0;

        var added = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var path in Directory.EnumerateFiles(folder, "*", options).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (!MediaExtensions.Contains(Path.GetExtension(path)))
                continue;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length == 0)
                    continue;
                var input = new SemanticClipInput(
                    ClipId: CanonicalPath(path),
                    Path: path,
                    Title: Path.GetFileNameWithoutExtension(path),
                    Tags: InferFolderTags(path, folder),
                    FileLength: info.Length,
                    LastWriteUtcTicks: info.LastWriteTimeUtc.Ticks);
                if (EnqueueClip(input))
                    added++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Skip unreadable files without failing the batch.
            }
        }

        return added;
    }

    /// <summary>
    /// Runs at most one throttled batch of up to <see cref="MaxClipsPerBatch"/> pending clips.
    /// Checks pause guards before starting and before every single clip so playback or export pauses indexing immediately.
    /// Returns the number of newly indexed or updated clips in this cycle.
    /// </summary>
    public async Task<int> RunCycleAsync(CancellationToken cancel = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var pause = CurrentPauseReason();
        if (pause != IdleIndexerPauseReason.None)
        {
            lock (_gate)
            {
                _state = IdleIndexerState.Paused;
                _pausedCycles++;
            }

            return 0;
        }

        var budget = Math.Max(MaxClipsPerBatch, 1);
        var indexed = 0;
        var dirty = false;

        lock (_gate)
            _state = IdleIndexerState.Indexing;

        try
        {
            for (var processed = 0; processed < budget; processed++)
            {
                cancel.ThrowIfCancellationRequested();
                if (CurrentPauseReason() != IdleIndexerPauseReason.None)
                {
                    lock (_gate)
                    {
                        _state = IdleIndexerState.Paused;
                        _pausedCycles++;
                    }

                    break;
                }

                SemanticClipInput? next;
                lock (_gate)
                {
                    if (!_pending.TryDequeue(out next))
                        break;
                    _pendingKeys.Remove(CanonicalPath(next.Path));
                }

                var key = CanonicalPath(next.Path);
                if (IsUnchanged(key, next))
                {
                    Interlocked.Increment(ref _skippedUnchanged);
                    continue;
                }

                float[]? embedding = null;
                if (_embeddingProvider is not null)
                    embedding = await _embeddingProvider(next, cancel).ConfigureAwait(false);
                var terms = ExtractTerms(next);
                embedding ??= ComputeDeterministicEmbedding(terms, next.DurationSeconds);
                NormalizeInPlace(embedding);

                var record = new SemanticClipRecord
                {
                    ClipId = string.IsNullOrWhiteSpace(next.ClipId) ? key : next.ClipId,
                    Path = next.Path,
                    Title = next.Title,
                    Tags = [.. next.Tags],
                    DurationSeconds = next.DurationSeconds,
                    FileLength = next.FileLength,
                    LastWriteUtcTicks = next.LastWriteUtcTicks,
                    Embedding = embedding,
                    Terms = terms,
                    IndexedUtc = DateTime.UtcNow,
                };

                lock (_gate)
                {
                    _records[key] = record;
                    _lastIndexedPath = next.Path;
                }

                indexed++;
                dirty = true;

                if (ThrottleDelayMs > 0 && processed + 1 < budget)
                {
                    await Task.Delay(ThrottleDelayMs, cancel).ConfigureAwait(false);
                    if (CurrentPauseReason() != IdleIndexerPauseReason.None)
                    {
                        lock (_gate)
                        {
                            _state = IdleIndexerState.Paused;
                            _pausedCycles++;
                        }

                        break;
                    }
                }
            }

            if (dirty)
                SaveIndex();

            lock (_gate)
            {
                _completedCycles++;
                if (_state == IdleIndexerState.Indexing)
                    _state = IdleIndexerState.Idle;
            }

            return indexed;
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
                _state = IdleIndexerState.Stopped;
            throw;
        }
    }

    /// <summary>Waits cooperatively until all pause guards clear (or <paramref name="cancel"/> is signaled).</summary>
    public async Task WaitUntilAllowedAsync(CancellationToken cancel = default)
    {
        if (CanRunNow)
            return;

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (CanRunNow)
                ready.TrySetResult();
        }

        GuardChanged += Check;
        WorkScheduler.PauseChanged += Check;
        try
        {
            using (cancel.Register(() => ready.TrySetCanceled(cancel)))
            {
                Check();
                while (!ready.Task.IsCompleted)
                {
                    var poll = Task.Delay(50, cancel);
                    await Task.WhenAny(ready.Task, poll).ConfigureAwait(false);
                    cancel.ThrowIfCancellationRequested();
                    Check();
                }

                await ready.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            GuardChanged -= Check;
            WorkScheduler.PauseChanged -= Check;
        }
    }

    /// <summary>Searches indexed clips using hybrid semantic cosine similarity and lexical token overlap.</summary>
    public List<SemanticSearchHit> Search(string query, int maxResults = 20, double minScore = 0.05)
    {
        if (string.IsNullOrWhiteSpace(query) || maxResults <= 0)
            return [];

        var queryTerms = Tokenize(query);
        if (queryTerms.Count == 0)
            return [];

        var queryVec = ComputeDeterministicEmbedding(queryTerms, durationSeconds: 0);
        NormalizeInPlace(queryVec);
        var querySet = new HashSet<string>(queryTerms, StringComparer.OrdinalIgnoreCase);

        List<SemanticClipRecord> snapshot;
        lock (_gate)
            snapshot = [.. _records.Values];

        var hits = new List<SemanticSearchHit>(snapshot.Count);
        foreach (var rec in snapshot)
        {
            var cosine = Cosine(queryVec, rec.Embedding);
            var matched = new List<string>();
            foreach (var term in rec.Terms)
            {
                if (querySet.Contains(term) && !matched.Contains(term, StringComparer.OrdinalIgnoreCase))
                    matched.Add(term);
            }

            var lexicalBoost = querySet.Count > 0 ? matched.Count / (double)querySet.Count : 0.0;
            var score = 0.65 * Math.Max(0.0, cosine) + 0.35 * lexicalBoost;
            if (score >= minScore)
            {
                matched.Sort(StringComparer.OrdinalIgnoreCase);
                hits.Add(new SemanticSearchHit(rec.ClipId, rec.Path, rec.Title, Math.Round(score, 6), matched));
            }
        }

        return [.. hits
            .OrderByDescending(static h => h.Score)
            .ThenBy(static h => h.Path, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)];
    }

    /// <summary>Loads an existing persisted semantic index from <see cref="IndexPath"/>; returns records loaded.</summary>
    public int LoadIndex()
    {
        if (!File.Exists(IndexPath))
            return 0;

        try
        {
            var payload = JsonSerializer.Deserialize<IndexDocument>(File.ReadAllText(IndexPath), JsonOptions);
            if (payload is not { Format: FormatName, Version: <= CurrentVersion, Clips: not null })
                return 0;

            lock (_gate)
            {
                _records.Clear();
                foreach (var rec in payload.Clips)
                {
                    if (rec is not null && !string.IsNullOrWhiteSpace(rec.Path))
                        _records[CanonicalPath(rec.Path)] = rec;
                }

                return _records.Count;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Write("Idle semantic indexer: index file could not be read", ex);
            return 0;
        }
    }

    /// <summary>Writes the semantic index atomically via <see cref="AtomicFile.WriteAllText"/>.</summary>
    public void SaveIndex()
    {
        List<SemanticClipRecord> clips;
        lock (_gate)
            clips = [.. _records.Values.OrderBy(static c => c.Path, StringComparer.OrdinalIgnoreCase)];

        var doc = new IndexDocument
        {
            Format = FormatName,
            Version = CurrentVersion,
            UpdatedUtc = DateTime.UtcNow,
            Clips = clips,
        };
        AtomicFile.WriteAllText(IndexPath, JsonSerializer.Serialize(doc, JsonOptions), durable: false);
    }

    /// <summary>Returns a thread-safe operational telemetry snapshot.</summary>
    public IdleIndexerTelemetry GetTelemetry()
    {
        var pause = CurrentPauseReason();
        lock (_gate)
        {
            return new IdleIndexerTelemetry(
                _state,
                pause,
                _records.Count,
                _pending.Count,
                Volatile.Read(ref _skippedUnchanged),
                _completedCycles,
                _pausedCycles,
                _lastIndexedPath);
        }
    }

    // ----- Pass 6.0C: the editor's side (Media Browser Clip Library search) -----

    private static readonly Lock LaunchGate = new();
    private static WorkerProcess? _launched;

    /// <summary>The index <c>--idle-indexer</c> writes and the editor's clip search reads (the cache folder's semantic-index.json).</summary>
    public static string DefaultIndexPath => Path.Combine(AppPaths.Cache, DefaultIndexFileName);

    /// <summary>
    /// Starts <c>HandPeg.exe --idle-indexer</c> over <paramref name="folder"/> (its background job: lowest priority, dies with HandPeg; it
    /// indexes what changed, then exits) unless one is still running. Called after Frame 1 only (a Clip Library listing). False when the
    /// folder is missing or the process cannot start.
    /// </summary>
    public static bool StartFor(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return false;

        lock (LaunchGate)
        {
            if (_launched is { HasExited: false })
                return true;

            _launched?.Dispose();
            _launched = null;
            try
            {
                var arguments = new IdleIndexerArguments(folder, DefaultIndexPath, Environment.ProcessId).Format();
                _launched = WorkerProcess.Start(arguments, readOutput: false, ProcessClass.Background);
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                AppLog.WriteOnce("idle-indexer-start", "The idle clip indexer could not start", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// Ranks the clips the idle indexer has indexed (<see cref="DefaultIndexPath"/> unless <paramref name="indexPath"/>) for
    /// <paramref name="query"/>: fuzzy title, tag and file-name terms. Empty when nothing is indexed yet or the index is unreadable.
    /// </summary>
    public static List<SemanticSearchHit> SearchIndex(string query, string? indexPath = null, int maxResults = 20)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        using var indexer = new IdleSemanticIndexer(indexPath ?? DefaultIndexPath);
        return indexer.LoadIndex() > 0 ? indexer.Search(query, maxResults) : [];
    }

    /// <summary>
    /// Standalone worker entry point for <c>HandPeg.exe --idle-indexer</c>.
    /// Lowers process and thread priority to idle/lowest and runs incremental indexing while respecting parent lifetime.
    /// </summary>
    public static int RunCli(string[] args)
    {
        if (IdleIndexerArguments.Parse(args) is not { } parsed)
            return ExitBadArguments;

        LowerCurrentProcessPriority();

        using var indexer = new IdleSemanticIndexer(parsed.IndexPath)
        {
            MaxClipsPerBatch = parsed.MaxClipsPerBatch,
            ThrottleDelayMs = parsed.ThrottleDelayMs,
            PauseOnBattery = parsed.PauseOnBattery,
            RequireFrameOne = false, // Standalone worker mode has no editor UI frame.
        };
        indexer.LoadIndex();
        indexer.EnqueueFolder(parsed.WatchFolder, recursive: true);

        while (true)
        {
            if (parsed.ParentProcessId > 0 && !IsProcessAlive(parsed.ParentProcessId))
                return ExitParentGone;

            indexer.RunCycleAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (parsed.RunOnce && indexer.GetTelemetry().PendingCount == 0)
                return ExitOk;

            if (parsed.RunOnce && !indexer.CanRunNow)
                return ExitOk;

            Thread.Sleep(Math.Max(parsed.ThrottleDelayMs, 50));
        }
    }

    /// <summary>Computes a deterministic 64-dim L2-normalized semantic vector from tokens and duration cues.</summary>
    internal static float[] ComputeDeterministicEmbedding(IReadOnlyList<string> terms, double durationSeconds)
    {
        var vec = new float[EmbeddingDim];
        foreach (var term in terms)
        {
            AccumulateHashedFeature(vec, term, 1.0f);
            // Character trigram hashing gives partial-word / morphological similarity ("explosions" ~ "explosion").
            if (term.Length >= 4)
            {
                for (var i = 0; i <= term.Length - 3; i++)
                    AccumulateHashedFeature(vec, term.Substring(i, 3), 0.35f);
            }
        }

        for (var i = 0; i + 1 < terms.Count; i++)
            AccumulateHashedFeature(vec, terms[i] + "_" + terms[i + 1], 0.6f);

        if (durationSeconds > 0)
        {
            var bucket = durationSeconds < 5 ? "dur_short" : durationSeconds < 30 ? "dur_medium" : "dur_long";
            AccumulateHashedFeature(vec, bucket, 0.25f);
        }

        NormalizeInPlace(vec);
        return vec;
    }

    private static void AccumulateHashedFeature(float[] vec, string feature, float weight)
    {
        // Deterministic FNV-1a 64-bit signed feature hashing (independent of process hash seed).
        var hash = 14695981039346656037UL;
        foreach (var ch in feature)
        {
            hash ^= char.ToLowerInvariant(ch);
            hash *= 1099511628211UL;
        }

        var idx = (int)(hash % (ulong)vec.Length);
        var sign = ((hash >> 63) & 1UL) == 0 ? 1.0f : -1.0f;
        vec[idx] += sign * weight;
    }

    private static List<string> ExtractTerms(SemanticClipInput input)
    {
        var terms = new List<string>();
        terms.AddRange(Tokenize(input.Title));
        foreach (var tag in input.Tags)
            terms.AddRange(Tokenize(tag));
        if (!string.IsNullOrWhiteSpace(input.TranscriptSummary))
            terms.AddRange(Tokenize(input.TranscriptSummary));
        return terms;
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isWord = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (isWord && start < 0)
            {
                start = i;
            }
            else if (!isWord && start >= 0)
            {
                var token = text[start..i].ToLowerInvariant();
                if (token.Length >= 2)
                    tokens.Add(token);
                start = -1;
            }
        }

        return tokens;
    }

    private static List<string> InferFolderTags(string filePath, string rootFolder)
    {
        var tags = new List<string>();
        try
        {
            var relative = Path.GetRelativePath(rootFolder, Path.GetDirectoryName(filePath) ?? rootFolder);
            if (!string.IsNullOrWhiteSpace(relative) && relative != ".")
            {
                foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
                    tags.Add(segment);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
        }

        return tags;
    }

    private bool IsUnchanged(string key, SemanticClipInput clip)
    {
        lock (_gate)
        {
            return _records.TryGetValue(key, out var existing)
                && existing.FileLength == clip.FileLength
                && existing.LastWriteUtcTicks == clip.LastWriteUtcTicks
                && existing.Title == clip.Title
                && existing.Embedding.Length > 0;
        }
    }

    private static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length == 0 || a.Length != b.Length)
            return 0;
        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * (double)b[i];
            normA += a[i] * (double)a[i];
            normB += b[i] * (double)b[i];
        }

        var denom = Math.Sqrt(normA * normB);
        return denom > 1e-12 ? Math.Clamp(dot / denom, -1.0, 1.0) : 0;
    }

    private static void NormalizeInPlace(float[] vec)
    {
        double sumSq = 0;
        for (var i = 0; i < vec.Length; i++)
            sumSq += vec[i] * (double)vec[i];
        var norm = Math.Sqrt(sumSq);
        if (norm <= 1e-12)
            return;
        var inv = (float)(1.0 / norm);
        for (var i = 0; i < vec.Length; i++)
            vec[i] *= inv;
    }

    private static string CanonicalPath(string path) => WorkScheduler.PathKey(path);

    private static void LowerCurrentProcessPriority()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            current.PriorityClass = ProcessPriorityClass.Idle;
            Thread.CurrentThread.Priority = ThreadPriority.Lowest;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private void RaiseGuardChanged()
    {
        try
        {
            GuardChanged?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write("Idle semantic indexer guard callback", ex);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_gate)
            _state = IdleIndexerState.Stopped;
    }

    private sealed class GuardScope(Action onDispose) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                onDispose();
        }
    }

    private sealed class IndexDocument
    {
        public string Format { get; set; } = FormatName;
        public int Version { get; set; } = CurrentVersion;
        public DateTime UpdatedUtc { get; set; }
        public List<SemanticClipRecord> Clips { get; set; } = [];
    }
}
