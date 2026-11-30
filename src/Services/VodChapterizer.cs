using HandPegApp.Models.Timeline;

namespace HandPegApp.Services;

// ----- Pass 6.0.4: AI VOD Match & Game Chapterizer (the pure two-stage model) -----
//
// A scan samples a VOD's indexed keyframes (one every 2-15 s at 320 x 180, VodChapterScanner) into VodSamples: an embedding (MobileCLIP-S0
// from the AI worker, else the deterministic VodFrameAnalyzer.Describe descriptor) and game-agnostic cues (static border HUD persistence,
// central motion, edge density, luma, audio loudness).
//   Stage 1 (VodGameSegmenter): embedding prototypes per game; a switch is a run of samples, coherent among themselves, that matches no
//   prototype of the current game for SwitchSeconds. Segments whose prototypes meet again share a game id, and taught references name
//   them and suggest their Game Preset.
//   Stage 2 (VodMatchDetector): a zero-shot state score per sample (HUD x motion, loading and scoreboard penalties, audio), refined by a
//   2-means split of the game's own embeddings and by taught Match / Lobby references, then hysteresis (enter high for EnterSeconds,
//   leave low for ExitSeconds) so a death screen or kill-cam never ends a match.
// Everything here is pure and deterministic: the goldens drive it with synthetic samples.

/// <summary>Which embedding a scan's samples carry (references only compare with their own kind).</summary>
public enum VodEmbeddingKind
{
    /// <summary>VodFrameAnalyzer.Describe: 64 values of colour layout and edge energy (no model needed).</summary>
    Descriptor,

    /// <summary>MobileCLIP-S0 image embeddings (512, from the AI worker's VodEmbed job).</summary>
    MobileClip,
}

/// <summary>A non-match screen's kind (a Lobby chapter's State).</summary>
public enum VodState
{
    Match,
    Lobby,
    Loading,
    Scoreboard,
}

/// <summary>One scanned keyframe: its time (Sequence seconds), unit embedding and cues (0-1; Audio NaN when unknown).</summary>
public sealed record VodSample(double Seconds, float[] Embedding)
{
    /// <summary>Static high-contrast detail along the borders, kept from the previous samples (a HUD).</summary>
    public double Hud { get; init; }

    /// <summary>Change of the central picture since the previous sample.</summary>
    public double Motion { get; init; }

    /// <summary>Share of the picture with strong edges, and of its centre.</summary>
    public double Edges { get; init; }

    public double CenterEdges { get; init; }

    /// <summary>Mean luma.</summary>
    public double Luma { get; init; } = 0.5;

    /// <summary>Loudness relative to the VOD (0 quiet - 1 loud); NaN when the sound is not known.</summary>
    public double Audio { get; init; } = double.NaN;
}

/// <summary>A taught frame ("Teach This Game"): its game, preset, whether it shows a match or a lobby, and its embedding.</summary>
public sealed record VodGameReference(string Game, string? Preset, TimelineChapterKind Kind, VodEmbeddingKind Model, float[] Embedding);

/// <summary>One game's stretch (Stage 1): sample indices [First, Last], its game id (1-based) and its prototypes.</summary>
public sealed record VodGameSpan(int First, int Last, int Game, IReadOnlyList<float[]> Prototypes)
{
    public string? Name { get; init; }

    public string? Preset { get; init; }
}

/// <summary>The scan's tuning. <see cref="For"/> gives the defaults per embedding kind.</summary>
public sealed record VodChapterOptions
{
    /// <summary>Similarity at or above which a sample belongs to the current game; at or above SameScene it refines a prototype.</summary>
    public double SameGame { get; init; } = 0.62;

    public double SameScene { get; init; } = 0.9;

    /// <summary>How long (and how many samples) an unmatched, coherent run must last to be a game switch.</summary>
    public double SwitchSeconds { get; init; } = 45;

    public int SwitchSamples { get; init; } = 3;

    /// <summary>A game shorter than this joins its neighbour.</summary>
    public double ShortestGame { get; init; } = 120;

    public int MostPrototypes { get; init; } = 8;

