using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;

namespace HandPegApp.Models;

// ----- Pass 6.0C: Demucs v4 4-stem audio separation models & project serialization contract -----
//
// Each separated clip owns an AudioStemGroup with four sample-aligned AudioStemSubLane children:
// Voice/Comms, Game SFX, Music, and Drums/Bass. Stems project onto child TimelineTrackModel rows
// (Kind = Audio, ParentTrackId = parent track) and serialize cleanly via AudioStemProjectContract
// using ProjectStore.JsonOptions (camelCase, string enums, default omission, JsonExtensionData).

/// <summary>The four canonical HandPeg stem sub-lanes produced by HTDemucs v4 separation.</summary>
public enum AudioStemKind
{
    /// <summary>Spoken dialogue, commentary, and comms (HTDemucs channel 3: vocals).</summary>
    VoiceComms = 0,

    /// <summary>Game sound effects, footsteps, impacts, and world ambience (HTDemucs channel 2: other).</summary>
    GameSfx = 1,

    /// <summary>Harmonic soundtrack, score, and melodic accompaniment (HTDemucs channel 1: bass/music).</summary>
    Music = 2,

    /// <summary>Percussion, drums, and low-end rhythm transients (HTDemucs channel 0: drums).</summary>
    DrumsBass = 3,
}

/// <summary>Metadata and HTDemucs v4 tensor channel bijection for the four canonical stems.</summary>
public static class AudioStemCatalog
{
    /// <summary>Exact number of separated stems.</summary>
    public const int StemCount = 4;

    /// <summary>All four stems in canonical timeline display order (top to bottom).</summary>
    public static IReadOnlyList<AudioStemKind> All { get; } =
    [
        AudioStemKind.VoiceComms,
        AudioStemKind.GameSfx,
        AudioStemKind.Music,
        AudioStemKind.DrumsBass,
    ];

    /// <summary>Concise UI label (&lt;= 4 words) for a stem sub-lane header.</summary>
    public static string LabelOf(AudioStemKind stem) => stem switch
    {
        AudioStemKind.VoiceComms => "Voice / Comms",
        AudioStemKind.GameSfx => "Game SFX",
        AudioStemKind.Music => "Music",
        AudioStemKind.DrumsBass => "Drums / Bass",
        _ => throw new ArgumentOutOfRangeException(nameof(stem), stem, "Unknown audio stem kind."),
    };

    /// <summary>Deterministic ASCII file suffix used for cached stem WAV files.</summary>
    public static string SlugOf(AudioStemKind stem) => stem switch
    {
        AudioStemKind.VoiceComms => "voice",
        AudioStemKind.GameSfx => "sfx",
        AudioStemKind.Music => "music",
        AudioStemKind.DrumsBass => "drums_bass",
        _ => throw new ArgumentOutOfRangeException(nameof(stem), stem, "Unknown audio stem kind."),
    };

    /// <summary>Default waveform tint hex color for the stem sub-lane.</summary>
    public static string AccentHexOf(AudioStemKind stem) => stem switch
    {
        AudioStemKind.VoiceComms => "#38BDF8",
        AudioStemKind.GameSfx => "#F59E0B",
        AudioStemKind.Music => "#A855F7",
        AudioStemKind.DrumsBass => "#10B981",
        _ => "#94A3B8",
    };

    /// <summary>
    /// Maps a HandPeg stem to its 0-based index in HTDemucs v4's standard 4-stem output tensor
    /// ([0: drums, 1: bass, 2: other, 3: vocals]). Exact 1-to-1 bijection so linear sums conserve energy.
    /// </summary>
    public static int HtDemucsChannelOf(AudioStemKind stem) => stem switch
    {
        AudioStemKind.DrumsBass => 0,
        AudioStemKind.Music => 1,
        AudioStemKind.GameSfx => 2,
        AudioStemKind.VoiceComms => 3,
        _ => throw new ArgumentOutOfRangeException(nameof(stem), stem, "Unknown audio stem kind."),
    };

