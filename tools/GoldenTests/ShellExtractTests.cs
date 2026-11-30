using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using HandPegApp;
using HandPegApp.Services;
using HandPegApp.Shell;
using HandPegApp.ViewModels;

namespace HandPegGoldenTests;

/// <summary>
/// The Color tab's player side and the 3D Exploded View as controllers under src/Shell, the window keeping only their construction and
/// one-line handlers for MainWindow.xaml's events.
/// <para>shell-color-studio-controller: the grade's Before/After state machine, the Color Match host members and what the window kept.</para>
/// <para>shell-exploded-controller: entering without an engine refuses and the toggle springs back, the panel's Reset and Z-Spacing, the
/// input hooked once with the shortcuts pill, and what the window kept.</para>
/// </summary>
public static class ShellExtractTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return Case("shell-color-studio-controller", "# The Color Studio's player side is a src/Shell controller: grade Before/After, curve sampling and the Color Match host; the window keeps none of its state.", ColorStudio);
        yield return Case("shell-exploded-controller", "# The 3D Exploded View is a src/Shell controller with plain fields (no holder object); the window keeps one field and one-line XAML handlers.", Exploded);
    }

    private static FieldInfo[] WindowFields() =>
        typeof(MainWindow).GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

    // ----- shell-color-studio-controller -----

    private static void ColorStudio(Action<bool, string> expect)
    {
        GoldenKit.EnsureApplication();
        var vm = new MainViewModel();
        var (overlay, explodedLayer, pick, owner) = (new Grid(), new Grid(), new Canvas(), new Window());
        var (paused, shown3D) = (0, false);
        var studio = new ColorStudioController(new ColorStudioHost(owner, vm, overlay, explodedLayer, pick, () => null, () => shown3D, () => true,
            () => paused++, _ => null, () => true));

        expect(studio.GradeCompareNow == GradeCompareMode.Off && studio.GradeWipe == 0.5, "starts with the grade on and the divider centred");
        studio.BeginGradeHold();
        var held = studio.GradeCompareNow;
        studio.EndGradeHold();
        expect(held == GradeCompareMode.Bypass && studio.GradeCompareNow == GradeCompareMode.Off, "holding \\ shows Before until release");

        studio.ToggleGradeBypass();
        var toggled = (studio.GradeCompareNow, vm.StatusText);
        studio.BeginGradeHold();
        studio.EndGradeHold();
        var afterHold = studio.GradeCompareNow;
        studio.ToggleGradeBypass();
        expect(toggled == (GradeCompareMode.Bypass, "Before: the grade is off.") && afterHold == GradeCompareMode.Bypass
               && studio.GradeCompareNow == GradeCompareMode.Off && vm.StatusText == "After: the grade is on.",
            "the dial's Before/After toggles Bypass; a hold and release in between leaves the toggle as it was");

        studio.PlaceGradeWipe();
        studio.QueueGradeWipe();
        expect(overlay.Children.Count == 0, "no split asked: no divider is built on the player");

        IColorMatchHost host = studio;
        var noEngine = host.CaptureFrameAsync();
        host.Pause();
        var before3D = host.IsExploded;
        shown3D = true;
        expect(paused == 1 && host.IsPlaying && !before3D && host.IsExploded && !host.HasEngine && host.Studio is null && ReferenceEquals(host.ViewModel, vm),
            "the Color Match host reads the window's play state, 3D view and engine at use time");
        expect(ReferenceEquals(host.PickSurface, overlay) && ReferenceEquals(host.PickLayer, pick) && ReferenceEquals(host.KeyScope, owner)
               && noEngine.IsCompleted && noEngine.Result is null,
            "picks on the player overlay, loupe in the pick layer, keys scoped to the window; no engine, no capture");
        studio.EndColorMatchPicks();

        var fields = WindowFields();
        expect(!typeof(IColorMatchHost).IsAssignableFrom(typeof(MainWindow)) && fields.Count(f => f.FieldType == typeof(ColorStudioController)) == 1
               && !fields.Any(f => f.Name.StartsWith("_grade", StringComparison.Ordinal) || f.FieldType == typeof(HandPegApp.Views.ColorStudioPane)),
            "the window holds the controller only: no grade field, no Color Studio pane, no Color Match host");
        var viewerTools = typeof(MainWindow).GetNestedType("ViewerToolsState", BindingFlags.NonPublic);
        expect(viewerTools is not null && !viewerTools.GetFields().Any(f => f.Name.StartsWith("GradeWipe", StringComparison.Ordinal) || f.Name == "ColorMatchBars"),
            "the divider's hook state and the Color Match bars left the window's viewer-tools holder");
        expect(!File.Exists(Path.Combine(SourceProbe.Root, "src", "MainWindow.ColorStudio.cs")) && !File.Exists(Path.Combine(SourceProbe.Root, "src", "MainWindow.ColorMatch.cs")),
            "the two window partial files are gone");
        var keybinds = SourceProbe.Src("MainWindow.Keybinds.cs");
        expect(SourceProbe.Member(SourceProbe.Src("MainWindow.Docking.cs"), "private FrameworkElement RealizeTabContent(").Contains("_colorStudio.Attach(studio);", StringComparison.Ordinal)
               && keybinds.Contains("_colorStudio.BeginGradeHold();", StringComparison.Ordinal) && keybinds.Contains("_colorStudio.EndGradeHold();", StringComparison.Ordinal),
            "the tab's realization attaches the pane; the \\ key reaches the controller");
    }

    // ----- shell-exploded-controller -----

    private static void Exploded(Action<bool, string> expect)
    {
        GoldenKit.EnsureApplication();
        var vm = new MainViewModel();
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var column = new StackPanel();
        column.Children.Add(row);
        var (overlay, layer, panel, badges) = (new Grid(), new Grid(), new Border { Child = column }, new Canvas());
        var (toggle, spacing) = (new ToggleButton(), new Slider { Minimum = 0.02, Maximum = 0.6, Value = 0.16 });
        overlay.Children.Add(layer);
        var (stale, relaid) = (0, 0);
        var exploded = new ExplodedChromeController(new ExplodedChromeHost(new Window(), vm, new VideoSurface(), overlay, layer, panel, badges, toggle, spacing,
            () => null, () => { }, () => stale++, () => null, () => null, _ => { }, (_, action) => action(), () => false, (_, _, _, _) => { }, (_, _, _) => { },
            () => relaid++));

        expect(!exploded.IsOn && !exploded.CanToggle && !exploded.IsDragging && exploded.LastPose is null, "off at first; with no engine it cannot be entered");
        exploded.SetView(true);
        expect(!exploded.IsOn && toggle.IsChecked == false && vm.StatusText.StartsWith("The 3D Exploded View starts once the GPU preview engine is running", StringComparison.Ordinal),
            "entering with no engine says why and stays flat");
        toggle.IsChecked = true;
        exploded.ToggleChanged();
        expect(!exploded.IsOn && toggle.IsChecked == false, "a toggle click with no engine springs back");
        expect(!exploded.Navigates(1, 1, 0.016, 2.2), "WASD stays the flat player's while 3D is off");

        exploded.LastPose = new GpuPreviewEngine.CameraPose(10, 20, 1, 0.2);
        exploded.ResetCamera();
        var afterReset = (exploded.LastPose, stale);
        exploded.SpacingChanged(0.3);
        expect(afterReset.LastPose is null && afterReset.stale == 1 && stale == 2, "Reset forgets the tab's camera; Reset and Z-Spacing mark the tab still stale");

        exploded.LeaveAtOnce();
        exploded.EndDrag(cancelled: true);
        expect(!exploded.IsOn && stale == 2 && relaid == 0, "leaving or ending a drag while flat does nothing");

        exploded.HookInput();
        exploded.HookInput();
        expect(row.Children.Count == 1 && row.Children[0] is ToggleButton { ToolTip: ExplodedChromeController.ExplodedShortcutsTip } && layer.IsManipulationEnabled,
            "input is hooked once: the '?' shortcuts pill joins the panel's header row and touch drives the layer");

        var fields = WindowFields();
        string[] kept = ["_exploded", "_explodedWaitingTab", "_explodedWaitHooked"];
        var strays = fields.Where(f => (f.Name.StartsWith("_exploded", StringComparison.Ordinal) || f.Name.StartsWith("_gizmo", StringComparison.Ordinal)) && !kept.Contains(f.Name))
            .Select(f => f.Name).ToList();
        expect(strays.Count == 0 && fields.Count(f => f.FieldType == typeof(ExplodedChromeController)) == 1,
            "the window holds the controller and the tab waiting to enter 3D (with its hook), nothing else of the view" + (strays.Count == 0 ? "" : ": " + string.Join(", ", strays)));
        var shell = typeof(MainWindow).Assembly.GetTypes().Where(t => t.Name == "ExplodedChromeState").ToList();
        expect(shell.Count == 0 && !File.Exists(Path.Combine(SourceProbe.Root, "src", "MainWindow.Exploded.cs")),
            "the window partial file and its holder object are gone");

        var window = SourceProbe.Src("MainWindow.xaml.cs");
        expect(SourceProbe.Member(window, "private void ExplodedToggle_Changed(").Contains("=> _exploded?.ToggleChanged();", StringComparison.Ordinal)
               && SourceProbe.Member(window, "private void ExplodedSpacing_ValueChanged(").Contains("=> _exploded?.SpacingChanged(e.NewValue);", StringComparison.Ordinal)
               && SourceProbe.Member(window, "private void ExplodedReset_Click(").Contains("=> _exploded.ResetCamera();", StringComparison.Ordinal)
               && SourceProbe.Member(window, "private void ExplodedClose_Click(").Contains("=> _exploded.SetView(false);", StringComparison.Ordinal)
               && SourceProbe.Member(window, "private void ExplodedLayer_Loaded(").Contains("=> _exploded.HookInput();", StringComparison.Ordinal),
            "MainWindow.xaml's five 3D events are one-line hand-offs (the two that fire during InitializeComponent tolerate no controller yet)");
    }
}
