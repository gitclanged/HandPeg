using System.IO;
using System.Text;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Models.Effects;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0C: Key Studio wiring and the CorridorKey release gate. The Key Studio card (shown as "Key Studio", its id builtin.key.studio
/// unchanged; Key &amp; Matte zone, two paired packets) maps lane for lane onto StudioKeyerSettings, its diagnostic views never reach an
/// export, the fused look kernel never takes it for a classic key, and no CorridorKey code, string or XAML exists outside a directive that
/// is exactly <c>#if INCLUDE_CORRIDORKEY</c> in the app and AiWorker sources (a compound or negated condition, an #else or #elif branch
/// and a #define are no gate), so a Release build (IncludeCorridorKey=false) ships no CorridorKey hook, download or branding: Release.ps1
/// publishes with the gate off and runs CorridorKeyGate.ps1 on the files, and the loaded HandPeg.dll's own bytes name CorridorKey exactly
/// when its build compiled the gate in.
/// </summary>
public static class StudioKeyerWiring60CTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("keyer-60c-studio-effect-wiring",
            "# Key Studio card: Key & Matte zone, two packets, lane-exact settings, Key Studio View final on export, never fused.",
            StudioEffectWiring);
        yield return GoldenKit.Case("keyer-60c-release-excludes-corridorkey",
            "# Release gate: no CorridorKey code, string or XAML outside exactly #if INCLUDE_CORRIDORKEY in src and tools/AiWorker.",
            ReleaseExcludesCorridorKey);
    }

    private static void StudioEffectWiring(Action<bool, string> expect)
    {
        var definition = EffectRegistry.Find(EffectRegistry.StudioKeyer);
        expect(definition is { GpuSlot: GpuShaderSlot.StudioKeyer, Zone: EffectZone.KeyAndMatte, AlphaOnly: true, GpuPacketCount: 2 },
            "the Key Studio is a Key & Matte card on its own GPU slot with two packets");
        if (definition is null)
            return;

        var view = definition.Params.FirstOrDefault(p => p.Key == "view");
        expect(definition.Name == "Key Studio" && EffectRegistry.StudioKeyer == "builtin.key.studio"
               && view is { Label: "Key Studio View" } && view.Choices.Any(c => c.Value == "quad" && c.Label == "4-Up Key Studio View"),
            "it is named Key Studio (its view Key Studio View, 4-Up Key Studio View) while its saved id stays builtin.key.studio");

        var card = new EffectInstance { Type = EffectRegistry.StudioKeyer, Enabled = true };
        var first = card.EvaluateGpuPacket(0, null, 0);
        var second = card.EvaluateGpuPacket(0, null, 1);
        var defaults = SceneRenderer.StudioKeySettings(first, second, exporting: false, pixelScale: 1);
        expect(first.Slot == GpuShaderSlot.StudioKeyer && second.Slot == GpuShaderSlot.StudioKeyer
               && defaults.ViewMode == StudioKeyerViewMode.Composite && !defaults.BlueScreen && defaults.KeyColor.Y > 0.5f
               && Near(defaults.ScreenBalance, 0.5f) && Near(defaults.ClipBlack, 0.05f) && Near(defaults.ClipWhite, 0.95f) && Near(defaults.MatteSoftness, 0)
               && Near(defaults.DespillStrength, 1) && Near(defaults.LumaRestore, 1) && Near(defaults.EdgeDespillBoost, 0.35f)
               && Near(defaults.ShadowSimilarity, 0.22f) && Near(defaults.MatteGamma, 1) && defaults.LightWrapIntensity == 0,
            "a new card's two packets map lane for lane onto the Key Studio's default settings");

        var quad = second with { P5 = (float)StudioKeyerViewMode.Quad4Up };
        var blue = first with { P3 = 1 };
        var preview = SceneRenderer.StudioKeySettings(blue, quad, exporting: false, pixelScale: 1);
        var export = SceneRenderer.StudioKeySettings(blue, quad, exporting: true, pixelScale: 1);
        expect(preview is { ViewMode: StudioKeyerViewMode.Quad4Up, BlueScreen: true } && export is { ViewMode: StudioKeyerViewMode.Composite, BlueScreen: true },
            "the 4-Up Key Studio View shows in the Player while an export always renders the final composite");

        var lone = SceneRenderer.StudioKeySettings(first, default, exporting: false, pixelScale: 1);
        var wild = SceneRenderer.StudioKeySettings(first with { P4 = float.NaN, P5 = 0.5f, P6 = 0.2f }, quad with { P4 = 0, P5 = 99 }, exporting: false, pixelScale: 0);
        expect(lone.ViewMode == StudioKeyerViewMode.Composite && Near(lone.DespillStrength, StudioKeyerSettings.Default.DespillStrength)
               && wild.ClipWhite > wild.ClipBlack && wild.ViewMode == StudioKeyerViewMode.Quad4Up && wild.MatteGamma >= 0.2f
               && float.IsFinite(wild.ScreenBalance) && wild.DividerPx == 1,
            "a lone first packet keeps default despill and the final view; out-of-range lanes clamp (clip white above clip black)");

        expect(LookFusion.StageOf(first) == LookStage.None, "the fused look kernel never takes the Key Studio for a classic key");
    }

    private static void ReleaseExcludesCorridorKey(Action<bool, string> expect)
    {
        // The parser on known shapes first: only exactly "#if INCLUDE_CORRIDORKEY" gates; anything that can compile in Release leaks.
        static int Leaks(params string[] lines) => UngatedHits("case.cs", lines, xaml: false).Count;
        expect(Leaks("#if INCLUDE_CORRIDORKEY || RELEASE", "var k = new CorridorKeyEngine();", "#endif") > 0
               && Leaks("#if INCLUDE_CORRIDORKEY||!DEBUG", "CorridorKeyHook();", "#endif") > 0,
            "a compound condition (#if INCLUDE_CORRIDORKEY || RELEASE) is no gate: its CorridorKey body counts as shipping");
        expect(Leaks("#if !INCLUDE_CORRIDORKEY", "Corridor();", "#endif") > 0
               && Leaks("#if INCLUDE_CORRIDORKEY", "Gated();", "#else", "CorridorFallback();", "#endif") > 0
               && Leaks("#if INCLUDE_CORRIDORKEY", "Gated();", "#elif PREVIEW", "CorridorPreview();", "#endif") > 0
               && Leaks("#define INCLUDE_CORRIDORKEY") > 0,
            "a negated gate, an #else or #elif branch and a #define of the symbol are no gate either");
        expect(Leaks("#if INCLUDE_CORRIDORKEY // private builds", "var k = new CorridorKeyEngine();", "#if DEBUG", "Corridor();", "#endif", "#endif") == 0
               && Leaks("var plain = 1; // CorridorKey lives behind its gate") == 0 && Leaks("Corridor();") == 1,
            "exactly #if INCLUDE_CORRIDORKEY gates its body (nested blocks included); comments are not code");

        var root = SourceProbe.Root;
        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "tools", "AiWorker"), "*.*", SearchOption.AllDirectories))
            .Where(f => (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var hits = files.SelectMany(file => UngatedHits(Path.GetRelativePath(root, file), File.ReadLines(file),
            file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))).ToList();
        expect(files.Count > 100 && hits.Count == 0, hits.Count == 0
            ? "no CorridorKey code, string or XAML outside exactly #if INCLUDE_CORRIDORKEY: a Release build ships none"
            : "CorridorKey outside its compile gate: " + string.Join(", ", hits.Take(4)));

        // The Release pipeline itself: every publish turns the gate off, and the built files pass CorridorKeyGate.ps1 before packing.
        var release = File.ReadAllLines(Path.Combine(root, "tools", "Release.ps1"));
        var publishes = release.Where(l => l.TrimStart().StartsWith("Run 'dotnet' @('publish'", StringComparison.Ordinal)
                                           && (l.Contains("HandPegApp.csproj", StringComparison.Ordinal) || l.Contains("HandPegAiWorker.csproj", StringComparison.Ordinal))).ToList();
        var gate = release.FirstOrDefault(l => l.Contains("CorridorKeyGate.ps1", StringComparison.Ordinal) && l.TrimStart().StartsWith('&'));
        expect(publishes.Count >= 3 && publishes.All(l => l.Contains("'-p:IncludeCorridorKey=false'", StringComparison.Ordinal))
               && gate is not null && gate.Contains("publish-x64", StringComparison.Ordinal) && gate.Contains("publish-arm64", StringComparison.Ordinal),
            "Release.ps1 publishes the app and HandPeg.AiWorker with IncludeCorridorKey=false and runs CorridorKeyGate.ps1 on both publishes");

        // The compiled assembly: its bytes (type and member names, string literals, BAML) name CorridorKey only when the gate is in.
        var dll = typeof(StudioKeyerPass).Assembly.Location;
        var named = File.Exists(dll) && NamesCorridor(File.ReadAllBytes(dll));
#if INCLUDE_CORRIDORKEY
        var gateIn = true;
#else
        var gateIn = false;
#endif
        expect(named == gateIn, "the loaded HandPeg.dll's own bytes name CorridorKey exactly when its build compiled the gate in (none when IncludeCorridorKey=false)");
    }

    /// <summary>
    /// The lines of one C# or XAML source that mention CorridorKey outside a gate: a gate is a directive exactly "#if INCLUDE_CORRIDORKEY"
    /// (a trailing comment allowed) up to its #endif, nested blocks counted; an #else or #elif of the gate itself leaves it. Every other
    /// directive line is read as code, so a compound, negated or #elif condition, or a #define of the symbol, is a hit itself.
    /// </summary>
    internal static List<string> UngatedHits(string name, IEnumerable<string> lines, bool xaml)
    {
        var hits = new List<string>();
        var (depth, number) = (0, 0); // depth > 0: inside #if INCLUDE_CORRIDORKEY (nested #if blocks counted)
        foreach (var raw in lines)
        {
            number++;
            var line = raw.Trim();
            if (!xaml && line.StartsWith('#'))
            {
                var directive = string.Join(' ', CodeOf(line).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (depth > 0)
                {
                    if (directive.StartsWith("#if", StringComparison.Ordinal))
                        depth++;
                    else if (directive.StartsWith("#endif", StringComparison.Ordinal))
                        depth--;
                    else if (depth == 1 && (directive.StartsWith("#else", StringComparison.Ordinal) || directive.StartsWith("#elif", StringComparison.Ordinal)))
                        depth = 0;
                    continue;
                }

                if (directive == "#if INCLUDE_CORRIDORKEY")
                {
                    depth = 1;
                    continue;
                }
            }

            if (depth == 0 && (xaml ? line : CodeOf(line)).Contains("Corridor", StringComparison.OrdinalIgnoreCase))
                hits.Add($"{name}:{number}");
        }

        return hits;
    }

    // Whether a built file names CorridorKey (any case) as single-byte text (metadata names, UTF-8) or UTF-16LE (string literals, BAML).
    private static bool NamesCorridor(byte[] bytes)
    {
        const string needle = "corridor";
        if (Encoding.Latin1.GetString(bytes).Contains(needle, StringComparison.OrdinalIgnoreCase))
            return true;
        return bytes.Length > 2 && (Encoding.Unicode.GetString(bytes).Contains(needle, StringComparison.OrdinalIgnoreCase)
                                    || Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1).Contains(needle, StringComparison.OrdinalIgnoreCase));
    }

    // A C# line without its // comment (a "//" right after ':' is a URL in a string, not a comment).
    private static string CodeOf(string line)
    {
        for (var at = line.IndexOf("//", StringComparison.Ordinal); at >= 0; at = line.IndexOf("//", at + 2, StringComparison.Ordinal))
        {
            if (at == 0 || line[at - 1] != ':')
                return line[..at];
        }

        return line;
    }

    private static bool Near(float value, float expected) => MathF.Abs(value - expected) < 1e-4f;
}
