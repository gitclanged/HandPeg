using System.IO;
using System.Text.Json;
using HandPegApp;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;
using HandPegApp.Shell;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0.4: the AI VOD Match &amp; Game Chapterizer. Stage 1 embedding switch segmentation (games split, an excursion kept, a game that
/// returns keeps its id, taught references name it), Stage 2 hysteresis match / lobby boundaries (cues, zero-shot states, the analyzer's
/// HUD and motion), the non-destructive chapter model (transaction, undo, clone, JSON), the 1-click Extract / Strip / Batch actions, and
/// the VodEmbed worker contract with its wiring.
/// </summary>
public static class VodChapterizer604Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("vod-604-game-switch", "# VOD chapterizer Stage 1 (Pass 6.0.4): embedding prototypes split games at the switch, keep a short excursion, give a returning game its id, and taught references name it and suggest its preset.", GameSwitch);
        yield return GoldenKit.Case("vod-604-match-hysteresis", "# VOD chapterizer Stage 2 (Pass 6.0.4): HUD x motion zero-shot scores with hysteresis find match and dead-air boundaries; a death screen never ends a match; the analyzer reads HUD, motion and loading cues.", MatchHysteresis);
        yield return GoldenKit.Case("vod-604-chapter-model", "# Non-destructive chapters (Pass 6.0.4): cleaned, set in one transaction, rolled back with it, cloned, saved by name in JSON and omitted when none.", ChapterModel);
        yield return GoldenKit.Case("vod-604-actions", "# Chapter actions (Pass 6.0.4): Extract Match makes its own Sequence, Strip Dead Air ripples lobbies out with the chapters, Batch names one file per match, edges drag together.", Actions);
        yield return GoldenKit.Case("vod-604-embed-contract", "# VodEmbed (Pass 6.0.4): MobileCLIP-S0 pinned and routed as background work, its preprocessing (shortest edge 256, centre crop, RGB 0-1), the worker handler and the UI wiring.", EmbedContract);
    }

    // ----- Synthetic embeddings -----

    private const int Dim = 64;

    private static float[] Unit(Random random)
    {
        var v = new float[Dim];
        for (var i = 0; i < Dim; i++)
            v[i] = (float)(random.NextDouble() * 2 - 1);
        VodEmbedding.Normalize(v);
        return v;
    }

    // a * wa + b * wb + noise of norm `noise`, normalized.
    private static float[] Mix(float[] a, double wa, float[]? b, double wb, Random random, double noise = 0.15)
    {
        var n = Unit(random);
        var v = new float[Dim];
        for (var i = 0; i < Dim; i++)
            v[i] = (float)(a[i] * wa + (b is null ? 0 : b[i] * wb) + n[i] * noise);
        VodEmbedding.Normalize(v);
        return v;
    }

    private sealed record Scene(float[] Embedding, double Hud, double Motion, double Luma = 0.4);

    // A three-game VOD sampled every 10 s: A (lobby 0-100, match 100-500, a 20 s excursion, lobby 520-600), B (lobby 600-650, match
    // 650-1150, loading 1150-1200), A again (match 1200-1500, the VOD's end). Returns the samples and the B match vector (for teaching).
    private static (List<VodSample> Samples, float[] TeachB) Vod()
    {
        var random = new Random(604);
        var (a, la, b, lb, c) = (Unit(random), Unit(random), Unit(random), Unit(random), Unit(random));
        var samples = new List<VodSample>();
        void Add(double from, double to, Func<Scene> scene)
        {
            for (var t = from; t < to - 1e-9; t += 10)
            {
                var s = scene();
                samples.Add(new VodSample(t, s.Embedding) { Hud = s.Hud, Motion = s.Motion, Luma = s.Luma, Edges = 0.3, CenterEdges = 0.2 });
            }
        }

        Add(0, 100, () => new Scene(Mix(a, 0.8, la, 0.6, random), 0.9, 0.05));
        Add(100, 300, () => new Scene(Mix(a, 1, null, 0, random), 0.9, 0.8));
        Add(300, 310, () => new Scene(Mix(a, 1, null, 0, random), 0.9, 0.1)); // a death screen: one still sample inside the match
        Add(310, 500, () => new Scene(Mix(a, 1, null, 0, random), 0.9, 0.8));
        Add(500, 520, () => new Scene(Mix(c, 1, null, 0, random), 0.05, 0.5)); // a cut-scene excursion
        Add(520, 600, () => new Scene(Mix(a, 0.8, la, 0.6, random), 0.9, 0.05));
        Add(600, 650, () => new Scene(Mix(b, 0.8, lb, 0.6, random), 0.85, 0.05));
        Add(650, 1150, () => new Scene(Mix(b, 1, null, 0, random), 0.85, 0.85));
        Add(1150, 1200, () => new Scene(Mix(b, 0.8, lb, 0.6, random), 0.1, 0.0, Luma: 0.05));
        Add(1200, 1500, () => new Scene(Mix(a, 1, null, 0, random), 0.9, 0.8));
        return (samples, Mix(b, 1, null, 0, random, 0.05));
    }

    private static readonly VodChapterOptions Options = VodChapterOptions.For(VodEmbeddingKind.Descriptor) with { SameGame = 0.6 };

    // ----- vod-604-game-switch -----

    private static void GameSwitch(Action<bool, string> expect)
    {
        var (samples, teachB) = Vod();
        var spans = VodGameSegmenter.Segment(samples, Options);
        expect(spans.Count == 3, "three games: A, B and A again (the 20 s excursion is not a game)");
        if (spans.Count != 3)
            return;
        expect(samples[spans[1].First].Seconds == 600 && samples[spans[2].First].Seconds == 1200 && spans[0].First == 0 && spans[2].Last == samples.Count - 1,
            "the switches land on the first sample of each new game (600 s and 1200 s)");
        expect(spans[0].Game == 1 && spans[1].Game == 2 && spans[2].Game == 1, "the game that returns keeps its id (1, 2, 1)");
        expect(spans.All(s => s.Name is null && s.Preset is null), "without taught references games stay unnamed");

        var taught = new List<VodGameReference> { new("Arena Shooter", "Arena HUD", TimelineChapterKind.Match, VodEmbeddingKind.Descriptor, teachB) };
        var named = VodGameSegmenter.Segment(samples, Options, taught, VodEmbeddingKind.Descriptor);
        expect(named.Count == 3 && named[1].Name == "Arena Shooter" && named[1].Preset == "Arena HUD" && named[0].Name is null,
            "a taught reference names its game and suggests its Game Preset; other games stay unnamed");
        var otherKind = VodGameSegmenter.Segment(samples, Options, [taught[0] with { Model = VodEmbeddingKind.MobileClip }], VodEmbeddingKind.Descriptor);
        expect(otherKind.All(s => s.Name is null), "a reference of another embedding kind is never compared");

        // One game throughout: one span, however long.
        var random = new Random(7);
        var one = Unit(random);
        var single = Enumerable.Range(0, 60).Select(i => new VodSample(i * 10, Mix(one, 1, null, 0, random))).ToList();
        expect(VodGameSegmenter.Segment(single, Options) is [{ First: 0, Game: 1 } only] && only.Last == 59, "one game throughout is one span");

        // A short switch (under ShortestGame) joins its neighbour.
        var other = Unit(random);
        var blip = Enumerable.Range(0, 60).Select(i => new VodSample(i * 10, Mix(i is >= 20 and < 28 ? other : one, 1, null, 0, random))).ToList();
        expect(VodGameSegmenter.Segment(blip, Options).Count == 1, "an 80 s stretch of another picture (under the 120 s shortest game) is not a game");
        expect(VodGameSegmenter.Segment([], Options).Count == 0, "no samples, no games");

        // The deterministic descriptor separates two games' looks.
        var (frameA, frameA2, frameB) = (Frame(30, 90, 200, 1), Frame(32, 88, 205, 2), Frame(210, 60, 30, 3));
        var (da, da2, db) = (VodFrameAnalyzer.Describe(frameA, W, H), VodFrameAnalyzer.Describe(frameA2, W, H), VodFrameAnalyzer.Describe(frameB, W, H));
        expect(da.Length == 64 && Math.Abs(VodVectors.Cosine(da, da) - 1) < 1e-5, "the descriptor is 64 values of unit length");
        expect(VodVectors.Cosine(da, da2) > 0.9 && VodVectors.Cosine(da, db) < VodVectors.Cosine(da, da2) - 0.3,
            "the descriptor scores two frames of one game's look high and another game's low");
    }

    // ----- Synthetic frames -----

    private const int W = 320, H = 180;

    // A 320 x 180 BGRA frame: a top half of one colour, a bottom half of another (r, g, b swapped), detail stripes in the top band (a HUD)
    // and a centre of random 10 x 10 blocks from `seed` (0: a flat centre).
    private static byte[] Frame(byte r, byte g, byte b, int seed, bool hud = true, double scale = 1)
    {
        var random = new Random(seed);
        var blocks = new byte[(W / 10) * (H / 10)];
        random.NextBytes(blocks);
        var pixels = new byte[W * H * 4];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var p = (y * W + x) * 4;
                var (rr, gg, bb) = y < H / 2 ? (r, g, b) : (b, r, g);
                if (seed != 0 && y is >= 40 and < 140 && x is >= 50 and < 270)
                    rr = gg = bb = blocks[(y / 10) * (W / 10) + x / 10];
                if (hud && y < 25 && x % 6 < 2)
                    rr = gg = bb = 250;
                pixels[p] = (byte)(bb * scale);
                pixels[p + 1] = (byte)(gg * scale);
                pixels[p + 2] = (byte)(rr * scale);
                pixels[p + 3] = 255;
            }
        }

        return pixels;
    }

    // ----- vod-604-match-hysteresis -----

    private static void MatchHysteresis(Action<bool, string> expect)
    {
        // Raw hysteresis: enter needs two samples over 6 s, leave needs 20 s low; a one-sample dip is no exit.
        var o = new VodChapterOptions { ShortestMatch = 30 };
        double[] times = [0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140];
        double[] scores = [0.1, 0.7, 0.8, 0.9, 0.2, 0.9, 0.8, 0.9, 0.3, 0.2, 0.1, 0.9, 0.2, 0.1, 0.1];
        var found = VodMatchDetector.Hysteresis(times, scores, 150, o);
        expect(found is [(10, 80)], "a match enters at the first of two high samples (10 s) and leaves at the first of a 20 s low run (80 s); a one-sample dip (40 s) is no exit");
        expect(VodMatchDetector.Hysteresis(times, scores, 150, o with { ShortestMatch = 90 }).Count == 0, "a match shorter than ShortestMatch is dropped");
        expect(VodMatchDetector.Hysteresis([0, 10, 20], [0.9, 0.9, 0.9], 30, o with { ShortestMatch = 10 }) is [(0, 30)], "a match still open at the end ends with the VOD");
        expect(VodMatchDetector.Hysteresis([0, 10, 20], [0.9, 0.2, 0.9], 30, o with { ShortestMatch = 1 }).Count == 0, "one high sample alone never enters (two are needed)");
        expect(VodMatchDetector.Hysteresis([0, 2, 4, 6, 8], [0.9, 0.9, 0.9, 0.9, 0.9], 10, o with { ShortestMatch = 1 }) is [(0, 10)], "two samples 2 s apart wait for the 6 s hold, then enter at the run's first sample");

        // Zero-shot scores and states from cues alone.
        var match = new VodSample(0, []) { Hud = 0.9, Motion = 0.8, Edges = 0.3, CenterEdges = 0.2, Luma = 0.4 };
        var lobby = match with { Motion = 0.05 };
        var loading = match with { Luma = 0.05, Motion = 0 };
        var board = match with { CenterEdges = 0.6, Motion = 0.1 };
        var cutscene = match with { Hud = 0.05, Motion = 0.9 };
        var (sm, sl, sd, sb, sc) = (VodMatchDetector.HeuristicScore(match), VodMatchDetector.HeuristicScore(lobby), VodMatchDetector.HeuristicScore(loading),
            VodMatchDetector.HeuristicScore(board), VodMatchDetector.HeuristicScore(cutscene));
        expect(sm >= 0.8 && sl < 0.3 && sd < 0.1 && sb < 0.2 && sc < 0.4, "a HUD with motion scores high; a still lobby, a loading screen, a still scoreboard and a HUD-less cut-scene score low");
        expect(VodMatchDetector.StateOf(match, sm) == VodState.Match && VodMatchDetector.StateOf(lobby, sl) == VodState.Lobby
               && VodMatchDetector.StateOf(loading, sd) == VodState.Loading && VodMatchDetector.StateOf(board, sb) == VodState.Scoreboard,
            "the zero-shot states: Match, Lobby, Loading (dark or bare), Scoreboard (a busy, still centre)");
        expect(VodMatchDetector.HeuristicScore(match with { Audio = 1 }) > VodMatchDetector.HeuristicScore(match with { Audio = 0 }) && double.IsNaN(match.Audio),
            "loud sound raises the score; unknown sound (NaN) leaves it to the picture");

        // Both stages over the synthetic VOD.
        var (samples, _) = Vod();
        var chapters = VodChapterizer.Build(samples, 1500, VodEmbeddingKind.Descriptor, Options);
        string Line(TimelineChapter c) => $"{c.Kind} {c.Start:0}-{c.End:0} {c.Name}";
        var lines = chapters.Select(Line).ToList();
        expect(lines.SequenceEqual(
            [
                "Game 0-600 Game 1", "Lobby 0-100 Lobby / Queue", "Match 100-500 Match 1", "Lobby 500-600 Lobby / Queue",
                "Game 600-1200 Game 2", "Lobby 600-650 Lobby / Queue", "Match 650-1150 Match 2", "Lobby 1150-1200 Loading",
                "Game 1200-1500 Game 1", "Match 1200-1500 Match 3",
            ]),
            "the chapters: games, Match 1-3 with their dead air, the death screen inside Match 1 kept, the loading screens named: " + string.Join(" | ", lines));
        expect(chapters.Where(c => c.Kind != TimelineChapterKind.Game).All(c => c.Confidence is > 0.5 and <= 1), "each Match and Lobby chapter carries its confidence");
        var later = VodChapterizer.Build(samples.Select(x => x with { Seconds = x.Seconds + 3 }).ToList(), 1503, VodEmbeddingKind.Descriptor, Options, start: 1);
        expect(later is [{ Kind: TimelineChapterKind.Game, Start: 1 }, { Kind: TimelineChapterKind.Lobby, Start: 1 }, ..], "the first game starts where the scanned clip starts, not at 0");

        // Taught Match / Lobby references sharpen an ambiguous game: still frames that look like the taught match count as play.
        var random = new Random(11);
        var (pm, pl) = (Unit(random), Unit(random));
        var vague = Enumerable.Range(0, 30).Select(i => new VodSample(i * 10, Mix(i < 15 ? pl : pm, 1, null, 0, random)) { Hud = 0.5, Motion = 0.5, Edges = 0.3, CenterEdges = 0.2, Luma = 0.4 }).ToList();
        var plain = VodMatchDetector.Scores(vague, 0, 29);
        var refs = new List<VodGameReference> { new("G", null, TimelineChapterKind.Match, VodEmbeddingKind.Descriptor, pm), new("G", null, TimelineChapterKind.Lobby, VodEmbeddingKind.Descriptor, pl) };
        var sharp = VodMatchDetector.Scores(vague, 0, 29, refs);
        expect(plain.Max() - plain.Min() < 0.05 && sharp.Skip(15).Min() > 0.6 && sharp.Take(15).Max() < 0.4, "taught Match and Lobby frames split a game whose cues alone cannot");

        // The analyzer: a static HUD over a moving centre is play; the same frame three times is still; a dark frame is loading.
        var analyzer = new VodFrameAnalyzer();
        analyzer.Analyze(0, Frame(40, 120, 60, 1), W, H);
        analyzer.Analyze(5, Frame(40, 120, 60, 2), W, H);
        var playing = analyzer.Analyze(10, Frame(40, 120, 60, 3), W, H);
        expect(playing.Hud > 0.5 && playing.Motion > 0.5, $"a static border HUD over a changing centre reads as HUD and motion (hud {playing.Hud:0.00}, motion {playing.Motion:0.00})");
        var still = new VodFrameAnalyzer();
        still.Analyze(0, Frame(40, 120, 60, 4), W, H);
        still.Analyze(5, Frame(40, 120, 60, 4), W, H);
        var menu = still.Analyze(10, Frame(40, 120, 60, 4), W, H);
        expect(menu.Hud > 0.5 && menu.Motion == 0, "the same frame again is a still screen (HUD kept, no motion)");
        var dark = new VodFrameAnalyzer().Analyze(0, Frame(40, 120, 60, 0, hud: false, scale: 0.1), W, H);
        expect(dark.Luma < VodMatchDetector.DarkLuma && dark.Motion == 0 && dark.Hud == 0, "a dark, bare frame reads as a loading screen (low luma, no HUD on a first frame)");
    }

    // ----- vod-604-chapter-model -----

    private static TimelineChapter C(double start, double end, TimelineChapterKind kind, string name) => new(start, end, kind, name);

    private static void ChapterModel(Action<bool, string> expect)
    {
        var cleaned = TimelineChapter.Clean([C(50, 100, TimelineChapterKind.Match, "M"), C(0, 200, TimelineChapterKind.Game, "G"), C(10, 10.5, TimelineChapterKind.Lobby, "short"),
            C(double.NaN, 5, TimelineChapterKind.Lobby, "nan"), C(-5, 50, TimelineChapterKind.Lobby, "L")]);
        expect(cleaned is [{ Kind: TimelineChapterKind.Game, Start: 0 }, { Kind: TimelineChapterKind.Lobby, Start: 0 }, { Name: "M" }],
            "Clean drops non-finite and sub-second chapters, clamps to 0 and sorts (a Game first at the same start)");
        expect(TimelineChapter.Clean([]) is null && TimelineChapter.Clean(null) is null, "no chapters clean to null (omitted from the file)");

        var doc = new TimelineDocument();
        List<TimelineChapter> chapters = [C(0, 600, TimelineChapterKind.Game, "Game 1") with { Game = 1, Preset = "P" }, C(0, 100, TimelineChapterKind.Lobby, "Lobby / Queue") with { State = "Lobby / Queue" },
            C(100, 500, TimelineChapterKind.Match, "Match 1") with { Confidence = 0.9 }];
        var commits = 0;
        doc.Committed += _ => commits++;
        using (var edit = doc.BeginTransaction("Scan"))
        {
            edit.SetChapters(chapters);
            edit.Commit();
        }

        expect(doc.Chapters is { Count: 3 } && doc.Chapters.SequenceEqual(TimelineChapter.Clean(chapters)!) && commits == 1, "SetChapters commits the cleaned chapters as one change");
        var before = doc.Chapters;
        using (var edit = doc.BeginTransaction("Same"))
        {
            edit.SetChapters(chapters);
            edit.Commit();
        }

        expect(ReferenceEquals(doc.Chapters, before) && commits == 1, "identical chapters are a no-op (no commit)");
        using (var edit = doc.BeginTransaction("Abandoned"))
            edit.SetChapters(null);
        expect(ReferenceEquals(doc.Chapters, before), "a transaction not committed rolls the chapters back");

        var clone = doc.Clone();
        expect(clone.Chapters is { } copied && !ReferenceEquals(copied, doc.Chapters) && copied.SequenceEqual(doc.Chapters!), "Clone copies the chapter list (the undo snapshot keeps them)");

        var node = ProjectStore.TimelineNode(doc)!;
        var json = node.ToJsonString();
        var saved = json.Contains("\"chapters\":[", StringComparison.Ordinal) && json.Contains("\"kind\":\"Match\"", StringComparison.Ordinal) && json.Contains("\"preset\":\"P\"", StringComparison.Ordinal)
               && !json.Contains("\"duration\"", StringComparison.OrdinalIgnoreCase);
        expect(saved, "chapters are saved by kind name, with their optional fields, and no derived Duration" + (saved ? "" : ": " + json));
        var back = JsonSerializer.Deserialize<TimelineDocument>(json, ProjectStore.JsonOptions);
        expect(back?.Chapters is { } loaded && loaded.SequenceEqual(doc.Chapters!), "chapters round-trip through the project's JSON");
        expect(ProjectStore.TimelineNode(new TimelineDocument())!.ToJsonString() is var empty && !empty.Contains("chapters", StringComparison.OrdinalIgnoreCase),
            "a Sequence without chapters writes none (older files and HandPeg versions are unchanged)");
        expect(chapters[2].Holds(100) && !chapters[2].Holds(500) && chapters[2].Duration == 400, "a chapter holds [Start, End)");
    }

    // ----- vod-604-actions -----

    private static TimelineClip Vod(string path, double start, double end, double offset = 0)
    {
        var clip = DogfoodTests.FileClip(path, start, end, offset);
        (clip.SourceDuration, clip.AudioStreamIndex) = (4000, 0);
        return clip;
    }

    private static TimelineDocument Strip(out TimelineTrackModel video)
    {
        var doc = new TimelineDocument { FrameRate = FrameRate.Fps30 };
        using var edit = doc.BeginTransaction("Set up");
        video = edit.InsertTrack(0, TimelineTrackKind.Video);
        var music = edit.InsertTrack(1, TimelineTrackKind.Audio);
        edit.PlaceClip(video, Vod("D:/vod/night.mkv", 0, 300), allowCrossfadeOverlap: false);
        edit.PlaceClip(music, new TimelineClip { ContentKind = LayerKind.Audio, SourcePath = "D:/vod/music.flac", Start = 0, End = 300, SourceDuration = 4000, AudioStreamIndex = 0 },
            allowCrossfadeOverlap: false);
        edit.SetChapters([C(0, 300, TimelineChapterKind.Game, "Game 1"), C(0, 50, TimelineChapterKind.Lobby, "Lobby / Queue"), C(50, 150, TimelineChapterKind.Match, "Match 1"),
            C(150, 200, TimelineChapterKind.Lobby, "Loading"), C(200, 300, TimelineChapterKind.Match, "Match 2")]);
        edit.Commit();
        return doc;
    }

    private static void Actions(Action<bool, string> expect)
    {
        var doc = Strip(out var video);
        var extracted = VodChapterActions.Extract(doc, 50, 150);
        var clip = extracted.Tracks.First(t => t.Kind == TimelineTrackKind.Video).Clips;
        expect(clip is [{ Start: 0, End: 100, MediaOffset: 50 }] && extracted.Tracks.First(t => t.Kind == TimelineTrackKind.Audio).Clips is [{ Start: 0, End: 100, MediaOffset: 50 }],
            "Extract Match keeps only the match on every track, moved to 0 with its in-point at the match (50 s)");
        expect(extracted.Chapters is [{ Kind: TimelineChapterKind.Game, Start: 0, End: 100 }, { Kind: TimelineChapterKind.Match, Start: 0, End: 100, Name: "Match 1" }],
            "the extracted Sequence keeps the chapters inside the match, rebased to 0");
        expect(video.Clips is [{ Start: 0, End: 300 }] && doc.Chapters!.Count == 5, "the source Sequence is untouched");

        using (var edit = doc.BeginTransaction("Strip Dead Air"))
        {
            var removed = VodChapterActions.StripDeadAir(edit, doc);
            edit.Commit();
            expect(removed == 100, "Strip Dead Air removes both lobbies (100 s)");
        }

        expect(Math.Abs(doc.TotalDuration - 200) < 1e-6 && video.Clips.Count == 2 && video.Clips[0] is { Start: 0, End: 100, MediaOffset: 50 } && video.Clips[1] is { Start: 100, End: 200, MediaOffset: 200 },
            "the lobbies are rippled out on every track: Match 1 then Match 2, abutting, with their own in-points");
        expect(doc.Chapters is [{ Kind: TimelineChapterKind.Game, Start: 0, End: 200 }, { Name: "Match 1", Start: 0, End: 100 }, { Name: "Match 2", Start: 100, End: 200 }],
            "the chapters follow the ripple: no lobby left, the matches where the picture now is");

        List<TimelineChapter> band = [C(0, 300, TimelineChapterKind.Game, "G"), C(0, 50, TimelineChapterKind.Lobby, "L"), C(50, 150, TimelineChapterKind.Match, "M")];
        var moved = VodChapterActions.MoveBoundary(band, 50, 70);
        expect(moved[1] is { End: 70, Confidence: 1 } && moved[2] is { Start: 70, Confidence: 1 } && moved[0] == band[0], "dragging a shared edge moves both chapters and marks them the user's; the Game stays");
        expect(VodChapterActions.MoveBoundary(band, 50, 500)[2].Start == 149 && VodChapterActions.MoveBoundary(band, 50, -20)[1].End == 1, "an edge stops a second short of the next one");
        expect(VodChapterActions.Cut(band, 0, 50) is [{ Kind: TimelineChapterKind.Game, Start: 0, End: 250 }, { Kind: TimelineChapterKind.Match, Start: 0, End: 100 }], "Cut drops what was removed and moves the rest back");
        expect(VodChapterActions.Rebase(band, 100, 400) is [{ Kind: TimelineChapterKind.Game, Start: 0, End: 200 }, { Kind: TimelineChapterKind.Match, Start: 0, End: 50 }], "Rebase clips to the range and moves it to 0");

        var dir = Path.Combine("D:", "Exports");
        expect(VodChapterActions.MatchDestination(Path.Combine(dir, "Night.mp4"), "Match 2", 2) == Path.Combine(dir, "Night - Match 2.mp4")
               && VodChapterActions.MatchDestination(Path.Combine(dir, "Night.mkv"), "Ma:tch", 1) == Path.Combine(dir, "Night - Ma_tch.mkv")
               && VodChapterActions.MatchDestination("", "", 3).EndsWith("Match 3.mp4", StringComparison.Ordinal),
            "Batch Queue gives each match its own file beside the export (names made file-safe; Videos without one)");

        // Batch output path deduplication: duplicate, case-colliding, and post-sanitization colliding match names never overwrite earlier exports.
        var dupMatches = new List<TimelineChapter>
        {
            C(0, 50, TimelineChapterKind.Match, "Match"),
            C(50, 100, TimelineChapterKind.Match, "Match"),
            C(100, 150, TimelineChapterKind.Match, "match"),
            C(150, 200, TimelineChapterKind.Match, "Match (2)"),
            C(200, 250, TimelineChapterKind.Match, "Match: A"),
            C(250, 300, TimelineChapterKind.Match, "Match? A"),
        };
        var deduped = VodChapterActions.MatchDestinations(Path.Combine(dir, "Night.mp4"), dupMatches);
        var distinct = new HashSet<string>(deduped, StringComparer.OrdinalIgnoreCase);
        expect(deduped.Count == 6 && distinct.Count == 6
               && deduped[0] == Path.Combine(dir, "Night - Match.mp4")
               && deduped[1] == Path.Combine(dir, "Night - Match (2).mp4")
               && deduped[2] == Path.Combine(dir, "Night - match (3).mp4")
               && deduped[3] == Path.Combine(dir, "Night - Match (2) (2).mp4")
               && deduped[4] == Path.Combine(dir, "Night - Match_ A.mp4")
               && deduped[5] == Path.Combine(dir, "Night - Match_ A (2).mp4"),
            "MatchDestinations deduplicates duplicate, case-colliding, and sanitization-colliding batch output paths");

        // Standalone Subtitle / Caption track clipping & rebasing in Extract and StripDeadAir.
        var subDoc = Strip(out _);
        using (var edit = subDoc.BeginTransaction("Add standalone subtitles"))
        {
            var subs = edit.InsertTrack(subDoc.Tracks.Count, TimelineTrackKind.Subtitle, "Captions");
            edit.PlaceClip(subs, new TimelineClip { ContentKind = LayerKind.Captions, Start = 10, End = 40 }, allowCrossfadeOverlap: false);
            edit.PlaceClip(subs, new TimelineClip { ContentKind = LayerKind.Captions, Start = 40, End = 60 }, allowCrossfadeOverlap: false);
            edit.PlaceClip(subs, new TimelineClip { ContentKind = LayerKind.Captions, Start = 70, End = 90 }, allowCrossfadeOverlap: false);
            edit.PlaceClip(subs, new TimelineClip { ContentKind = LayerKind.Captions, Start = 140, End = 170 }, allowCrossfadeOverlap: false);
            edit.PlaceClip(subs, new TimelineClip { ContentKind = LayerKind.Captions, Start = 210, End = 230 }, allowCrossfadeOverlap: false);
            edit.PlaceClip(subs, new TimelineClip { ContentKind = LayerKind.Captions, Start = 310, End = 330 }, allowCrossfadeOverlap: false);
            edit.Commit();
        }

        var extractedSubs = VodChapterActions.Extract(subDoc, 50, 150).Tracks.First(t => t.Kind == TimelineTrackKind.Subtitle).Clips;
        expect(extractedSubs.Count == 3
               && Math.Abs(extractedSubs[0].Start - 0) < 1e-6 && Math.Abs(extractedSubs[0].End - 10) < 1e-6
               && Math.Abs(extractedSubs[1].Start - 20) < 1e-6 && Math.Abs(extractedSubs[1].End - 40) < 1e-6
               && Math.Abs(extractedSubs[2].Start - 90) < 1e-6 && Math.Abs(extractedSubs[2].End - 100) < 1e-6,
            "Extract Match clips and rebases standalone subtitle/caption clips inside the match range instead of skipping them");

        using (var edit = subDoc.BeginTransaction("Strip Dead Air with subtitles"))
        {
            VodChapterActions.StripDeadAir(edit, subDoc);
            edit.Commit();
        }

        var strippedSubs = subDoc.Tracks.First(t => t.Kind == TimelineTrackKind.Subtitle).Clips;
        expect(strippedSubs.Count == 5
               && Math.Abs(strippedSubs[0].Start - 0) < 1e-6 && Math.Abs(strippedSubs[0].End - 10) < 1e-6
               && Math.Abs(strippedSubs[1].Start - 20) < 1e-6 && Math.Abs(strippedSubs[1].End - 40) < 1e-6
               && Math.Abs(strippedSubs[2].Start - 90) < 1e-6 && Math.Abs(strippedSubs[2].End - 100) < 1e-6
               && Math.Abs(strippedSubs[3].Start - 110) < 1e-6 && Math.Abs(strippedSubs[3].End - 130) < 1e-6
               && Math.Abs(strippedSubs[4].Start - 210) < 1e-6 && Math.Abs(strippedSubs[4].End - 230) < 1e-6,
            "Strip Dead Air clips and ripples standalone subtitle/caption clips in lockstep with video and audio");
        var batch = Strip(out _);
        expect(VodChapterActions.Matches(batch) is [{ Name: "Match 1" }, { Name: "Match 2" }] && VodChapterActions.At(batch, 160, TimelineChapterKind.Lobby)?.Name == "Loading",
            "the matches in time order, and the chapter at a time");
        var jobs = VodChapterActions.Matches(batch).Select(m => VodChapterActions.Extract(batch, m.Start, m.End)).ToList();
        expect(jobs.Count == 2 && jobs.All(j => Math.Abs(j.TotalDuration - 100) < 1e-6) && jobs[1].Tracks[0].Clips[0].MediaOffset == 200, "Batch Queue makes one 100 s Sequence per match");

        // The scan's source: the picture clip at the time (else the longest), its media range and Sequence mapping.
        var scanned = VodChapterController.PickClip(batch, 10);
        var source = scanned is null ? null : VodChapterController.SourceOf(scanned);
        expect(source is { Path: "D:/vod/night.mkv", MediaFrom: 0, MediaTo: 300, SequenceStart: 0, AudioTrack: 0 } && source.ToSequence(120) == 120,
            "Scan VOD Chapters scans the picture clip under the time over its in/out range");
        expect(VodChapterController.PickClip(new TimelineDocument(), 0) is null, "nothing to scan on an empty Sequence");
        var shifted = new VodScanSource("x", 100, 400, 10, 2);
        expect(shifted.ToSequence(200) == 60 && shifted.SequenceEnd == 160, "media time maps through the clip's start, in-point and speed");
        expect(VodChapterScanner.Spacing(60) == 2 && VodChapterScanner.Spacing(3600) == 5 && VodChapterScanner.Spacing(36000) == 15, "one sample every 2-15 s (at most 720 per scan)");
        var times = VodChapterScanner.SampleTimes([0, 1, 2, 3, 4, 5, 6, 30, 31], 0, 40);
        expect(times.SequenceEqual([0.0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 30, 32, 34, 36, 38]),
            "samples are indexed keyframes at least the spacing apart, a gap in the index filled at the spacing: " + string.Join(",", times));
        expect(VodChapterScanner.SampleTimes(null, 0, 10).SequenceEqual([0.0, 2, 4, 6, 8]), "without an index the samples are a uniform grid");
    }

    // ----- vod-604-embed-contract -----

    private static void EmbedContract(Action<bool, string> expect)
    {
        var model = AiModels.Of(AiModelId.MobileClip);
        expect(model is { Use: AiModelUse.SceneEmbedding, Workload: AiWorkload.Vision, Files: [{ Pinned: true, Bytes: 11846843 }] }
               && model.Files[0].Url!.Contains("/resolve/757d59c9c6870a76a4b0306f05f5061bca15c39f/", StringComparison.Ordinal),
            "MobileCLIP-S0's quantized image encoder is pinned (https, SHA-256, size) at a fixed revision");
        expect((int)AiJobKind.VodEmbed == 30 && (int)AiModelId.MobileClip == 7 && AiJobKind.VodEmbed != HandPegApp.Compositor.StudioKeyerPass.MatteRefineJobKind
               && (int)AiModelId.MobileClip != (int)HandPegApp.Models.DemucsWireProtocol.ModelId,
            "VodEmbed and MobileCLIP take free slots (the keyer's 12-13, Demucs' 20-21 and model 6 stay theirs)");
        expect(VodEmbedding.Fits(8, 320, 180) && !VodEmbedding.Fits(9, 320, 180) && !VodEmbedding.Fits(8, 1920, 1080) && !VodEmbedding.Fits(0, 320, 180),
            "eight 320 x 180 frames fit one job; more, or larger, do not");
        expect(VodChapterScanner.FramesPerJob(320, 180) == 8
               && VodChapterScanner.FramesPerJob(427, 180) == 6 && VodEmbedding.Fits(VodChapterScanner.FramesPerJob(427, 180), 427, 180)
               && VodChapterScanner.FramesPerJob(640, 180) == 4 && VodEmbedding.Fits(VodChapterScanner.FramesPerJob(640, 180), 640, 180)
               && VodChapterScanner.FramesPerJob(1920, 1080) == 1,
            "FramesPerJob dynamically clamps ultrawide 180p MobileCLIP batches to fit the 2 MiB payload window");

        // Normalized 0..1 WaveformData.Range loudness sampling past t = 1 s (and empty 0-duration guard).
        var pairCount = 60 * 80; // 60 s at 80 pairs/s
        var lows = new float[pairCount];
        var highs = new float[pairCount];
        for (var i = 0; i < pairCount; i++)
        {
            var amp = i < pairCount / 2 ? 0.05f : 0.95f;
            (lows[i], highs[i]) = (-amp, amp);
        }

        var peaks = new WaveformData(lows, highs, System.Windows.Media.Brushes.Gray, 80);
        var levels = VodChapterScanner.NormalizeLoudness(peaks, [5, 15, 25, 35, 45, 55], halfWindowSeconds: 1);
        var emptyLevels = VodChapterScanner.NormalizeLoudness(new WaveformData([], [], System.Windows.Media.Brushes.Gray, 80), [5, 15], halfWindowSeconds: 1);
        expect(levels.Take(3).All(v => v < 0.1) && levels.Skip(3).All(v => v > 0.9) && emptyLevels.All(double.IsNaN),
            "NormalizeLoudness samples WaveformData.Range with normalized 0..1 fractions (time / duration) and guards 0-duration waveforms");

        // ChapterBand hit-testing: never swallows clicks on Track 1's top 18 DIP when no chapters exist, over empty band space, or over pill bodies.
        var surface = new UnifiedTimelineControl();
        surface.Measure(new System.Windows.Size(800, 200));
        surface.Arrange(new System.Windows.Rect(0, 0, 800, 200));
        surface.SetView(0, surface.TimeAreaWidth / 2, surface.TimeAreaWidth / 2);
        var h0 = surface.HeaderWidth;
        var emptyBandHit = surface.HitTestsChapterBand(new System.Windows.Point(h0 + 100, 10));
        var emptyPillHit = surface.HitTestChapterPill(new System.Windows.Point(h0 + 100, 10));
        surface.Chapters = [C(0, 200, TimelineChapterKind.Game, "Game 1"), C(0, 50, TimelineChapterKind.Lobby, "Lobby"), C(50, 150, TimelineChapterKind.Match, "Match 1")];
        var pillBodyBand = surface.HitTestsChapterBand(new System.Windows.Point(h0 + 100 * 2, 10));
        var pillBodyHit = surface.HitTestChapterPill(new System.Windows.Point(h0 + 100 * 2, 10));
        var seamEdgeBand = surface.HitTestsChapterBand(new System.Windows.Point(h0 + 50 * 2, 10));
        var gameStripHit = surface.HitTestChapterPill(new System.Windows.Point(h0 + 175 * 2, 1));
        var belowGameOnlyPill = surface.HitTestChapterPill(new System.Windows.Point(h0 + 175 * 2, 10));
        var belowGameOnlyBand = surface.HitTestsChapterBand(new System.Windows.Point(h0 + 175 * 2, 10));
        var headerBand = surface.HitTestsChapterBand(new System.Windows.Point(10, 10));
        var pastEndPill = surface.HitTestChapterPill(new System.Windows.Point(h0 + 250 * 2, 10));
        expect(!emptyBandHit && emptyPillHit is null && !pillBodyBand && pillBodyHit?.Name == "Match 1" && seamEdgeBand
               && gameStripHit?.Kind == TimelineChapterKind.Game && belowGameOnlyPill is null && !belowGameOnlyBand
               && !headerBand && pastEndPill is null,
            "ChapterBand only intercepts Match/Lobby boundary edges for left-drag and exact rendered pills for right-click, never swallowing Track 1 top 18 DIP clicks");

        // Preprocessing: 320 x 180 left blue | right red; the 256 crop's left edge is blue, its right red, its centre the boundary; RGB order.
        var pixels = new byte[320 * 180 * 4];
        for (var i = 0; i < 320 * 180; i++)
        {
            var right = i % 320 >= 160;
            (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = right ? ((byte)0, (byte)0, (byte)255, (byte)255) : ((byte)255, (byte)0, (byte)0, (byte)255);
        }

        var chw = new float[VodEmbedding.FrameFloats];
        VodEmbedding.Preprocess(pixels, 320, 180, chw);
        const int Plane = VodEmbedding.Side * VodEmbedding.Side;
        float At(int c, int x, int y) => chw[c * Plane + y * VodEmbedding.Side + x];
        var cropped = At(2, 0, 128) == 1 && At(0, 0, 128) == 0 && At(0, 255, 128) == 1 && At(2, 255, 128) == 0 && At(0, 126, 128) < 0.5f && At(0, 130, 128) > 0.5f;
        expect(cropped, "preprocessing: shortest edge 256, centre crop, planar RGB in 0-1 (blue left, red right, the seam centred)"
            + (cropped ? "" : $": b0 {At(2, 0, 128)} r0 {At(0, 0, 128)} r255 {At(0, 255, 128)} b255 {At(2, 255, 128)} r126 {At(0, 126, 128)} r130 {At(0, 130, 128)}"));
        var v = new float[] { 3, 4 };
        VodEmbedding.Normalize(v);
        expect(Math.Abs(v[0] - 0.6f) < 1e-6 && Math.Abs(v[1] - 0.8f) < 1e-6, "embeddings come back L2-normalized");

        var handler = SourceProbe.Repo("tools", "AiWorker", "VodChapterHandler.cs");
        expect(handler.Contains("[AiJobKind.VodEmbed]", StringComparison.Ordinal) && handler.Contains("AiJobStatus.ModelMissing", StringComparison.Ordinal)
               && handler.Contains("VodEmbedding.Preprocess(", StringComparison.Ordinal) && handler.Contains("VodEmbedding.Normalize(", StringComparison.Ordinal),
            "the worker's VodChapterHandler owns VodEmbed, answers ModelMissing without the model, and shares the editor's preprocessing");
        var service = SourceProbe.Repo("tools", "AiWorker", "AiWorkerService.cs");
        expect(service.Contains("AiJobKind.VoiceStart or AiJobKind.VodEmbed => 120_000", StringComparison.Ordinal), "a VOD batch (its first loads the model) gets the two-minute budget");
        var host = SourceProbe.Src("Compositor", "AiBridge", "AiWorkerHost.cs");
        expect(host.Contains("model is AiModelId.Whisper or AiModelId.MobileClip ? AiRouteClass.Background", StringComparison.Ordinal) && host.Contains("AiModelId.MobileClip => 256 * Megabyte", StringComparison.Ordinal),
            "the host routes MobileCLIP jobs as background work with a 256 MB fit");

        var scanner = SourceProbe.Src("Services", "VodChapterScanner.cs");
        expect(scanner.Contains("MfPoster.DecodeAsync(", StringComparison.Ordinal) && scanner.Contains("NativeKeyFrames.Read(", StringComparison.Ordinal)
               && scanner.Contains("_environment.IsPlaying()", StringComparison.Ordinal) && scanner.Contains("AiDownloads.RunInstallingAsync(", StringComparison.Ordinal)
               && scanner.Contains("Waveforms.PeaksOfAsync(", StringComparison.Ordinal) && !scanner.Contains("Process.Start", StringComparison.Ordinal),
            "the scan reads indexed keyframes through Media Foundation, pauses like the idle indexer, installs the model on first use and reads sound peaks natively (no FFmpeg)");
        var controller = SourceProbe.Src("Shell", "VodChapterController.cs");
        expect(controller.Contains("Task.Run(() => new VodChapterScanner().ScanAsync(", StringComparison.Ordinal) && controller.Contains("ReferenceEquals(document, Document)", StringComparison.Ordinal)
               && controller.Contains("ViewModel.Edit(label, edit => edit.SetChapters(chapters))", StringComparison.Ordinal)
               && controller.Contains("VodChapterActions.MatchDestinations(", StringComparison.Ordinal),
            "the scan runs off the UI thread, is dropped if the project changed meanwhile, lands as one Undo step, and QueueAll deduplicates paths");
        var timeline = SourceProbe.Src("MainWindow.UnifiedTimeline.cs");
        expect(timeline.Contains("VodChapters().AddMenu(request.Menu, request.Seconds);", StringComparison.Ordinal) && timeline.Contains("VodChapters().Sync();", StringComparison.Ordinal),
            "every timeline menu but a header's carries VOD Chapters, and each row rebuild shows the Sequence's chapters");
        var render = SourceProbe.Src("Controls", "UnifiedTimelineControl.Render.cs");
        expect(render.Contains("RedrawChapterBand();", StringComparison.Ordinal), "the chapter band redraws with the timeline (pans, zooms)");
        var bandLabels = new[] { "Scan VOD Chapters", "Extract Match to Tab", "Strip Dead Air", "Queue All Matches", "Teach Match Frame", "Teach Lobby Frame", "Clear Chapters" };
        expect(bandLabels.All(l => controller.Contains("\"" + l + "\"", StringComparison.Ordinal) && l.Split(' ').Length <= 4), "the menu's labels are four words or fewer");

        // v6.1.0: tracked top-bar progress + 1-click Cancel for VOD Chapter Scan and AI downloads, plus VodChapterHandler adapter/IO safety.
        using (var cts = new CancellationTokenSource())
        using (var tracked = WorkScheduler.Track(new WorkSpec("Scanning VOD chapters", WorkLane.Interactive) { Key = "vod-golden-test" }, cts))
        {
            tracked.Report(0.45, "vod.mp4 (45%)");
            var live = WorkScheduler.SnapshotLiveForTests();
            var found = live.FirstOrDefault(i => i.Key == "vod-golden-test");
            found?.Cancel();
            var cancelled = cts.IsCancellationRequested;
            tracked.Complete(WorkState.Cancelled, "Cancelled");
            var cleared = !WorkScheduler.SnapshotLiveForTests().Any(i => i.Key == "vod-golden-test");
            expect(found is { CanCancel: true, Lane: WorkLane.Interactive } && cancelled && cleared,
                "WorkScheduler.Track registers live cancellable AI tasks, propagates 1-click Cancel to the CTS, and cleans up on completion");
        }

        var downloads = SourceProbe.Src("Compositor", "AiBridge", "AiDownloads.cs");
        expect(controller.Contains("WorkScheduler.Track(new WorkSpec(\"Scanning VOD chapters\", WorkLane.Interactive)", StringComparison.Ordinal)
               && scanner.Contains("AiDownloads.RunInstallingAsync(AiWorkerHost.Shared, AiModelId.MobileClip, job, Within, cancel)", StringComparison.Ordinal)
               && downloads.Contains("WorkScheduler.Track(new WorkSpec($\"Downloading {label}\", WorkLane.Interactive)", StringComparison.Ordinal)
               && handler.Contains("session.Inputs.Count == 0", StringComparison.Ordinal)
               && !handler.Contains("Math.Max(args.AdapterIndex, 0)", StringComparison.Ordinal),
            "VOD scan and AI downloads publish cancellable top-bar progress, cancel cleanly, and VodChapterHandler guards empty IO and LUID adapter lookup");
    }
}