    /// <summary>Hysteresis: enter a match at Enter or above for EnterSeconds (and EnterSamples), leave at Exit or below for ExitSeconds.</summary>
    public double Enter { get; init; } = 0.6;

    public double Exit { get; init; } = 0.4;

    public double EnterSeconds { get; init; } = 6;

    public int EnterSamples { get; init; } = 2;

    public double ExitSeconds { get; init; } = 20;

    public int ExitSamples { get; init; } = 2;

    /// <summary>A match shorter than this is dropped (it joins the dead air around it).</summary>
    public double ShortestMatch { get; init; } = 45;

    /// <summary>A taught reference names a game at this similarity or above.</summary>
    public double ReferenceMatch { get; init; } = 0.75;

    /// <summary>The defaults for <paramref name="kind"/>: CLIP space separates games less sharply than the descriptor's colour layout.</summary>
    public static VodChapterOptions For(VodEmbeddingKind kind) => kind == VodEmbeddingKind.MobileClip
        ? new VodChapterOptions { SameGame = 0.62, SameScene = 0.9, ReferenceMatch = 0.75 }
        : new VodChapterOptions { SameGame = 0.55, SameScene = 0.92, ReferenceMatch = 0.8 };
}

/// <summary>Vector helpers over unit embeddings.</summary>
public static class VodVectors
{
    /// <summary>Cosine similarity (the dot product of unit vectors; 0 for mismatched or empty ones).</summary>
    public static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length == 0 || a.Length != b.Length)
            return 0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            na += (double)a[i] * a[i];
            nb += (double)b[i] * b[i];
        }

        return na > 1e-20 && nb > 1e-20 ? dot / Math.Sqrt(na * nb) : 0;
    }

    /// <summary>The unit mean of <paramref name="vectors"/> (empty for none).</summary>
    public static float[] Mean(IEnumerable<float[]> vectors)
    {
        float[]? sum = null;
        foreach (var v in vectors)
        {
            sum ??= new float[v.Length];
            if (v.Length != sum.Length)
                continue;
            for (var i = 0; i < v.Length; i++)
                sum[i] += v[i];
        }

        if (sum is null)
            return [];
        Compositor.AiBridge.VodEmbedding.Normalize(sum);
        return sum;
    }

    /// <summary>The best similarity of <paramref name="v"/> to any of <paramref name="set"/> (-1 for an empty set).</summary>
    public static double Best(ReadOnlySpan<float> v, IReadOnlyList<float[]> set)
    {
        var best = -1.0;
        foreach (var p in set)
            best = Math.Max(best, Cosine(v, p));
        return best;
    }
}

// ----- Stage 1: game detection and switch segmentation -----

/// <summary>Splits a VOD's samples into games by embedding prototypes (see the file header).</summary>
public static class VodGameSegmenter
{
    private sealed class Run(int first)
    {
        public int First { get; } = first;
        public int Last { get; set; } = first;
        public List<float[]> Prototypes { get; } = [];
        public List<int> Weights { get; } = [];

        public void Absorb(float[] e, VodChapterOptions o)
        {
            var (best, at) = (-1.0, -1);
            for (var i = 0; i < Prototypes.Count; i++)
            {
                var s = VodVectors.Cosine(e, Prototypes[i]);
                if (s > best)
                    (best, at) = (s, i);
            }

            if (at >= 0 && (best >= o.SameScene || Prototypes.Count >= o.MostPrototypes))
            {
                // A running mean, renormalized: the prototype follows slow drift (time of day, map changes).
                var p = Prototypes[at];
                var w = Weights[at];
                for (var i = 0; i < p.Length && i < e.Length; i++)
                    p[i] = (p[i] * w + e[i]) / (w + 1);
                Compositor.AiBridge.VodEmbedding.Normalize(p);
                Weights[at] = Math.Min(w + 1, 64);
                return;
            }

            Prototypes.Add((float[])e.Clone());
            Weights.Add(1);
        }
    }

