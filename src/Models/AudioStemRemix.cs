using HandPegApp.Models.Timeline;

namespace HandPegApp.Models;

// ----- Pass 6.0C: stem Sub-Lane identity and per-stem re-mix presets -----
// A stem Sub-Lane is an audio track whose StreamOrdinal is -(stem) - 2 (AudioStemSubLane.ToTimelineTrack), so it never aliases a
// "Stream N" lane (ordinal >= 0) or its output-track mapping. A re-mix preset sets each stem clip's gain, mute and voice / Auto-Duck
// role; the ducking itself is the SIMD AudioMixer's existing voice ducking (Duck By amount from the Audio settings).

/// <summary>One stem's mix in a re-mix preset: clip gain (dB), mute, and its voice / Auto-Duck role.</summary>
public readonly record struct AudioStemMix(double GainDb = 0, bool Muted = false, bool Voice = false, bool Duck = false);

/// <summary>A named per-stem re-mix (label of at most 4 words, tooltip of at most 12).</summary>
public sealed record AudioStemRemixPreset(
    string Id,
    string Name,
    string Tip,
    AudioStemMix VoiceComms,
    AudioStemMix GameSfx,
    AudioStemMix Music,
    AudioStemMix DrumsBass)
{
    /// <summary>The mix this preset gives <paramref name="stem"/>.</summary>
    public AudioStemMix MixOf(AudioStemKind stem) => stem switch
    {
        AudioStemKind.VoiceComms => VoiceComms,
        AudioStemKind.GameSfx => GameSfx,
        AudioStemKind.Music => Music,
        AudioStemKind.DrumsBass => DrumsBass,
        _ => throw new ArgumentOutOfRangeException(nameof(stem), stem, "Unknown audio stem kind."),
    };
}

/// <summary>The Stem Re-Mix menu's presets, in menu order.</summary>
public static class AudioStemRemixCatalog
{
    private static readonly AudioStemMix Neutral = new();
    private static readonly AudioStemMix Voice = new(Voice: true);
    private static readonly AudioStemMix Ducked = new(Duck: true);
    private static readonly AudioStemMix Silent = new(Muted: true);

    /// <summary>Every preset; the first restores the separated mix (all stems at 0 dB, no roles).</summary>
    public static IReadOnlyList<AudioStemRemixPreset> All { get; } =
    [
        new("as-separated", "As Separated", "Every stem at 0 dB, no ducking.", Neutral, Neutral, Neutral, Neutral),
        new("duck-sfx", "Duck SFX Under Voice", "Game SFX turns down while Voice / Comms speaks.", Voice, Ducked, Neutral, Neutral),
        new("duck-music", "Duck Music Under Voice", "Music and Drums / Bass turn down while voice speaks.", Voice, Neutral, Ducked, Ducked),
        new("voice-focus", "Voice Focus", "Voice up; SFX, Music and Drums / Bass lowered and ducked.",
            new(GainDb: 2, Voice: true), new(GainDb: -6, Duck: true), new(GainDb: -9, Duck: true), new(GainDb: -9, Duck: true)),
        new("remove-voice", "Remove Voice", "Mutes Voice / Comms; keeps the game and music.", Silent, Neutral, Neutral, Neutral),
        new("voice-only", "Voice Only", "Mutes every stem except Voice / Comms.", Neutral, Silent, Silent, Silent),
    ];

    /// <summary>The preset with <paramref name="id"/>, or null.</summary>
    public static AudioStemRemixPreset? Find(string? id) => All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
}

/// <summary>Maps the four stems to and from their Sub-Lanes' <see cref="TimelineTrackModel.StreamOrdinal"/> (-2 .. -5).</summary>
public static class AudioStemLanes
{
    /// <summary>The StreamOrdinal of <paramref name="stem"/>'s Sub-Lane (Voice / Comms -2 .. Drums / Bass -5).</summary>
    public static int OrdinalOf(AudioStemKind stem) => -(int)stem - 2;

    /// <summary>The stem a StreamOrdinal marks, or null for stream lanes (>= 0), unset ordinals and out-of-range values.</summary>
    public static AudioStemKind? StemOf(int? streamOrdinal) =>
        streamOrdinal is <= -2 and >= -(AudioStemCatalog.StemCount + 1) and var ordinal ? (AudioStemKind)(-ordinal - 2) : null;

    /// <summary>The stem an audio track carries, or null when it is not a stem Sub-Lane.</summary>
    public static AudioStemKind? StemOf(TimelineTrackModel track) =>
        track.Kind == TimelineTrackKind.Audio ? StemOf(track.StreamOrdinal) : null;

    /// <summary>Whether <paramref name="track"/> is a stem Sub-Lane.</summary>
    public static bool IsStemLane(TimelineTrackModel track) => StemOf(track) is not null;
}