    /// <summary>Inverse of <see cref="HtDemucsChannelOf"/>: maps HTDemucs v4 tensor channel [0..3] to HandPeg stem.</summary>
    public static AudioStemKind FromHtDemucsChannel(int channel) => channel switch
    {
        0 => AudioStemKind.DrumsBass,
        1 => AudioStemKind.Music,
        2 => AudioStemKind.GameSfx,
        3 => AudioStemKind.VoiceComms,
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, "HTDemucs channel must be in [0, 3]."),
    };
}

/// <summary>
/// Sample-accurate audio framing metadata shared across all four child stem sub-lanes of a separated clip.
/// </summary>
public readonly record struct AudioStemSampleSpan(
    int SampleRate,
    int Channels,
    long StartSample,
    long SampleCount,
    double SourceMediaOffsetSeconds = 0,
    int TrimLeadingSamples = 0,
    int TrimTrailingSamples = 0)
{
    /// <summary>Exclusive end sample index relative to the clip origin.</summary>
    public long EndSample => StartSample + SampleCount;

    /// <summary>Exact duration in seconds derived from <see cref="SampleCount"/> and <see cref="SampleRate"/>.</summary>
    public double DurationSeconds => SampleRate > 0 ? (double)SampleCount / SampleRate : 0;

    /// <summary>True when sample rate, channel count, and bounds are valid for stem separation.</summary>
    public bool IsValid => SampleRate > 0 && Channels == DemucsSpec.Channels && StartSample >= 0 && SampleCount > 0
        && TrimLeadingSamples >= 0 && TrimTrailingSamples >= 0
        && double.IsFinite(SourceMediaOffsetSeconds) && SourceMediaOffsetSeconds >= 0;

    /// <summary>Converts a relative time offset in seconds to a sample-accurate integer frame index.</summary>
    public long SampleAtSeconds(double seconds) =>
        SampleRate > 0 && double.IsFinite(seconds) ? (long)Math.Round(seconds * SampleRate, MidpointRounding.AwayFromZero) : 0;

    /// <summary>Converts a sample frame index to exact seconds at <see cref="SampleRate"/>.</summary>
    public double SecondsAtSample(long sample) => SampleRate > 0 ? (double)sample / SampleRate : 0;

    /// <summary>Returns a sample-aligned sub-span clipped to this span's bounds.</summary>
    public AudioStemSampleSpan Slice(long relativeStart, long count)
    {
        var clampedStart = Math.Clamp(relativeStart, 0, SampleCount);
        var clampedCount = Math.Clamp(count, 0, SampleCount - clampedStart);
        var offsetDelta = SecondsAtSample(clampedStart);
        return new AudioStemSampleSpan(
            SampleRate,
            Channels,
            StartSample + clampedStart,
            clampedCount,
            SourceMediaOffsetSeconds + offsetDelta);
    }
}