    /// <summary>The games of <paramref name="samples"/> in time order; one span for fewer than two samples' worth of switch.</summary>
    public static List<VodGameSpan> Segment(IReadOnlyList<VodSample> samples, VodChapterOptions options, IReadOnlyList<VodGameReference>? references = null,
        VodEmbeddingKind kind = VodEmbeddingKind.Descriptor)
    {
        var spans = new List<VodGameSpan>();
        if (samples.Count == 0)
            return spans;

        var segments = new List<Run>();
        var current = new Run(0);
        current.Absorb(samples[0].Embedding, options);
        var pending = new List<int>();
        for (var i = 1; i < samples.Count; i++)
        {
            var e = samples[i].Embedding;
            if (VodVectors.Best(e, current.Prototypes) >= options.SameGame)
            {
                // A brief excursion that came back (a cut-scene, an alt-tab) belongs to this game's time, not to its prototypes.
                pending.Clear();
                current.Absorb(e, options);
                current.Last = i;
                continue;
            }

            pending.Add(i);

            // The run must agree with itself: transitional frames (fades, menus of a launcher) slide out from its front.
            while (pending.Count > 1 && !Coherent(samples, pending, options))
            {
                current.Last = pending[0];
                pending.RemoveAt(0);
            }

            if (pending.Count >= options.SwitchSamples && samples[pending[^1]].Seconds - samples[pending[0]].Seconds >= options.SwitchSeconds - 1e-9)
            {
                current.Last = pending[0] - 1;
                segments.Add(current);
                current = new Run(pending[0]);
                foreach (var held in pending)
                    current.Absorb(samples[held].Embedding, options);
                current.Last = pending[^1];
                pending.Clear();
            }
        }

        current.Last = samples.Count - 1;
        segments.Add(current);

        // Game ids: a segment whose prototypes meet an earlier game's is that game again.
        var games = new List<List<float[]>>();
        var ids = new int[segments.Count];
        for (var s = 0; s < segments.Count; s++)
        {
            var id = -1;
            for (var g = 0; g < games.Count && id < 0; g++)
            {
                if (segments[s].Prototypes.Any(p => VodVectors.Best(p, games[g]) >= options.SameGame))
                    id = g;
            }

            if (id < 0)
            {
                games.Add([]);
                id = games.Count - 1;
            }

            games[id].AddRange(segments[s].Prototypes);
            ids[s] = id + 1;
        }

        // Adjacent segments of one game merge; a game shorter than ShortestGame joins the neighbour it resembles most.
        var merged = new List<(int First, int Last, int Game)>();
        for (var s = 0; s < segments.Count; s++)
        {
            if (merged.Count > 0 && merged[^1].Game == ids[s])
                merged[^1] = (merged[^1].First, segments[s].Last, ids[s]);
            else
                merged.Add((segments[s].First, segments[s].Last, ids[s]));
        }

        double Length(int first, int last) => (last + 1 < samples.Count ? samples[last + 1].Seconds : samples[last].Seconds) - samples[first].Seconds;
        for (var changed = true; changed && merged.Count > 1;)
        {
            changed = false;
            for (var m = 0; m < merged.Count; m++)
            {
                if (Length(merged[m].First, merged[m].Last) >= options.ShortestGame)
                    continue;
                var into = m == 0 ? 1 : m == merged.Count - 1 ? m - 1
                    : Affinity(samples, merged[m], merged[m - 1]) >= Affinity(samples, merged[m], merged[m + 1]) ? m - 1 : m + 1;
                var (a, b) = into < m ? (merged[into], merged[m]) : (merged[m], merged[into]);
                merged[Math.Min(into, m)] = (a.First, b.Last, merged[into].Game);
                merged.RemoveAt(Math.Max(into, m));
                for (var k = merged.Count - 1; k > 0; k--)
                {
                    if (merged[k].Game == merged[k - 1].Game)
                    {
                        merged[k - 1] = (merged[k - 1].First, merged[k].Last, merged[k].Game);
                        merged.RemoveAt(k);
                    }
                }

                changed = true;
                break;
            }
        }

        // Renumber game ids by first appearance and name them from taught references.
        var order = new Dictionary<int, int>();
        foreach (var m in merged)
        {
            order.TryAdd(m.Game, order.Count + 1);
            var prototypes = games[m.Game - 1];
            var span = new VodGameSpan(m.First, m.Last, order[m.Game], prototypes);
            if (Suggest(prototypes, references, kind, options) is { } taught)
                span = span with { Name = taught.Game, Preset = taught.Preset };
            spans.Add(span);
        }

        return spans;
    }

