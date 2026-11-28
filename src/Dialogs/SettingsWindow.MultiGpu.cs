using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services;

namespace HandPegApp;

// ----- Settings > Export & Hardware > Multi-GPU (Pass 6.0B2) -----
//
// The one home of the opt-in Multi-GPU offloads, after the GPU Preview Engine rows: the master toggle (AppSettings.MultiGpuEnabled), each
// workload's override (Auto follows the master; On / Off win either way), the second card (Auto: the pool's first unfaulted Tier 2 card),
// the integrated-GPU overflow (Tier 3, only with 16 GB free), the advanced Decode Lanes Override (Auto / 1 / 2 / 3, applied at the next
// worker start) and the live readout of who owns each workload and why (MultiGpuDiagnostics). Every default is Off: one fault domain.
// Bound to the window's settings copy like the rest of the page, saved with it.

public partial class SettingsWindow
{
    private TextBlock? _multiGpuReadout;

    /// <summary>Adds the Multi-GPU section after the GPU Preview Engine rows (Export &amp; Hardware).</summary>
    private void InitializeMultiGpu()
    {
        if (GpuDecodeThreadsBox.Parent is not FrameworkElement anchor || anchor.Parent is not Panel page)
            return;
        var at = page.Children.IndexOf(anchor) + 1;
        page.Children.Insert(at++, new TextBlock { Text = "Multi-GPU", Style = (Style)FindResource("SectionTitle") });
        page.Children.Insert(at++, MultiGpuCheck("Multi-GPU offload", nameof(AppSettings.MultiGpuEnabled), "Let a second GPU take decode, strips, AI or encode"));

        List<AiChoice> overrides = [new("Auto (follow)", AppSettings.MultiGpuFollow), new("On", AppSettings.MultiGpuOn), new("Off", AppSettings.MultiGpuOff)];
        page.Children.Insert(at++, MultiGpuRow("Track 2+ Decode:", nameof(AppSettings.MultiGpuTrackDecode), overrides, "Decode upper video tracks on the second GPU"));
        page.Children.Insert(at++, MultiGpuRow("Strips & Scrubber:", nameof(AppSettings.MultiGpuStrips), overrides, "Program strip, overview scrubber and hover previews"));
        page.Children.Insert(at++, MultiGpuRow("AI Offload:", nameof(AppSettings.MultiGpuAi), overrides, "Route AI jobs by free video memory and load"));
        page.Children.Insert(at++, MultiGpuRow("Encoded Preview:", nameof(AppSettings.MultiGpuEncodedPreview), overrides, "Encode on the export encoder's own GPU"));

        var cards = new List<AiChoice> { new("Auto", HardwareRoles.Auto) };
        cards.AddRange(GpuAdapters.All.Select(a => new AiChoice(a.Name, a.Index)));
        if (cards.All(c => !Equals(c.Value, _settings.MultiGpuSecondaryAdapter)))
            cards.Add(new AiChoice(string.Create(CultureInfo.InvariantCulture, $"Card {_settings.MultiGpuSecondaryAdapter}"), _settings.MultiGpuSecondaryAdapter));
        page.Children.Insert(at++, MultiGpuRow("Second GPU:", nameof(AppSettings.MultiGpuSecondaryAdapter), cards, "The card offloads go to; Auto picks a discrete one"));
        page.Children.Insert(at++, MultiGpuCheck("Integrated GPU overflow", nameof(AppSettings.MultiGpuIntegratedOverflow), "Use the integrated GPU too, with 16 GB memory free"));

        var lanes = MultiGpuPolicy.DecodeLaneChoices.Select(n => new AiChoice(n == 0 ? "Auto" : n.ToString(CultureInfo.InvariantCulture), n)).ToList();
        if (lanes.All(c => !Equals(c.Value, _settings.MultiGpuDecodeLanes)))
            _settings.MultiGpuDecodeLanes = 0;
        page.Children.Insert(at++, MultiGpuRow("Decode Lanes:", nameof(AppSettings.MultiGpuDecodeLanes), lanes, "Video decode queues; applied at the next engine start"));

        _multiGpuReadout = new TextBlock { Margin = new Thickness(0, 4, 0, 8), TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
        System.Windows.Automation.AutomationProperties.SetName(_multiGpuReadout, "Multi-GPU Owners");
        page.Children.Insert(at, _multiGpuReadout);
        RefreshMultiGpuReadout();
    }

    // The live owners of each workload under the settings as edited (the AI line: where its worker actually runs, F19).
    private void RefreshMultiGpuReadout()
    {
        if (_multiGpuReadout is null)
            return;
        var pool = GpuAdapters.Pool;
        _multiGpuReadout.Text = string.Join("\n", MultiGpuDiagnostics.Lines(MultiGpuChoice.From(_settings), pool, GpuAdapters.FreeSystemMemory, 0, AiWorkerHost.LiveAiOwner(pool)));
    }

    // After the binding wrote the edited value back (the readout reads the settings copy).
    private void MultiGpuChanged() => Dispatcher.BeginInvoke(DispatcherPriority.Background, RefreshMultiGpuReadout);

    private CheckBox MultiGpuCheck(string content, string setting, string tip)
    {
        var check = new CheckBox { Content = content, ToolTip = tip };
        check.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding(setting));
        System.Windows.Automation.AutomationProperties.SetName(check, content);
        check.Click += (_, _) => MultiGpuChanged();
        return check;
    }

    private StackPanel MultiGpuRow(string label, string setting, List<AiChoice> choices, string tip)
    {
        var row = AiRow(label, setting, choices, tip);
        if (row.Children[^1] is ComboBox box)
            box.SelectionChanged += (_, _) => MultiGpuChanged();
        return row;
    }
}