/// <summary>
/// One sample-aligned child audio sub-lane belonging to a separated parent clip (Voice/Comms, Game SFX, Music, or Drums/Bass).
/// </summary>
public sealed class AudioStemSubLane
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The parent <see cref="TimelineClip.Id"/> whose audio was separated.</summary>
    public Guid ParentClipId { get; set; }

    /// <summary>The parent <see cref="TimelineTrackModel.Id"/> that owns the child sub-lane stack.</summary>
    public Guid ParentTrackId { get; set; }

    /// <summary>Which of the four stems this sub-lane holds.</summary>
    public AudioStemKind Stem { get; set; }

    /// <summary>Optional user-edited label; empty uses <see cref="AudioStemCatalog.LabelOf"/>.</summary>
    public string Name { get; set; } = "";

    /// <summary>Display label shown on the timeline sub-lane header.</summary>
    [JsonIgnore]
    public string DisplayName => Name.Length > 0 ? Name : AudioStemCatalog.LabelOf(Stem);

    /// <summary>Path to the extracted 32-bit float stereo WAV stem file.</summary>
    public string StemFilePath { get; set; } = "";

    /// <summary>Deterministic SHA-256 cache key of the source audio slice and model version.</summary>
    public string ContentHash { get; set; } = "";

    /// <summary>Sample rate of <see cref="StemFilePath"/> (matches project/source timeline rate).</summary>
    public int SampleRate { get; set; } = DemucsSpec.TimelineSampleRate;

    /// <summary>Channel count (always 2 for stereo stems).</summary>
    public int Channels { get; set; } = DemucsSpec.Channels;

    /// <summary>Sample-accurate start frame aligned to the parent clip's media origin.</summary>
    public long StartSample { get; set; }

    /// <summary>Exact number of stereo sample frames in this stem file.</summary>
    public long SampleCount { get; set; }

    /// <summary>Media start time in seconds on the parent source file.</summary>
    public double SourceMediaOffset { get; set; }

    /// <summary>Sub-lane gain in decibels (0 = unity).</summary>
    public double GainDb { get; set; }

    public bool IsMuted { get; set; }
    public bool IsSoloed { get; set; }
    public bool IsLocked { get; set; }

    /// <summary>Per-stem audio processing chain (Studio Voice on Voice/Comms, EQ on Music, etc.); omitted when null.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrackAudioFilters? AudioFilters { get; set; }

    /// <summary>Optional custom sub-lane row height in DIP; null uses default height.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LaneHeight { get; set; }

    /// <summary>Unknown fields from newer HandPeg versions, preserved across save/load.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>Sample-accurate span view of this sub-lane.</summary>
    [JsonIgnore]
    public AudioStemSampleSpan SampleSpan => new(SampleRate, Channels, StartSample, SampleCount, SourceMediaOffset);

    /// <summary>
    /// Projects this stem sub-lane into a child <see cref="TimelineTrackModel"/> with one sample-aligned audio clip,
    /// ready for timeline parenting and audio mixer evaluation.
    /// </summary>
    public TimelineTrackModel ToTimelineTrack(int trackNumber, double clipStartSeconds, double clipEndSeconds)
    {
        var duration = Math.Max(0, clipEndSeconds - clipStartSeconds);
        var sourceDuration = SampleRate > 0 ? (double)SampleCount / SampleRate : duration;
        var track = new TimelineTrackModel
        {
            Id = Id,
            TrackNumber = trackNumber,
            Name = DisplayName,
            Kind = TimelineTrackKind.Audio,
            ParentTrackId = ParentTrackId == Guid.Empty ? null : ParentTrackId,
            StreamOrdinal = -(int)Stem - 2,
            GainDb = GainDb,
            IsMuted = IsMuted,
            IsSoloed = IsSoloed,
            IsLocked = IsLocked,
            AudioFilters = AudioFilters,
            Height = LaneHeight,
        };
        track.Clips.Add(new TimelineClip
        {
            ContentKind = LayerKind.Audio,
            SourcePath = StemFilePath,
            AudioStreamIndex = 0,
            Start = clipStartSeconds,
            End = clipEndSeconds,
            MediaOffset = 0,
            SourceDuration = sourceDuration,
            ParentClipId = ParentClipId == Guid.Empty ? null : ParentClipId,
        });
        return track;
    }

    /// <summary>Creates a shallow copy of this sub-lane.</summary>
    public AudioStemSubLane Snapshot() => (AudioStemSubLane)MemberwiseClone();
}