    /// <summary>The taught reference (of <paramref name="kind"/>) closest to the game's prototypes at ReferenceMatch or above; null when none.</summary>
    public static VodGameReference? Suggest(IReadOnlyList<float[]> prototypes, IReadOnlyList<VodGameReference>? references, VodEmbeddingKind kind, VodChapterOptions options)
    {
        VodGameReference? found = null;
        var best = options.ReferenceMatch;
        foreach (var r in references ?? [])
        {
            if (r.Model != kind)
                continue;
            var s = VodVectors.Best(r.Embedding, prototypes);
            if (s >= best)
                (found, best) = (r, s);
        }

        return found;
    }

    private static bool Coherent(IReadOnlyList<VodSample> samples, List<int> run, VodChapterOptions o)
    {
        var centre = VodVectors.Mean(run.Select(i => samples[i].Embedding));
        return run.All(i => VodVectors.Cosine(samples[i].Embedding, centre) >= o.SameGame);
    }

    private static double Affinity(IReadOnlyList<VodSample> samples, (int First, int Last, int Game) a, (int First, int Last, int Game) b) =>
        VodVectors.Cosine(VodVectors.Mean(Enumerable.Range(a.First, a.Last - a.First + 1).Select(i => samples[i].Embedding)),
            VodVectors.Mean(Enumerable.Range(b.First, b.Last - b.First + 1).Select(i => samples[i].Embedding)));
}

// ----- Stage 2: game-agnostic match boundaries -----

/// <summary>Match / dead-air scoring and hysteresis within one game (see the file header).</summary>
public static class VodMatchDetector
{
    /// <summary>Loading and scoreboard tests of the zero-shot classifier.</summary>
    public const double DarkLuma = 0.12, BareEdges = 0.03, BusyCentre = 0.45, StillMotion = 0.3;

    /// <summary>The zero-shot state of one sample from its cues alone (no training, no model).</summary>
    public static VodState StateOf(VodSample s, double matchScore) =>
        matchScore >= 0.5 ? VodState.Match
        : s.Luma < DarkLuma || s.Edges < BareEdges ? VodState.Loading
        : s.CenterEdges > BusyCentre && s.Motion < StillMotion ? VodState.Scoreboard
        : VodState.Lobby;

    /// <summary>
    /// The zero-shot match score (0-1): a HUD and central motion together, loading screens and still scoreboards held down, audio loudness
    /// mixed in when known.
    /// </summary>
    public static double HeuristicScore(VodSample s)
    {
        var (h, m) = (Math.Clamp(s.Hud, 0, 1), Math.Clamp(s.Motion, 0, 1));
        var score = 0.55 * Math.Min(h, m) + 0.45 * (h + m) / 2;
        if (s.Luma < DarkLuma || s.Edges < BareEdges)
            score *= 0.3;
        else if (s.CenterEdges > BusyCentre && m < StillMotion)
            score *= 0.5;
        if (double.IsFinite(s.Audio))
            score = 0.8 * score + 0.2 * Math.Clamp(s.Audio, 0, 1);
        return Math.Clamp(score, 0, 1);
    }

