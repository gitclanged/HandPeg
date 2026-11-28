using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0C: Unpack AI Audio Stems wiring. HandPeg.AiWorker refuses to start when two handlers claim one AiJobKind, so the Demucs
/// slots must stay clear of the keyer's; stem Sub-Lanes are recognised by their StreamOrdinal (never a stream lane's); and the Stem
/// Re-Mix presets stay within the track gain range and the UI microcopy law, with every ducking preset also marking a voice.
/// </summary>
public static class AudioStemWiring60CTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("demucs-60c-job-slots",
            "# HTDemucs v4 worker slots: distinct, unnamed, and clear of the keyer matte (12) and CorridorKey (13) slots.",
            JobSlots);
        yield return GoldenKit.Case("demucs-60c-stem-lane-ordinals",
            "# Stem Sub-Lanes: StreamOrdinal -2..-5 round-trips each stem and never aliases a stream lane or a video track.",
            StemLaneOrdinals);
        yield return GoldenKit.Case("demucs-60c-remix-presets",
            "# Stem Re-Mix presets: unique ids, concise labels, neutral first preset, bounded gains, ducking presets mark a voice.",
            RemixPresets);
    }

    private static void JobSlots(Action<bool, string> expect)
    {
        AiJobKind[] kinds = [DemucsWireProtocol.SeparateJobKind, DemucsWireProtocol.ProbeJobKind];
        expect(kinds[0] != kinds[1] && kinds.All(k => !Enum.IsDefined(k)),
            "Demucs Separate and Probe slots are distinct and outside the named AiJobKind set");

        // CorridorKeyEngine is compiled only with IncludeCorridorKey, so its slot (13) is checked by value.
        expect(!kinds.Contains(StudioKeyerPass.MatteRefineJobKind) && !kinds.Contains((AiJobKind)13),
            "Demucs slots never collide with the keyer matte refine or CorridorKey slots");
        expect(!Enum.IsDefined(DemucsWireProtocol.ModelId), "the HTDemucs v4 model id is outside the named AiModelId set");
    }

    private static void StemLaneOrdinals(Action<bool, string> expect)
    {
        var roundTrip = AudioStemCatalog.All.All(s => AudioStemLanes.StemOf(AudioStemLanes.OrdinalOf(s)) == s);
        var distinct = AudioStemCatalog.All.Select(AudioStemLanes.OrdinalOf).Distinct().Count() == AudioStemCatalog.StemCount;
        int?[] others = [null, -1, 0, 1, 7, -(AudioStemCatalog.StemCount + 2), int.MinValue];
        expect(roundTrip && distinct && others.All(o => AudioStemLanes.StemOf(o) is null),
            "stem ordinals round-trip, are distinct, and never alias stream lanes (>= 0) or unset ordinals");

        var parentTrack = Guid.NewGuid();
        var projected = AudioStemCatalog.All.All(s =>
        {
            var lane = new AudioStemSubLane
            {
                Stem = s,
                ParentClipId = Guid.NewGuid(),
                ParentTrackId = parentTrack,
                StemFilePath = "stem.wav",
                SampleCount = DemucsSpec.TimelineSampleRate,
            };
            var track = lane.ToTimelineTrack(1, 0, 1);
            return AudioStemLanes.StemOf(track) == s && AudioStemLanes.IsStemLane(track) && track.ParentTrackId == parentTrack;
        });
        expect(projected, "AudioStemSubLane.ToTimelineTrack rows are recognised as their stem's Sub-Lane under the parent track");

        var video = new TimelineTrackModel { Kind = TimelineTrackKind.Video, StreamOrdinal = AudioStemLanes.OrdinalOf(AudioStemKind.Music) };
        var stream = new TimelineTrackModel { Kind = TimelineTrackKind.Audio, StreamOrdinal = 0 };
        var plain = new TimelineTrackModel { Kind = TimelineTrackKind.Audio };
        expect(!AudioStemLanes.IsStemLane(video) && !AudioStemLanes.IsStemLane(stream) && !AudioStemLanes.IsStemLane(plain),
            "video tracks, stream lanes and plain audio tracks are never stem Sub-Lanes");
    }

    private static void RemixPresets(Action<bool, string> expect)
    {
        var presets = AudioStemRemixCatalog.All;
        expect(presets.Count >= 4 && presets.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() == presets.Count,
            "at least four re-mix presets with unique ids");

        static int Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        expect(presets.All(p => p.Name.Length > 0 && Words(p.Name) <= 4 && Words(p.Tip) <= 12),
            "preset labels are at most 4 words and tooltips at most 12 (UI microcopy law)");

        expect(AudioStemCatalog.All.All(s => presets[0].MixOf(s) == default),
            "the first preset restores the separated mix (0 dB, unmuted, no roles)");

        var bounded = presets.All(p => AudioStemCatalog.All.All(s =>
            p.MixOf(s) is var mix && double.IsFinite(mix.GainDb) && mix.GainDb is >= -40 and <= 24 && !(mix.Voice && mix.Duck)));
        expect(bounded, "every stem gain lies in the clip gain range and no stem is both the voice and ducked");

        var duck = AudioStemRemixCatalog.Find("duck-sfx");
        expect(duck is not null && duck.MixOf(AudioStemKind.VoiceComms).Voice && duck.MixOf(AudioStemKind.GameSfx) is { Duck: true, Muted: false },
            "Duck SFX Under Voice marks Voice / Comms as the voice and ducks Game SFX under it");

        var ducking = presets.Where(p => AudioStemCatalog.All.Any(s => p.MixOf(s).Duck)).ToList();
        expect(ducking.Count > 0 && ducking.All(p => AudioStemCatalog.All.Any(s => p.MixOf(s).Voice)),
            "every preset that ducks also marks a voice (ducking needs both)");
        expect(AudioStemRemixCatalog.Find("unknown") is null && AudioStemRemixCatalog.Find(null) is null, "unknown preset ids resolve to null");
    }
}
