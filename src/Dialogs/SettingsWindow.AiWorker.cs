using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services;

namespace HandPegApp;

// ----- Settings > Export & Hardware > AI Worker (Pass 6.0B) -----
//
// The one home of the AI worker's settings, after GPU Preview Engine: AI on or off (AppSettings.AiWorkerEnabled), where models run
// (AiAdapter: Auto keeps frames on the Compositor GPU, never a secondary card on its own; NPU; Processor; or a card), the worker's memory
// cap (AiWorkerMemoryCapMb: Auto is a quarter of RAM within 1-8 GB), and the Smart Lasso and Studio Voice models. Bound to the window's
// settings copy like the rest of the page, saved with it; the worker picks them up at its next start (AiWorkerHost restarts it on change).

public partial class SettingsWindow
{
    /// <summary>A choice of a combo box: what it shows and the setting's value.</summary>
    private sealed record AiChoice(string Display, object Value);

    private static readonly int[] AiCapChoicesGb = [1, 2, 4, 6, 8, 12, 16];

    /// <summary>Adds the AI Worker section after the GPU Preview Engine rows (Export &amp; Hardware).</summary>
    private void InitializeAiWorker()
    {
        if (GpuDecodeThreadsBox.Parent is not FrameworkElement anchor || anchor.Parent is not Panel page)
            return;
        var at = page.Children.IndexOf(anchor) + 1;
        page.Children.Insert(at++, new TextBlock { Text = "AI Worker", Style = (Style)FindResource("SectionTitle") });

        var enabled = new CheckBox
        {
            Content = "AI features",
            ToolTip = "Smart Lasso, RIFE, voice cleanup and NPU captions, in their own process",
        };
        enabled.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding(nameof(AppSettings.AiWorkerEnabled)));
        System.Windows.Automation.AutomationProperties.SetName(enabled, "AI Features");
        page.Children.Insert(at++, enabled);

        var adapters = new List<AiChoice> { new("Auto (Recommended)", HardwareRoles.Auto), new("NPU", AppSettings.AiAdapterNpu), new("Processor", HardwareRoles.ProcessorOnly) };
        adapters.AddRange(GpuAdapters.All.Select(a => new AiChoice(a.Name, a.Index)));
        if (adapters.All(c => !Equals(c.Value, _settings.AiAdapter)))
            adapters.Add(new AiChoice(string.Create(CultureInfo.InvariantCulture, $"Card {_settings.AiAdapter}"), _settings.AiAdapter));
        page.Children.Insert(at++, AiRow("AI Adapter:", nameof(AppSettings.AiAdapter), adapters, "Where AI models run; Auto keeps frames on the Compositor GPU"));

        var physical = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var auto = AiWorkerPolicy.MemoryCapBytes(0, physical);
        var caps = new List<AiChoice> { new(string.Create(CultureInfo.InvariantCulture, $"Auto ({auto / (1L << 30)} GB)"), 0) };
        caps.AddRange(AiCapChoicesGb.Select(gb => new AiChoice(string.Create(CultureInfo.InvariantCulture, $"{gb} GB"), gb * 1024)));
        if (caps.All(c => !Equals(c.Value, _settings.AiWorkerMemoryCapMb)))
            caps.Add(new AiChoice(string.Create(CultureInfo.InvariantCulture, $"{_settings.AiWorkerMemoryCapMb} MB"), _settings.AiWorkerMemoryCapMb));
        page.Children.Insert(at++, AiRow("Memory Cap:", nameof(AppSettings.AiWorkerMemoryCapMb), caps, "Most memory the AI worker may use; over it, it restarts"));

        page.Children.Insert(at++, AiRow("Smart Lasso Model:", nameof(AppSettings.SmartLassoModel),
            [new("Auto (by card)", AppSettings.SmartLassoAuto), new("EdgeSAM", AppSettings.SmartLassoEdgeSam), new("SAM 2", AppSettings.SmartLassoSam2)],
            "Segmentation model; Auto picks by graphics card"));
        page.Children.Insert(at, AiRow("Studio Voice Model:", nameof(AppSettings.StudioVoiceModel),
            [new("Auto", AppSettings.VoiceModelAuto), new("Built-in", AppSettings.VoiceModelNative)],
            "DeepFilterNet3 once downloaded, else the built-in chain"));
    }

    // A labelled row with a combo box bound to the setting (the page's Row and FieldLabel styles).
    private StackPanel AiRow(string label, string setting, List<AiChoice> choices, string tip)
    {
        var row = new StackPanel { Style = (Style)FindResource("Row") };
        row.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("FieldLabel") });
        var box = new ComboBox { MinWidth = 210, Margin = new Thickness(0), DisplayMemberPath = nameof(AiChoice.Display), SelectedValuePath = nameof(AiChoice.Value), ItemsSource = choices, ToolTip = tip };
        box.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, new Binding(setting));
        System.Windows.Automation.AutomationProperties.SetName(box, label.TrimEnd(':'));
        row.Children.Add(box);
        return row;
    }
}