    /// <summary>
    /// Scores of samples [first, last]: the heuristic, refined by a 2-means split of the game's own embeddings (the side whose heuristic is
    /// higher is the match side) and by taught Match / Lobby references of <paramref name="kind"/> for <paramref name="game"/> (any game's
    /// when the game is unnamed).
    /// </summary>
    public static double[] Scores(IReadOnlyList<VodSample> samples, int first, int last, IReadOnlyList<VodGameReference>? references = null,
        VodEmbeddingKind kind = VodEmbeddingKind.Descriptor, string? game = null)
    {
        var count = last - first + 1;
        var scores = new double[Math.Max(count, 0)];
        for (var i = 0; i < count; i++)
            scores[i] = HeuristicScore(samples[first + i]);
        if (count < 6)
            return scores;

        // 2-means, seeded with the highest and lowest heuristic samples; a split only when the sides really differ.
        var order = Enumerable.Range(0, count).OrderBy(i => scores[i]).ToArray();
        var seed = Math.Max(count / 5, 1);
        var low = VodVectors.Mean(order.Take(seed).Select(i => samples[first + i].Embedding));
        var high = VodVectors.Mean(order.Skip(count - seed).Select(i => samples[first + i].Embedding));
        var side = new bool[count];
        for (var round = 0; round < 6; round++)
        {
            for (var i = 0; i < count; i++)
                side[i] = VodVectors.Cosine(samples[first + i].Embedding, high) > VodVectors.Cosine(samples[first + i].Embedding, low);
            var (h, l) = (Enumerable.Range(0, count).Where(i => side[i]).ToList(), Enumerable.Range(0, count).Where(i => !side[i]).ToList());
            if (h.Count < 3 || l.Count < 3)
                break;
            (high, low) = (VodVectors.Mean(h.Select(i => samples[first + i].Embedding)), VodVectors.Mean(l.Select(i => samples[first + i].Embedding)));
        }

        var highSide = Enumerable.Range(0, count).Where(i => side[i]).ToList();
        var lowSide = Enumerable.Range(0, count).Where(i => !side[i]).ToList();
        if (highSide.Count >= 3 && lowSide.Count >= 3 && VodVectors.Cosine(high, low) < 0.95
            && highSide.Average(i => scores[i]) > lowSide.Average(i => scores[i]) + 0.1)
        {
            for (var i = 0; i < count; i++)
            {
                var e = samples[first + i].Embedding;
                var split = Math.Clamp(0.5 + 2 * (VodVectors.Cosine(e, high) - VodVectors.Cosine(e, low)), 0, 1);
                scores[i] = 0.65 * scores[i] + 0.35 * split;
            }
        }

        // Taught references of this game (or any, unnamed) pull each sample towards the closer of Match and Lobby.
        var taught = (references ?? []).Where(r => r.Model == kind && (game is null || string.Equals(r.Game, game, StringComparison.OrdinalIgnoreCase))).ToList();
        var matches = taught.Where(r => r.Kind == TimelineChapterKind.Match).Select(r => r.Embedding).ToList();
        var lobbies = taught.Where(r => r.Kind == TimelineChapterKind.Lobby).Select(r => r.Embedding).ToList();
        if (matches.Count > 0 && lobbies.Count > 0)
        {
            for (var i = 0; i < count; i++)
            {
                var e = samples[first + i].Embedding;
                var pull = Math.Clamp(0.5 + 2.5 * (VodVectors.Best(e, matches) - VodVectors.Best(e, lobbies)), 0, 1);
                scores[i] = 0.5 * scores[i] + 0.5 * pull;
            }
        }

        return scores;
    }

    /// <summary>
    /// Match ranges by hysteresis over <paramref name="times"/> and <paramref name="scores"/>: a match starts at the first sample of a run at
    /// Enter or above lasting EnterSeconds and EnterSamples, and ends at the first sample of a run at Exit or below lasting ExitSeconds
    /// and ExitSamples; one still open ends at <paramref name="end"/>. Matches shorter than ShortestMatch are dropped.
    /// </summary>
    public static List<(double Start, double End)> Hysteresis(IReadOnlyList<double> times, IReadOnlyList<double> scores, double end, VodChapterOptions o)
    {
        var found = new List<(double Start, double End)>();
        var inMatch = false;
        var (run, start) = (-1, 0.0);
        for (var i = 0; i < times.Count && i < scores.Count; i++)
        {
            var toward = inMatch ? scores[i] <= o.Exit : scores[i] >= o.Enter;
            if (!toward)
            {
                run = -1;
                continue;
            }

            if (run < 0)
                run = i;
            var (samplesHeld, secondsHeld) = (i - run + 1, times[i] - times[run]);
            var (needSamples, needSeconds) = inMatch ? (o.ExitSamples, o.ExitSeconds) : (o.EnterSamples, o.EnterSeconds);
            if (samplesHeld < needSamples || secondsHeld < needSeconds - 1e-9)
                continue;

            if (inMatch)
                found.Add((start, times[run]));
            else
                start = times[run];
            inMatch = !inMatch;
            run = -1;
        }

        if (inMatch)
            found.Add((start, end));
        found.RemoveAll(m => m.End - m.Start < o.ShortestMatch - 1e-9);
        return found;
    }
}