/// <summary>
/// The 4-stem separation set for a single parent clip: holds source provenance, alignment metadata,
/// execution provider telemetry, and the four sample-aligned <see cref="AudioStemSubLane"/> children.
/// </summary>
public sealed class AudioStemGroup
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ParentClipId { get; set; }

    public Guid ParentTrackId { get; set; }

    public string SourcePath { get; set; } = "";

    public int SourceAudioStreamIndex { get; set; }

    public double SourceMediaOffset { get; set; }

    public double SourceDurationSeconds { get; set; }

    public int SampleRate { get; set; } = DemucsSpec.TimelineSampleRate;

    public long TotalSamples { get; set; }

    public string ModelId { get; set; } = DemucsSpec.DefaultModelName;

    public string ExecutionProvider { get; set; } = "";

    /// <summary>When true (default), the parent clip's mixed audio is muted while these stems play.</summary>
    public bool MuteParentAudio { get; set; } = true;

    /// <summary>Whether the four child sub-lanes are expanded beneath the parent track.</summary>
    public bool IsExpanded { get; set; } = true;

    /// <summary>The four child stem sub-lanes in canonical order.</summary>
    public List<AudioStemSubLane> Lanes { get; set; } = [];

    /// <summary>Unknown fields from newer HandPeg versions, preserved across save/load.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>Finds the sub-lane for <paramref name="stem"/>, or null when missing.</summary>
    public AudioStemSubLane? GetLane(AudioStemKind stem) => Lanes.FirstOrDefault(l => l.Stem == stem);

    /// <summary>
    /// Verifies that all four distinct stems are present and strictly sample-aligned with this group and each other.
    /// </summary>
    public bool ValidateAlignment(out string? error)
    {
        if (ParentClipId == Guid.Empty)
        {
            error = "ParentClipId must not be empty.";
            return false;
        }

        if (SampleRate <= 0 || TotalSamples <= 0)
        {
            error = "SampleRate and TotalSamples must be positive.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(ModelId))
        {
            error = "ModelId must not be empty.";
            return false;
        }

        if (Lanes.Count != AudioStemCatalog.StemCount)
        {
            error = string.Create(CultureInfo.InvariantCulture, $"Expected {AudioStemCatalog.StemCount} stem lanes, found {Lanes.Count}.");
            return false;
        }

        var seen = new HashSet<AudioStemKind>();
        long? commonStart = null;
        foreach (var lane in Lanes)
        {
            if (!seen.Add(lane.Stem))
            {
                error = $"Duplicate stem sub-lane: {lane.Stem}.";
                return false;
            }

            if (lane.ParentClipId != ParentClipId)
            {
                error = $"Stem {lane.Stem} ParentClipId does not match group ParentClipId.";
                return false;
            }

            if (lane.SampleRate != SampleRate)
            {
                error = string.Create(CultureInfo.InvariantCulture, $"Stem {lane.Stem} SampleRate ({lane.SampleRate}) differs from group ({SampleRate}).");
                return false;
            }

            if (lane.Channels != DemucsSpec.Channels)
            {
                error = string.Create(CultureInfo.InvariantCulture, $"Stem {lane.Stem} Channels ({lane.Channels}) must be {DemucsSpec.Channels}.");
                return false;
            }

            if (lane.SampleCount != TotalSamples)
            {
                error = string.Create(CultureInfo.InvariantCulture, $"Stem {lane.Stem} SampleCount ({lane.SampleCount}) differs from group TotalSamples ({TotalSamples}).");
                return false;
            }

            if (commonStart is null)
            {
                commonStart = lane.StartSample;
            }
            else if (lane.StartSample != commonStart.Value)
            {
                error = string.Create(CultureInfo.InvariantCulture, $"Stem {lane.Stem} StartSample ({lane.StartSample}) is misaligned with sibling start ({commonStart.Value}).");
                return false;
            }
        }

        error = null;
        return true;
    }

    /// <summary>Creates a canonical 4-stem group with all four sample-aligned sub-lanes populated.</summary>
    public static AudioStemGroup Create(
        Guid parentClipId,
        Guid parentTrackId,
        string sourcePath,
        int sourceAudioStreamIndex,
        AudioStemSampleSpan span,
        IReadOnlyDictionary<AudioStemKind, string> stemPaths,
        string modelId,
        string executionProvider,
        string contentHash = "")
    {
        if (!span.IsValid)
            throw new ArgumentException("AudioStemSampleSpan is invalid.", nameof(span));

        var group = new AudioStemGroup
        {
            ParentClipId = parentClipId,
            ParentTrackId = parentTrackId,
            SourcePath = sourcePath,
            SourceAudioStreamIndex = sourceAudioStreamIndex,
            SourceMediaOffset = span.SourceMediaOffsetSeconds,
            SourceDurationSeconds = span.DurationSeconds,
            SampleRate = span.SampleRate,
            TotalSamples = span.SampleCount,
            ModelId = modelId,
            ExecutionProvider = executionProvider,
        };

        foreach (var kind in AudioStemCatalog.All)
        {
            if (!stemPaths.TryGetValue(kind, out var filePath) || string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException($"Missing stem output path for {kind}.", nameof(stemPaths));

            group.Lanes.Add(new AudioStemSubLane
            {
                ParentClipId = parentClipId,
                ParentTrackId = parentTrackId,
                Stem = kind,
                StemFilePath = filePath,
                ContentHash = contentHash,
                SampleRate = span.SampleRate,
                Channels = span.Channels,
                StartSample = span.StartSample,
                SampleCount = span.SampleCount,
                SourceMediaOffset = span.SourceMediaOffsetSeconds,
            });
        }

        return group;
    }
}

/// <summary>Standalone sidecar manifest for persisting stem groups outside or beside a .hproj file.</summary>
public sealed class AudioStemManifest
{
    public const string FormatName = "handpeg-audio-stems";
    public const int CurrentVersion = 1;

    public string Format { get; set; } = FormatName;
    public int Version { get; set; } = CurrentVersion;
    public List<AudioStemGroup> Groups { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>
/// Serialization contract for stem sub-lanes in .hproj files (via <see cref="ProjectFile.Extra"/>) and standalone manifests.
/// Uses <see cref="ProjectStore.JsonOptions"/> so camelCase naming, string enums, and default skipping match every other project section.
/// </summary>
public static class AudioStemProjectContract
{
    /// <summary>JSON property name stored in <see cref="ProjectFile.Extra"/> until promoted to a direct property.</summary>
    public const string ProjectExtensionKey = "audioStemGroups";

    public static string SerializeGroup(AudioStemGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return JsonSerializer.Serialize(group, ProjectStore.JsonOptions);
    }

    public static AudioStemGroup? DeserializeGroup(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<AudioStemGroup>(json, ProjectStore.JsonOptions);
    }

    public static string SerializeGroups(IReadOnlyList<AudioStemGroup> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        return JsonSerializer.Serialize(groups, ProjectStore.JsonOptions);
    }

    public static List<AudioStemGroup> DeserializeGroups(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<List<AudioStemGroup>>(json, ProjectStore.JsonOptions) ?? [];
    }

    public static string SerializeManifest(AudioStemManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return JsonSerializer.Serialize(manifest, ProjectStore.JsonOptions);
    }

    public static AudioStemManifest? DeserializeManifest(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<AudioStemManifest>(json, ProjectStore.JsonOptions);
    }

    /// <summary>
    /// Attaches <paramref name="groups"/> onto <paramref name="project"/>'s <see cref="ProjectFile.Extra"/> dictionary
    /// under <see cref="ProjectExtensionKey"/>; removes the key when <paramref name="groups"/> is empty.
    /// </summary>
    public static void AttachToProject(ProjectFile project, IReadOnlyList<AudioStemGroup> groups)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(groups);
        if (groups.Count == 0)
        {
            project.Extra?.Remove(ProjectExtensionKey);
            return;
        }

        project.Extra ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        project.Extra[ProjectExtensionKey] = JsonSerializer.SerializeToElement(groups, ProjectStore.JsonOptions);
    }

    /// <summary>Reads any stem groups stored in <paramref name="project"/>'s extension data; returns empty when absent.</summary>
    public static List<AudioStemGroup> ReadFromProject(ProjectFile project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.Extra is null || !project.Extra.TryGetValue(ProjectExtensionKey, out var element) || element.ValueKind != JsonValueKind.Array)
            return [];
        return element.Deserialize<List<AudioStemGroup>>(ProjectStore.JsonOptions) ?? [];
    }
}

/// <summary>HTDemucs v4 model constants and paths shared between HandPegApp and HandPeg.AiWorker.</summary>
public static class DemucsSpec
{
    /// <summary>Native sample rate of HTDemucs v4 weights (44.1 kHz).</summary>
    public const int ModelSampleRate = 44_100;

    /// <summary>Standard HandPeg sequence audio sample rate (48 kHz).</summary>
    public const int TimelineSampleRate = 48_000;

    /// <summary>Stereo channel count.</summary>
    public const int Channels = 2;

    /// <summary>Four output stems.</summary>
    public const int StemCount = AudioStemCatalog.StemCount;

    /// <summary>HTDemucs v4 native segment duration in seconds (7.8 s * 44,100 = 343,980 samples).</summary>
    public const double DefaultChunkSeconds = 7.8;

    /// <summary>Exact HTDemucs v4 native segment length in stereo sample frames.</summary>
    public const int DefaultChunkSamples = 343_980;

    /// <summary>Default 25% chunk overlap (75% hop stride).</summary>
    public const double DefaultOverlapRatio = 0.25;

    /// <summary>Default triangular overlap-add transition power (Meta Demucs default = 1.0).</summary>
    public const float DefaultTransitionPower = 1.0f;

    /// <summary>Canonical model identifier written into project stem groups.</summary>
    public const string DefaultModelName = "htdemucs_v4";

    /// <summary>ONNX model filename under <c>deps\models\</c>.</summary>
    public const string DefaultModelFileName = "htdemucs_v4.onnx";

    /// <summary>Optional environment variable overriding the ONNX model file path.</summary>
    public const string ModelPathVariable = "HANDPEG_DEMUCS_MODEL";

    /// <summary>Resolves the HTDemucs v4 ONNX model path (env override, else <c>deps\models\htdemucs_v4.onnx</c>).</summary>
    public static string ResolveModelPath(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
            return overridePath;
        if (Environment.GetEnvironmentVariable(ModelPathVariable) is { Length: > 0 } envPath)
            return envPath;
        return Path.Combine(AppPaths.Deps, "models", DefaultModelFileName);
    }
}

// ----- Internal IPC contract between AudioStemService (HandPegApp) and DemucsHandler (HandPeg.AiWorker) -----

/// <summary>Whether the worker processes one pre-framed chunk or runs the full overlap-add loop over the shared buffer.</summary>
internal enum DemucsJobMode
{
    SingleChunk = 0,
    FullBuffer = 1,
}

[Flags]
internal enum DemucsJobFlags
{
    None = 0,
    PreferDirectMl = 1 << 0,
    AllowCpuFallback = 1 << 1,
    RaisedCosineWindow = 1 << 2,
}

/// <summary>
/// Shared-memory header at offset 0 of a named Demucs PCM mapping: carries framing parameters, live chunk progress,
/// cooperative cancellation, and the execution provider actually used (DirectML or Cpu).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = SizeBytes)]
internal struct DemucsSharedHeader
{
    public const int SizeBytes = 256;
    public const int MagicValue = 0x58554D44; // "DMUX"
    public const int CurrentVersion = 1;

    [FieldOffset(0)] public int Magic;
    [FieldOffset(4)] public int Version;
    [FieldOffset(8)] public int Mode;
    [FieldOffset(12)] public int SampleRate;
    [FieldOffset(16)] public int Channels;
    [FieldOffset(20)] public int StemCount;
    [FieldOffset(24)] public long TotalSamples;
    [FieldOffset(32)] public int ChunkSamples;
    [FieldOffset(36)] public float OverlapRatio;
    [FieldOffset(40)] public float TransitionPower;
    [FieldOffset(44)] public int Flags;
    [FieldOffset(48)] public int TotalChunks;
    [FieldOffset(52)] public int CompletedChunks;
    [FieldOffset(56)] public int CancelRequested;
    [FieldOffset(60)] public int UsedProvider;
    [FieldOffset(64)] public long InputOffsetBytes;
    [FieldOffset(72)] public long OutputOffsetBytes;
}

/// <summary>
/// Wire constants and buffer layout helpers shared by <c>AudioStemService</c> and <c>tools/AiWorker/DemucsHandler.cs</c>
/// without modifying Pass 6.0B's <c>AiWorkerProtocol.cs</c>.
/// </summary>
internal static class DemucsWireProtocol
{
    /// <summary>
    /// AiJobKind slot claimed by DemucsHandler via reflection in AiWorkerService (one owner per kind, or the worker refuses to start):
    /// 12 is StudioKeyerPass.MatteRefineJobKind and 13 CorridorKeyEngine.CorridorKeyJobKind, so Demucs takes the 20-21 block.
    /// </summary>
    public const AiJobKind SeparateJobKind = (AiJobKind)20;

    /// <summary>AiJobKind slot for probing HTDemucs v4 availability and provider selection.</summary>
    public const AiJobKind ProbeJobKind = (AiJobKind)21;

    /// <summary>Unallocated AiModelId slot identifying HTDemucs v4.</summary>
    public const AiModelId ModelId = (AiModelId)6;

    /// <summary>Required prefix for named shared PCM mappings.</summary>
    public const string MappingPrefix = "HandPegDemucs";

    private const long Alignment = 64;

    public static string MappingName(int processId, long sequence) =>
        string.Create(CultureInfo.InvariantCulture, $"{MappingPrefix}_{processId}_{sequence}");

    /// <summary>
    /// Computes 64-byte-aligned byte offsets for planar stereo float32 input [2, sampleFrames]
    /// and 4-stem planar stereo float32 output [4, 2, sampleFrames].
    /// </summary>
    public static bool TryComputeLayout(long sampleFrames, out long inputOffset, out long outputOffset, out long totalBytes)
    {
        inputOffset = 0;
        outputOffset = 0;
        totalBytes = 0;
        if (sampleFrames <= 0 || sampleFrames > 250_000_000L)
            return false;

        try
        {
            checked
            {
                inputOffset = AlignUp(DemucsSharedHeader.SizeBytes, Alignment);
                var inputBytes = sampleFrames * DemucsSpec.Channels * sizeof(float);
                outputOffset = AlignUp(inputOffset + inputBytes, Alignment);
                var outputBytes = sampleFrames * DemucsSpec.StemCount * DemucsSpec.Channels * sizeof(float);
                totalBytes = AlignUp(outputOffset + outputBytes, Alignment);
                return true;
            }
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    public static byte[] EncodeMappingPayload(string mappingName) => Encoding.UTF8.GetBytes(mappingName);

    public static bool TryDecodeMappingPayload(ReadOnlySpan<byte> payload, out string mappingName)
    {
        mappingName = "";
        if (payload.IsEmpty || payload.Length > 256)
            return false;
        var text = Encoding.UTF8.GetString(payload);
        if (!text.StartsWith(MappingPrefix, StringComparison.Ordinal) || text.AsSpan().IndexOfAny(" \t\r\n\"") >= 0)
            return false;
        mappingName = text;
        return true;
    }

    private static long AlignUp(long value, long alignment) => (value + alignment - 1) / alignment * alignment;
}
