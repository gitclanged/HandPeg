using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using HandPegApp;
using HandPegApp.ViewModels;

namespace HandPegGoldenTests;

/// <summary>
/// shell-budget: MainWindow's and MainViewModel's size only shrinks. Per class: its partial files, its fields (instance and static, by
/// reflection; constants and MainWindow's named XAML elements aside), the fields of its nested types (a field moved into a nested holder
/// still counts), its field declaration lines in source (<see cref="FieldLine"/>, the pattern local\AutoTest.ps1's static check counts
/// with) and the total source lines of its partial files. Two ceilings apply: <see cref="Ceilings"/> in this file (raised only by an edit
/// here, which a review sees) and the numbers this golden recorded last (its own text: a count below them shows as a diff until the
/// golden is written again with -Update, so the ratchet tightens). A nested '*State' type or a '*State'-typed field is allowed only where
/// it already was (<see cref="StateBags"/>): feature state belongs in a controller under src/Shell, not a holder object on the shell.
/// </summary>
public static partial class ShellBudgetTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return Case("shell-budget", "# MainWindow and MainViewModel: partial files, fields, nested-type fields, field lines and source lines only shrink (ceilings below; a lower count is written with -Update).", Budget);
        yield return Case("shell-budget-ceilings", "# The shell ratchet itself: the recorded counts sit within the hard ceilings, and a record written past a ceiling never loosens it.", CeilingRules);
    }

    /// <summary>
    /// A field declaration at class-member depth (four spaces): access modifiers, then a type (a tuple too), a name and '=', ';' or ','. Not a
    /// constant, event, property, method or nested type. local\AutoTest.ps1 uses this same pattern for its static check.
    /// </summary>
    [GeneratedRegex(@"^    (?:\[[^\]]*\]\s*)*(?:private|protected|internal|public)(?:\s+(?:static|readonly|volatile))*\s+(?!const\b|class\b|sealed\b|record\b|struct\b|enum\b|interface\b|delegate\b|event\b|partial\b|override\b|virtual\b|abstract\b|async\b|extern\b|unsafe\b|void\b)(?:\([^)]*\)\??|[\w.<>\[\],? ]+?)\s+_?[A-Za-z]\w*\s*(?:=(?!>)|;|,)", RegexOptions.Multiline)]
    internal static partial Regex FieldLine();

    private sealed record Measure(string Name, int Files, int Fields, int FieldLines, int NestedFields, int Lines);

    /// <summary>
    /// Hard ceilings: the counts once the Color Studio and the 3D Exploded View moved to src/Shell controllers. Lower them as the shell
    /// shrinks; never raise them to fit new code (move the feature into a controller instead).
    /// </summary>
    private static readonly Measure[] Ceilings =
    [
        new("MainWindow", Files: 41, Fields: 254, FieldLines: 236, NestedFields: 108, Lines: 22248),
        new("MainViewModel", Files: 52, Fields: 472, FieldLines: 341, NestedFields: 103, Lines: 22617),
    ];

    /// <summary>
    /// The '*State' holder types nested in each class and its '*State'-typed fields, as they were when this guard was added: none may be
    /// added (removing one is welcome; then drop it here).
    /// </summary>
    private static readonly Dictionary<string, (string[] Types, string[] Fields)> StateBags = new(StringComparer.Ordinal)
    {
        ["MainWindow"] = (["HotbarState", "TimelineInputState", "ViewerToolsState"], ["_hotbarUi", "_scrubState", "_timelineInput", "_viewerTools"]),
        ["MainViewModel"] = (["EditTargetState", "GestureState", "TightWatchState"], ["_editTarget", "_gesture", "_previewState", "_tightWatch"]),
    };

    private static void Budget(Action<bool, string> expect, StringBuilder text)
    {
        var src = Path.Combine(SourceProbe.Root, "src");
        var named = XDocument.Load(Path.Combine(src, "MainWindow.xaml")).Descendants()
            .Select(e => (string?)e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))).OfType<string>().ToHashSet(StringComparer.Ordinal);
        named.Add("_contentLoaded");

        var types = new[] { (Name: "MainWindow", Type: typeof(MainWindow)), (Name: "MainViewModel", Type: typeof(MainViewModel)) };
        var measures = new[]
        {
            Of("MainWindow", typeof(MainWindow), Directory.GetFiles(src, "MainWindow*.cs"), named),
            Of("MainViewModel", typeof(MainViewModel), Directory.GetFiles(Path.Combine(src, "ViewModels"), "MainViewModel*.cs"), []),
        };

        var recorded = Recorded();
        foreach (var m in measures)
        {
            text.Append($"{m.Name}: {m.Files} partial files, {m.Fields} fields, {m.FieldLines} field lines, {m.NestedFields} nested-type fields, {m.Lines} lines\n");

            // A first run records what is there; the messages carry numbers only when they fail, so the text stays the same run to run.
            var was = recorded.GetValueOrDefault(m.Name) ?? m;
            var cap = Ceilings.Single(c => c.Name == m.Name);
            Within(expect, m.Name, "partial file", m.Files, was.Files, cap.Files);
            Within(expect, m.Name, "field", m.Fields, was.Fields, cap.Fields, ": put feature state in a controller (src/Shell)");
            Within(expect, m.Name, "field line", m.FieldLines, was.FieldLines, cap.FieldLines);
            Within(expect, m.Name, "nested-type field", m.NestedFields, was.NestedFields, cap.NestedFields, ": a holder object on the shell is still the shell's state");
            Within(expect, m.Name, "source line", m.Lines, was.Lines, cap.Lines, ": move the feature into a controller (src/Shell)");
        }

        foreach (var (name, type) in types)
        {
            var (allowedTypes, allowedFields) = StateBags[name];
            var bags = NestedTypes(type).Where(t => t.Name.EndsWith("State", StringComparison.Ordinal)).Select(t => t.Name).Except(allowedTypes).Order(StringComparer.Ordinal).ToList();
            expect(bags.Count == 0, $"{name}: no new nested '*State' holder type" + (bags.Count == 0 ? "" : ": " + string.Join(", ", bags)));
            var held = Fields(type).Where(f => (Nullable.GetUnderlyingType(f.FieldType) ?? f.FieldType).Name.EndsWith("State", StringComparison.Ordinal)).Select(f => f.Name).Except(allowedFields)
                .Order(StringComparer.Ordinal).ToList();
            expect(held.Count == 0, $"{name}: no new '*State'-typed field" + (held.Count == 0 ? "" : ": " + string.Join(", ", held)));
        }

        expect(measures.All(m => m.Files > 0 && m.Fields > 0 && m.FieldLines > 0 && m.Lines > 0), "both classes are measured (files, fields, field lines and lines found)");
    }

    private static void CeilingRules(Action<bool, string> expect)
    {
        var recorded = Recorded();
        expect(Ceilings.All(c => recorded.TryGetValue(c.Name, out var r) && r.Files <= c.Files && r.Fields <= c.Fields && r.FieldLines <= c.FieldLines
                && r.NestedFields <= c.NestedFields && r.Lines <= c.Lines),
            "both classes' recorded counts are within the hard ceilings");
        expect(Ceilings.Single(c => c.Name == "MainWindow").Files <= 41,
            "the Color Studio, Color Match and 3D Exploded View partial files stay retired: at most 41 MainWindow partial files");

        var verdicts = new List<bool>();
        Within((ok, _) => verdicts.Add(ok), "Shell", "line", now: 11, recorded: 20, ceiling: 10);
        Within((ok, _) => verdicts.Add(ok), "Shell", "line", now: 10, recorded: 20, ceiling: 10);
        Within((ok, _) => verdicts.Add(ok), "Shell", "line", now: 10, recorded: 9, ceiling: 10);
        expect(verdicts.SequenceEqual([false, true, false]),
            "past the ceiling fails even with a record written higher (-Update cannot loosen it); past the record fails under the ceiling too");
        expect(LineCount("a\nb\n") == 2 && LineCount("a\nb") == 2 && LineCount("") == 0, "source lines count as an editor numbers them");
    }

    // A count may not pass the hard ceiling nor the recorded one; the message names the numbers only when it fails.
    private static void Within(Action<bool, string> expect, string name, string what, int now, int recorded, int ceiling, string advice = "")
    {
        var limit = Math.Min(recorded, ceiling);
        expect(now <= limit, $"{name}: no new {what}" + (now <= limit ? "" : $" ({now}, recorded {recorded}, ceiling {ceiling}){advice}"));
    }

    private static Measure Of(string name, Type type, string[] files, HashSet<string> skip)
    {
        var fields = Fields(type).Count(f => !skip.Contains(f.Name));
        var nested = NestedTypes(type).Sum(t => Fields(t).Count());
        var texts = files.Select(file => File.ReadAllText(file).ReplaceLineEndings("\n")).ToList();
        var lines = texts.Sum(t => FieldLine().Matches(t).Count);
        var total = texts.Sum(LineCount);
        return new Measure(name, files.Length, fields, lines, nested, total);
    }

    // Source lines as an editor numbers them (a last line without a newline counts).
    private static int LineCount(string text) => text.Length == 0 ? 0 : text.Count(c => c == '\n') + (text.EndsWith('\n') ? 0 : 1);

    // Fields a type declares itself (instance and static, constants aside).
    private static IEnumerable<FieldInfo> Fields(Type type) =>
        type.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(f => !f.IsLiteral);

    // Nested classes, structs and records written in source, at any depth: not enums, not compiler-made closures or state machines.
    private static IEnumerable<Type> NestedTypes(Type type) =>
        type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .Where(t => !t.IsEnum && !t.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false) && !t.Name.StartsWith('<'))
            .SelectMany(t => NestedTypes(t).Prepend(t));

    // The numbers this golden recorded last (its own text); none on a first run. A record from before the nested-field and line counts
    // takes those from the ceilings.
    private static Dictionary<string, Measure> Recorded()
    {
        var path = Path.Combine(SourceProbe.Root, "tools", "GoldenTests", "golden", "shell-budget.txt");
        var found = new Dictionary<string, Measure>(StringComparer.Ordinal);
        if (!File.Exists(path))
            return found;

        foreach (Match match in Regex.Matches(File.ReadAllText(path), @"(\w+): (\d+) partial files, (\d+) fields, (\d+) field lines(?:, (\d+) nested-type fields, (\d+) lines)?"))
        {
            var name = match.Groups[1].Value;
            var cap = Ceilings.FirstOrDefault(c => c.Name == name);
            int Number(int group, int fallback) => match.Groups[group].Success ? int.Parse(match.Groups[group].Value) : fallback;
            found[name] = new Measure(name, Number(2, 0), Number(3, 0), Number(4, 0), Number(5, cap?.NestedFields ?? int.MaxValue), Number(6, cap?.Lines ?? int.MaxValue));
        }

        return found;
    }
}