// ----- The chapter map -----

/// <summary>Builds the Sequence chapters from a scan's samples (both stages).</summary>
public static class VodChapterizer
{
    /// <summary>
    /// The chapters of <paramref name="samples"/> (Sequence seconds, ascending) ending at <paramref name="end"/>: one Game chapter per game
    /// (named and preset from taught references when they match), Match chapters ("Match 1".. across the VOD) and Lobby chapters for the
    /// dead air between (State: the commonest non-match screen in it). The first game starts at <paramref name="start"/> (the scanned range's
    /// start; NaN: the first sample).
    /// </summary>
    public static List<TimelineChapter> Build(IReadOnlyList<VodSample> samples, double end, VodEmbeddingKind kind, VodChapterOptions? options = null,
        IReadOnlyList<VodGameReference>? references = null, double start = double.NaN)
    {
        var o = options ?? VodChapterOptions.For(kind);
        var chapters = new List<TimelineChapter>();
        if (samples.Count == 0)
            return chapters;
        end = Math.Max(end, samples[^1].Seconds);
        var matchNumber = 0;
        foreach (var game in VodGameSegmenter.Segment(samples, o, references, kind))
        {
            var gameStart = game.First == 0 && double.IsFinite(start) ? Math.Min(start, samples[0].Seconds) : samples[game.First].Seconds;
            gameStart = Math.Max(gameStart, 0);
            var gameEnd = game.Last + 1 < samples.Count ? samples[game.Last + 1].Seconds : end;
            var name = game.Name ?? "Game " + game.Game;
            chapters.Add(new TimelineChapter(gameStart, gameEnd, TimelineChapterKind.Game, name) { Game = game.Game, Preset = game.Preset, Confidence = 1 });

            var scores = VodMatchDetector.Scores(samples, game.First, game.Last, references, kind, game.Name);
            var times = Enumerable.Range(game.First, game.Last - game.First + 1).Select(i => samples[i].Seconds).ToArray();
            var matches = VodMatchDetector.Hysteresis(times, scores, gameEnd, o);
            double MeanScore(double from, double to)
            {
                var inside = Enumerable.Range(0, times.Length).Where(i => times[i] >= from && times[i] < to).Select(i => scores[i]).ToList();
                return inside.Count == 0 ? 0.5 : inside.Average();
            }

            void Lobby(double from, double to)
            {
                if (to - from < TimelineChapter.Shortest)
                    return;
                var states = Enumerable.Range(0, times.Length).Where(i => times[i] >= from && times[i] < to)
                    .Select(i => VodMatchDetector.StateOf(samples[game.First + i], Math.Min(scores[i], 0.49))).ToList();
                var state = states.Count == 0 ? VodState.Lobby : states.GroupBy(s => s).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
                var label = StateLabel(state);
                chapters.Add(new TimelineChapter(from, to, TimelineChapterKind.Lobby, label) { Game = game.Game, State = label, Confidence = Math.Round(1 - MeanScore(from, to), 3) });
            }

            var at = gameStart;
            foreach (var (enter, stop) in matches)
            {
                var (from, to) = (Math.Max(enter, gameStart), Math.Min(stop, gameEnd));
                Lobby(at, from);
                chapters.Add(new TimelineChapter(from, to, TimelineChapterKind.Match, "Match " + ++matchNumber) { Game = game.Game, Confidence = Math.Round(MeanScore(from, to), 3) });
                at = to;
            }

            Lobby(at, gameEnd);
        }

        return TimelineChapter.Clean(chapters) ?? [];
    }

    /// <summary>The label of a dead-air state ("Lobby / Queue", "Loading", "Scoreboard").</summary>
    public static string StateLabel(VodState state) => state switch
    {
        VodState.Loading => "Loading",
        VodState.Scoreboard => "Scoreboard",
        VodState.Match => "Match",
        _ => "Lobby / Queue",
    };
}
