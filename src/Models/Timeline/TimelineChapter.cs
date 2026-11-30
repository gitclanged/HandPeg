using System.Text.Json.Serialization;

namespace HandPegApp.Models.Timeline;

// ----- Pass 6.0.4: non-destructive Sequence chapters (AI VOD Match & Game Chapterizer) -----
//
// Chapters name ranges of the Sequence (Game, Match, Lobby) without touching a clip: the VOD chapterizer writes them, the timeline draws
// them as a band, and Extract / Strip / Batch act on them. They are saved with the Sequence and undo with it (SetChapters).

/// <summary>What a chapter marks. Saved by name in projects: new kinds are added at the end, and none is renamed.</summary>
public enum TimelineChapterKind
{
    /// <summary>One game's stretch of a multi-game VOD (Stage 1: embedding clusters).</summary>
    Game,

    /// <summary>A match: the game's HUD is up and play is moving (Stage 2).</summary>
    Match,

    /// <summary>Dead air between matches: lobby, queue, loading or scoreboard screens (Stage 2).</summary>
    Lobby,
}

/// <summary>A named range of the Sequence, in seconds (<see cref="Start"/> before <see cref="End"/>).</summary>
public sealed record TimelineChapter(double Start, double End, TimelineChapterKind Kind, string Name)
{
    /// <summary>The game cluster it belongs to (Stage 1); 0 when unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Game { get; init; }

    /// <summary>The Game Preset suggested for a Game chapter (a taught reference's preset); null when none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Preset { get; init; }

    /// <summary>The detail of a Lobby chapter ("Lobby", "Queue", "Loading", "Scoreboard"); null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? State { get; init; }

    /// <summary>How sure the scan was, 0-1 (1 for a chapter the user edited).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Confidence { get; init; }

    [JsonIgnore]
    public double Duration => End - Start;

    /// <summary>True when <paramref name="seconds"/> lies in [Start, End).</summary>
    public bool Holds(double seconds) => seconds >= Start && seconds < End;

    /// <summary>The shortest chapter an edit keeps (seconds).</summary>
    public const double Shortest = 1;

    /// <summary>
    /// Chapters cleaned for the document: finite, Start &lt; End, at least <see cref="Shortest"/> long, non-negative, sorted by start (Game
    /// chapters before Match / Lobby at the same start). Null when none remain (the document then omits them from its JSON).
    /// </summary>
    public static List<TimelineChapter>? Clean(IEnumerable<TimelineChapter>? chapters)
    {
        if (chapters is null)
            return null;
        var kept = chapters
            .Where(c => double.IsFinite(c.Start) && double.IsFinite(c.End))
            .Select(c => c with { Start = Math.Max(c.Start, 0), Name = c.Name ?? "" })
            .Where(c => c.End - c.Start >= Shortest - 1e-9)
            .OrderBy(c => c.Start).ThenBy(c => c.Kind == TimelineChapterKind.Game ? 0 : 1).ThenBy(c => c.End)
            .ToList();
        return kept.Count == 0 ? null : kept;
    }
}
