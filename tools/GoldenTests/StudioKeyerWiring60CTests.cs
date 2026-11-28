using System.IO;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Models.Effects;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0C: Studio Keyer wiring and the CorridorKey release gate. The Studio Keyer card (Key &amp; Matte zone, two paired packets) maps
/// lane for lane onto StudioKeyerSettings, its diagnostic Keyer Views never reach an export, the fused look kernel never takes it for a
/// classic key, and no CorridorKey code, string or XAML exists outside #if INCLUDE_CORRIDORKEY in the app and AiWorker sources, so a
/// Release build (IncludeCorridorKey=false) ships no CorridorKey hook, download or branding.
/// </summary>
public static class StudioKeyerWiring60CTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("keyer-60c-studio-effect-wiring",
            "# Studio Keyer card: Key & Matte zone, two packets, lane-exact settings, Keyer View final on export, never fused.",
            StudioEffectWiring);
        yield return GoldenKit.Case("keyer-60c-release-excludes-corridorkey",
            "# Release gate: no CorridorKey code, string or XAML outside #if INCLUDE_CORRIDORKEY in src and tools/AiWorker.",
            ReleaseExcludesCorridorKey);
    }

    private static void StudioEffectWiring(Action<bool, string> expect)
    {
        var definition = EffectRegistry.Find(EffectRegistry.StudioKeyer);
        expect(definition is { GpuSlot: GpuShaderSlot.StudioKeyer, Zone: EffectZone.KeyAndMatte, AlphaOnly: true, GpuPacketCount: 2 },
            "the Studio Keyer is a Key & Matte card on its own GPU slot with two packets");
        if (definition is null)
            return;

        var card = new EffectInstance { Type = EffectRegistry.StudioKeyer, Enabled = true };
        var first = card.EvaluateGpuPacket(0, null, 0);
        var second = card.EvaluateGpuPacket(0, null, 1);
        var defaults = SceneRenderer.StudioKeySettings(first, second, exporting: false, pixelScale: 1);
        expect(first.Slot == GpuShaderSlot.StudioKeyer && second.Slot == GpuShaderSlot.StudioKeyer
               && defaults.ViewMode == StudioKeyerViewMode.Composite && !defaults.BlueScreen && defaults.KeyColor.Y > 0.5f
               && Near(defaults.ScreenBalance, 0.5f) && Near(defaults.ClipBlack, 0.05f) && Near(defaults.ClipWhite, 0.95f) && Near(defaults.MatteSoftness, 0)
               && Near(defaults.DespillStrength, 1) && Near(defaults.LumaRestore, 1) && Near(defaults.EdgeDespillBoost, 0.35f)
               && Near(defaults.ShadowSimilarity, 0.22f) && Near(defaults.MatteGamma, 1) && defaults.LightWrapIntensity == 0,
            "a new card's two packets map lane for lane onto the Studio Keyer's default settings");

        var quad = second with { P5 = (float)StudioKeyerViewMode.Quad4Up };
        var blue = first with { P3 = 1 };
        var preview = SceneRenderer.StudioKeySettings(blue, quad, exporting: false, pixelScale: 1);
        var export = SceneRenderer.StudioKeySettings(blue, quad, exporting: true, pixelScale: 1);
        expect(preview is { ViewMode: StudioKeyerViewMode.Quad4Up, BlueScreen: true } && export is { ViewMode: StudioKeyerViewMode.Composite, BlueScreen: true },
            "the 4-Up Keyer View shows in the Player while an export always renders the final composite");

        var lone = SceneRenderer.StudioKeySettings(first, default, exporting: false, pixelScale: 1);
        var wild = SceneRenderer.StudioKeySettings(first with { P4 = float.NaN, P5 = 0.5f, P6 = 0.2f }, quad with { P4 = 0, P5 = 99 }, exporting: false, pixelScale: 0);
        expect(lone.ViewMode == StudioKeyerViewMode.Composite && Near(lone.DespillStrength, StudioKeyerSettings.Default.DespillStrength)
               && wild.ClipWhite > wild.ClipBlack && wild.ViewMode == StudioKeyerViewMode.Quad4Up && wild.MatteGamma >= 0.2f
               && float.IsFinite(wild.ScreenBalance) && wild.DividerPx == 1,
            "a lone first packet keeps default despill and the final view; out-of-range lanes clamp (clip white above clip black)");

        expect(LookFusion.StageOf(first) == LookStage.None, "the fused look kernel never takes the Studio Keyer for a classic key");
    }

    private static void ReleaseExcludesCorridorKey(Action<bool, string> expect)
    {
        var root = SourceProbe.Root;
        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "tools", "AiWorker"), "*.*", SearchOption.AllDirectories))
            .Where(f => (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var hits = new List<string>();
        foreach (var file in files)
        {
            var xaml = file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase);
            var (depth, number) = (0, 0); // depth > 0: inside #if INCLUDE_CORRIDORKEY (nested #if blocks counted)
            foreach (var raw in File.ReadLines(file))
            {
                number++;
                var line = raw.Trim();
                if (!xaml && line.StartsWith('#'))
                {
                    if (depth > 0)
                    {
                        if (line.StartsWith("#if", StringComparison.Ordinal))
                            depth++;
                        else if (line.StartsWith("#endif", StringComparison.Ordinal))
                            depth--;
                        else if (depth == 1 && (line.StartsWith("#else", StringComparison.Ordinal) || line.StartsWith("#elif", StringComparison.Ordinal)))
                            depth = 0;
                        continue;
                    }

                    if (line.StartsWith("#if INCLUDE_CORRIDORKEY", StringComparison.Ordinal))
                    {
                        depth = 1;
                        continue;
                    }
                }

                if (depth == 0 && (xaml ? line : CodeOf(line)).Contains("Corridor", StringComparison.OrdinalIgnoreCase))
                    hits.Add($"{Path.GetRelativePath(root, file)}:{number}");
            }
        }

        expect(files.Count > 100 && hits.Count == 0, hits.Count == 0
            ? "no CorridorKey code, string or XAML outside #if INCLUDE_CORRIDORKEY: a Release build ships none"
            : "CorridorKey outside its compile gate: " + string.Join(", ", hits.Take(4)));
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
