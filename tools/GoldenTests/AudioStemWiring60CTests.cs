using System.IO;
using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;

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
        yield return GoldenKit.Case("demucs-60c-stem-families",
            "# Stem families: each track owns its stems, mutes carry them, a re-mix keeps a master mute, streams and stems never play twice.",
            StemFamilies);
    }

    private static void StemFamilies(Action<bool, string> expect)
    {
        static TimelineClip Clip(LayerKind kind, string path, double start, double end) => new()
        {
            ContentKind = kind, SourcePath = path, Start = start, End = end, SourceDuration = 60, AudioStreamIndex = kind == LayerKind.Audio ? 0 : 1,
            State = new LayerState
            {
                Kind = kind, Name = Path.GetFileNameWithoutExtension(path), ImagePath = path, MediaDuration = 60, SizeWidth = 1,
                ImageWidth = kind == LayerKind.Audio ? 0 : 1920, ImageHeight = kind == LayerKind.Audio ? 0 : 1080,
            },
        };

        var document = new TimelineDocument { Width = 1920, Height = 1080, NaturalWidth = 1920, NaturalHeight = 1080, FrameRate = FrameRate.Fps30 };
        var (picture, second) = (new TimelineTrackModel { Kind = TimelineTrackKind.Video, TrackNumber = 1 }, new TimelineTrackModel { Kind = TimelineTrackKind.Video, TrackNumber = 2 });
        var (roomA, roomB) = (new TimelineTrackModel { Kind = TimelineTrackKind.Audio, TrackNumber = 1 }, new TimelineTrackModel { Kind = TimelineTrackKind.Audio, TrackNumber = 2 });
        var (game, cam) = (Clip(LayerKind.VideoFile, "D:/stems/game.mkv", 0, 8), Clip(LayerKind.VideoFile, "D:/stems/cam.mkv", 0, 8));
        var (talkA, talkB) = (Clip(LayerKind.Audio, "D:/stems/room-a.wav", 0, 4), Clip(LayerKind.Audio, "D:/stems/room-b.wav", 4, 8));
        (picture.Clips, second.Clips, roomA.Clips, roomB.Clips) = ([game], [cam], [talkA], [talkB]);
        document.Tracks.AddRange([picture, second, roomA, roomB]);
        var vm = ViewModelFixture.Create(document);

        TimelineClip Find(Guid id) => vm.Document.FindClip(id)!;
        List<TimelineClip> StemsOf(Guid id) => [.. vm.Document.Tracks.Where(AudioStemLanes.IsStemLane).SelectMany(t => t.Clips).Where(c => c.ParentClipId == id)];
        TimelineClip StemOf(Guid id, AudioStemKind stem) =>
            vm.Document.Tracks.Where(t => AudioStemLanes.StemOf(t) == stem).SelectMany(t => t.Clips).First(c => c.ParentClipId == id);
        void Place(Guid id)
        {
            var source = Find(id);
            var group = new AudioStemGroup
            {
                ParentClipId = id, SampleRate = DemucsSpec.TimelineSampleRate,
                Lanes = [.. AudioStemCatalog.All.Select(s => new AudioStemSubLane
                {
                    Stem = s, ParentClipId = id, StemFilePath = $"D:/stems/{id:N}-{(int)s}.wav", SampleRate = DemucsSpec.TimelineSampleRate,
                    SampleCount = (long)Math.Round(source.Duration * DemucsSpec.TimelineSampleRate),
                })],
            };
            vm.PlaceStems(vm.ViewOf(source)!, id, source.SourcePath!, Math.Max(source.AudioStreamIndex, 0), source.MediaOffset, source.Duration,
                new DemucsSeparationResult(group, FromCache: false, "DirectML", TimeSpan.Zero));
        }

        // Two recordings on audio tracks of their own: each track owns its stems' Sub-Lanes, and its mute carries them.
        Place(talkA.Id);
        Place(talkB.Id);
        var stemLanes = vm.Document.Tracks.Where(AudioStemLanes.IsStemLane).ToList();
        expect(stemLanes.Count == 8 && stemLanes.All(l => l.ParentTrackId == roomA.Id && l.Clips.All(c => c.ParentClipId == talkA.Id)
                                                          || l.ParentTrackId == roomB.Id && l.Clips.All(c => c.ParentClipId == talkB.Id)),
            "two recordings on their own audio tracks get stem Sub-Lanes of their own track (none shared, none top-level)");

        var rowA = vm.ViewOf(Find(talkA.Id))!;
        vm.ToggleHidden(rowA);
        expect(vm.IsAudioRowMuted(rowA) && StemsOf(talkA.Id).All(c => c.IsHidden) && StemsOf(talkB.Id).All(c => !c.IsHidden),
            "an audio track's mute silences its own stems with it, and only its own");
        vm.ToggleHidden(rowA);
        expect(!vm.IsAudioRowMuted(rowA) && StemsOf(talkA.Id).All(c => !c.IsHidden) && Find(talkA.Id).IsHidden,
            "unmuting it brings its stems back while the separated recording stays silent");

        // A video track's master mute and a re-mix: the mute holds until it is lifted, then the preset plays.
        Place(game.Id);
        var rowGame = vm.ViewOf(Find(game.Id))!;
        vm.SetTrackSoundMuted(rowGame, true);
        var stemView = vm.ViewOf(StemOf(game.Id, AudioStemKind.GameSfx))!;
        vm.ApplyStemRemix(stemView, AudioStemRemixCatalog.Find("voice-only")!);
        expect(StemsOf(game.Id).All(c => c.IsHidden) && vm.IsRowSoundMuted(rowGame),
            "Voice Only on a master-muted track keeps every stem silent");
        vm.ApplyStemRemix(stemView, AudioStemRemixCatalog.All[0]);
        expect(StemsOf(game.Id).All(c => c.IsHidden && !c.IsMuted) && vm.IsRowSoundMuted(rowGame),
            "As Separated on a master-muted track keeps it muted (the preset's mutes cleared, nothing audible)");
        vm.ApplyStemRemix(stemView, AudioStemRemixCatalog.Find("voice-only")!);
        vm.SetTrackSoundMuted(rowGame, false);
        var others = AudioStemCatalog.All.Where(s => s != AudioStemKind.VoiceComms).Select(s => StemOf(game.Id, s)).ToList();
        expect(!StemOf(game.Id, AudioStemKind.VoiceComms).IsHidden && others.All(c => c is { IsHidden: true, IsMuted: true }) && Find(game.Id).IsMuted,
            "unmuting then plays the preset: Voice Only's voice alone, the separated clip still silent");

        // Stems first, then Unpack Audio Streams: the separated stream gets no clip of its own.
        var streams = new MediaInfo("matroska", 8, 0, null,
            [new AudioStreamInfo(1, "aac", 2, "stereo", 48_000, 0, "Game", ""), new AudioStreamInfo(2, "aac", 1, "mono", 48_000, 0, "Mic", "")], []);
        var unpacked = vm.UnpackStreams(rowGame, streams, undoable: true);
        var gameStreams = vm.Document.Tracks.Where(t => t.ParentTrackId == picture.Id && t.StreamOrdinal >= 0).SelectMany(t => t.Clips).ToList();
        expect(unpacked && gameStreams.Count == 1 && gameStreams[0].AudioStreamIndex == 2 && StemsOf(game.Id).Count == 4 && Find(game.Id).AudioStreamIndex == -1,
            "Unpack Audio Streams after the stems: the separated stream gets no clip (its stems stand in), the other stream unpacks");

        // Streams first, then a stream's stems: they join the video track's audio stack and the stream silences; neither runs twice.
        var rowCam = vm.ViewOf(Find(cam.Id))!;
        vm.UnpackStreams(rowCam, streams, undoable: true);
        var firstStream = vm.Document.Tracks.Where(t => t.ParentTrackId == second.Id && t.StreamOrdinal >= 0).SelectMany(t => t.Clips).First(c => c.AudioStreamIndex == 1);
        var streamView = vm.ViewOf(firstStream)!;
        var could = vm.CanUnpackAudioStems(streamView);
        Place(firstStream.Id);
        expect(could && StemsOf(firstStream.Id).Count == 4 && Find(firstStream.Id).IsHidden
               && vm.Document.Tracks.Where(AudioStemLanes.IsStemLane).Where(t => t.Clips.Any(c => c.ParentClipId == firstStream.Id)).All(t => t.ParentTrackId == second.Id)
               && !vm.CanUnpackStreams(rowCam) && !vm.CanUnpackAudioStems(streamView),
            "Unpack Audio Streams first: a stream's stems join its video track's audio stack, the stream silences, neither command runs twice");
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
