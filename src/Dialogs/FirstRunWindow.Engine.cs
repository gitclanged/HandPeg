using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services;

namespace HandPegApp;

/// <summary>
/// What the compositor's Direct3D 12 device reported in its control block (ControlBlock 1536..1575, written by the worker's
/// Dx12Capabilities.Publish and, after the first frame, the DirectStorage lane). Read-only: nothing here changes the compositor.
/// </summary>
internal sealed record EngineReport(int FeatureLevel, int ShaderModel, int RaytracingTier, GpuRenderTier Tier, GpuCapabilityFlags Flags,
    int WaveLanesMin, int WaveLanesMax, string Device)
{
    public bool Has(GpuCapabilityFlags flag) => (Flags & flag) == flag;

    /// <summary>The report in <paramref name="control"/>, or null while no D3D12 device has written one.</summary>
    public static EngineReport? From(ref ControlBlock control, string device)
    {
        var level = Volatile.Read(ref control.FeatureLevel);
        return level == 0 ? null : new(level, control.ShaderModel, control.RaytracingTier, (GpuRenderTier)control.RenderTier,
            (GpuCapabilityFlags)Volatile.Read(ref control.CapabilityFlags), control.WaveLanesMin, control.WaveLanesMax, device.Trim());
    }
}

/// <summary>
/// What a probe worker answered: the backend it runs, its card, and the Direct3D 12 report (null from a D3D11 worker, which writes
/// none; that backend is retired by Pass 6.0A3).
/// </summary>
internal sealed record EngineCheck(EngineReport? Report, GpuRenderBackend Backend, string Device)
{
    /// <summary>A D3D12 worker's answer.</summary>
    public static EngineCheck Of(EngineReport report) => new(report, GpuRenderBackend.D3D12, report.Device);
}

/// <summary>One tile of the engine card: label, value, detail line, whether the feature is present, a tooltip of 12 words at most.</summary>
internal sealed record EngineBadge(string Label, string Value, string Detail, bool On, string Tip, string AutomationId);

/// <summary>A default the probed device recommends, and why (12 words at most).</summary>
internal sealed record EngineAdvice(string Setting, string Value, string Why);

// ----- First-run screen 2: the Direct3D 12 engine card -----
// A probe worker (CompositorClient on the compositor's adapter, no standby) is started from a pool thread with the estimate; the window
// reads the device's report from shared memory and closes it. The full hardware test waits for it so the two never share the GPU.
public partial class FirstRunWindow
{
    // Worker start, then one tiny frame so the DirectStorage lane reports, then a short wait for its bit.
    private const int EngineReadyMs = 5000, EngineFrameMs = 1500, EngineStreamMs = 1000;

    private Task _engineCheck = Task.CompletedTask;

    /// <summary>The last engine report shown (null before or without one; read by goldens).</summary>
    internal EngineReport? Engine => _engine?.Report;

    private EngineCheck? _engine;

    /// <summary>The card's name from a worker's message ("Qualcomm(R) Adreno(TM) X1-85 GPU, 73 shaders" names the Adreno).</summary>
    internal static string DeviceName(string message) => message.Split(", ", 2)[0].Trim();

    /// <summary>D3D_FEATURE_LEVEL as written: 0xc100 is "12_1".</summary>
    internal static string FeatureLevelText(int level) =>
        level <= 0 ? "None" : string.Create(CultureInfo.InvariantCulture, $"{(level >> 12) & 0xF}_{(level >> 8) & 0xF}");

    /// <summary>D3D_SHADER_MODEL as written: 0x66 is "6.6".</summary>
    internal static string ShaderModelText(int model) =>
        model <= 0 ? "None" : string.Create(CultureInfo.InvariantCulture, $"{model >> 4}.{model & 0xF}");

    /// <summary>The six capability tiles (pure, golden-tested).</summary>
    internal static IReadOnlyList<EngineBadge> EngineBadges(EngineReport report)
    {
        var bindless = report.Has(GpuCapabilityFlags.Bindless);
        var (rayValue, rayDetail) = report.Tier switch
        {
            GpuRenderTier.Dxr12 => ("DXR 1.2", "OMM + SER"),
            GpuRenderTier.RayQuery => ("DXR 1.1", "RayQuery"),
            GpuRenderTier.Compute => ("Compute", "Fallback"),
            _ => ("Off", "No D3D12 device"),
        };
        var streaming = report.Has(GpuCapabilityFlags.DirectStorageGpuDecompression);
        var decode = report.Has(GpuCapabilityFlags.VideoDecode);
        var (half, waves) = (report.Has(GpuCapabilityFlags.Native16BitShaderOps), report.Has(GpuCapabilityFlags.WaveOps));
        var lanes = report.WaveLanesMin <= 0 ? "Wave intrinsics"
            : report.WaveLanesMin == report.WaveLanesMax ? string.Create(CultureInfo.InvariantCulture, $"{report.WaveLanesMin} lanes")
            : string.Create(CultureInfo.InvariantCulture, $"{report.WaveLanesMin}-{report.WaveLanesMax} lanes");
        var (mathValue, mathDetail) = (half, waves) switch
        {
            (true, true) => ("FP16 + Waves", lanes),
            (true, false) => ("FP16", "No wave intrinsics"),
            (false, true) => ("Wave ops", lanes),
            _ => ("FP32", "Scalar math"),
        };
        var (uploadValue, uploadDetail, uploadOn, uploadTip) =
            report.Has(GpuCapabilityFlags.GpuUploadHeap) ? ("ReBAR", "GPU_UPLOAD heap", true, "CPU writes land straight in video memory, no staging copy")
            : report.Has(GpuCapabilityFlags.UnifiedMemory) ? ("Unified", "Shared memory", true, "One memory pool: uploads need no copy across a bus")
            : ("Staged", "Upload copies", false, "Uploads go through a staging copy; no Resizable BAR");

        return
        [
            new("Feature Level", $"{FeatureLevelText(report.FeatureLevel)} · SM {ShaderModelText(report.ShaderModel)}", bindless ? "Bindless (SM 6.6+)" : "Bound descriptors",
                bindless, bindless ? "Shader Model 6.6 bindless: every texture reachable without rebinding" : "Descriptors are bound per pass; no Shader Model 6.6 bindless",
                "EngineFeatureLevel"),
            new("Raytracing", rayValue, rayDetail, report.Tier >= GpuRenderTier.RayQuery, GpuRenderTiers.Tip(report.Tier), "EngineRaytracing"),
            new("GPU Streaming", streaming ? "DirectStorage" : "Copy queue", streaming ? "GDeflate on GPU" : "CPU decompression", streaming,
                streaming ? "Media packs stream to video memory, decompressed by the GPU" : "Packs decompress on the processor, then upload by copy queue",
                "EngineStreaming"),
            new("Video Decode", decode ? "D3D12 Video" : "Fallback", decode ? "Native decode" : "No native decoder", decode,
                decode ? "Video decodes straight into Direct3D 12 textures" : "No D3D12 video decoder; another decode path is used",
                "EngineVideoDecode"),
            new("Shader Math", mathValue, mathDetail, half && waves, "Half-precision math and wave intrinsics speed scopes and color passes", "EngineShaderMath"),
            new("Upload Heap", uploadValue, uploadDetail, uploadOn, uploadTip, "EngineUploadHeap"),
        ];
    }

    /// <summary>The performance defaults the device recommends, each with why (pure, golden-tested; the values are HandPeg's defaults).</summary>
    internal static IReadOnlyList<EngineAdvice> EngineAdviceFor(EngineReport report)
    {
        var warp = report.Has(GpuCapabilityFlags.Warp);
        var unified = report.Has(GpuCapabilityFlags.UnifiedMemory);
        var lean = warp || unified || report.Tier <= GpuRenderTier.Compute;
        return
        [
            new("Raytraced effects", $"Auto · {GpuRenderTiers.Label(report.Tier)}", report.Tier switch
            {
                GpuRenderTier.Dxr12 => "Hardware shadows, reflections and refraction at full quality",
                GpuRenderTier.RayQuery => "Hardware ray queries; alpha-masked planes skip micromaps",
                GpuRenderTier.Compute => "Compute approximation keeps every effect inside the frame budget",
                _ => "Drawn without raytraced lighting on this device",
            }),
            new("Dynamic Preview Scaling", "On", lean ? "Keeps playback smooth on a shared or software GPU" : "A safety net only; full resolution is expected here"),
            new("Hardware video decoding", "On", warp ? "No GPU decoder on WARP; files decode in software"
                : report.Has(GpuCapabilityFlags.VideoDecode) ? "Native D3D12 decode feeds the compositor directly" : "A working decoder is chosen per file"),
            new("GPU frame cache", "Auto", unified ? "Unified memory: a lean cache, one frame per parked source"
                : report.Has(GpuCapabilityFlags.GpuUploadHeap) ? "Scales with video memory; ReBAR writes straight into it" : "Scales with video memory, keeping headroom free"),
        ];
    }

    /// <summary>The status line above the tiles (pure): the card and its runtime, or what the check is doing.</summary>
    internal static string EngineStatus(EngineCheck? check, bool done) => check switch
    {
        null when !done => "Checking the compositor's Direct3D 12 device...",
        { Report: { } report } => string.Join("  ·  ", new[]
        {
            report.Device.Length > 0 ? report.Device : "Compositor GPU",
            report.Has(GpuCapabilityFlags.Warp) ? "WARP software device" : "",
            report.Has(GpuCapabilityFlags.AgilitySdk) ? "Agility SDK" : "",
        }.Where(part => part.Length > 0)),
        { Backend: GpuRenderBackend.D3D11 } => $"{(check.Device.Length > 0 ? check.Device : "Compositor GPU")}  ·  Direct3D 11 compositor: no D3D12 features to show; defaults stay on Auto.",
        _ => "The engine check did not answer; every default stays on Auto.",
    };

    // Starts the probe with the estimate (live windows only; goldens call ShowEngine themselves).
    private void StartEngineCheck()
    {
        ShowEngine(null, done: false);
        _engineCheck = CheckEngineAsync();
    }

    private async Task CheckEngineAsync()
    {
        var adapter = _saved.Compositor ?? -1;
        var token = _profileCancellation.Token;
        EngineCheck? check = null;
        try
        {
            // Pool thread: CreateProcess and the waits never block the window's thread.
            check = await Task.Run(() => ProbeEngine(adapter, token), CancellationToken.None);
        }
        finally
        {
            if (!_closed)
                ShowEngine(check, done: true);
        }
    }

    /// <summary>
    /// Starts a compositor worker on <paramref name="adapter"/> (-1 high-performance), waits for its device's report, draws one empty
    /// 64 x 36 frame so the DirectStorage lane reports too, and closes it. A D3D11 worker answers with its backend only. Null when the
    /// worker does not get ready in time or is cancelled.
    /// </summary>
    internal static EngineCheck? ProbeEngine(int adapter, CancellationToken token)
    {
        CompositorClient? client = null;
        try
        {
            client = new CompositorClient(adapter, keepStandby: false, announcesRecovery: false);
            var ready = Environment.TickCount64 + EngineReadyMs;
            while (client.State != CompositorWorkerState.Ready)
            {
                if (token.IsCancellationRequested || client.GaveUp || client.State is CompositorWorkerState.Failed or CompositorWorkerState.DeviceLost
                    || Environment.TickCount64 > ready)
                    return null;
                token.WaitHandle.WaitOne(25);
            }

            // The worker writes its backend and (D3D12 only) the report before Ready.
            var backend = (GpuRenderBackend)Volatile.Read(ref client.Memory.Control.RenderBackend);
            if (backend != GpuRenderBackend.D3D12)
                return new EngineCheck(null, backend, DeviceName(client.Message));

            var streamed = Environment.TickCount64 + EngineFrameMs + EngineStreamMs;
            do
            {
                client.ClearScene();
                ref var scene = ref client.Scene;
                (scene.CanvasWidth, scene.CanvasHeight, scene.OutputWidth, scene.OutputHeight, scene.ViewScale) = (64, 36, 64, 36, 1);
                client.WaitForFrame(client.Publish(), EngineFrameMs, token.WaitHandle);
                if ((Volatile.Read(ref client.Memory.Control.CapabilityFlags) & (long)GpuCapabilityFlags.DirectStorageGpuDecompression) != 0)
                    break;
            }
            while (!token.WaitHandle.WaitOne(100) && Environment.TickCount64 < streamed);

            if (token.IsCancellationRequested)
                return null;
            return EngineReport.From(ref client.Memory.Control, DeviceName(client.Message)) is { } report ? EngineCheck.Of(report) : new EngineCheck(null, backend, DeviceName(client.Message));
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppLog.Write("First run: the Direct3D 12 engine check failed", ex);
            return null;
        }
        finally
        {
            client?.Dispose();
        }
    }

    /// <summary>Fills the engine card: status, the six tiles and the recommended defaults (all hidden until a report exists).</summary>
    internal void ShowEngine(EngineCheck? check, bool done)
    {
        _engine = check;
        var report = check?.Report;
        EngineStatusText.Text = EngineStatus(check, done);
        EngineBadgesPanel.Children.Clear();
        EngineAdvicePanel.Children.Clear();
        var shown = report is null ? Visibility.Collapsed : Visibility.Visible;
        (EngineBadgesPanel.Visibility, EngineAdviceTitle.Visibility, EngineAdvicePanel.Visibility) = (shown, shown, shown);
        if (report is null)
            return;

        foreach (var badge in EngineBadges(report))
            EngineBadgesPanel.Children.Add(BadgeTile(badge));
        foreach (var advice in EngineAdviceFor(report))
            EngineAdvicePanel.Children.Add(AdviceRow(advice));
        UpdateMultiGpuSetup();
    }

    /// <summary>Last computed Multi-GPU &amp; AI overflow placement plan (read by goldens).</summary>
    internal AiPlacementPlan? MultiGpuPlan { get; private set; }

    private void MultiGpuOverflow_Changed(object sender, RoutedEventArgs e)
    {
        if (_initialized)
            UpdateMultiGpuSetup();
    }

    /// <summary>Updates Screen 2's Multi-GPU topology badge, summary, and opt-in overflow toggle availability.</summary>
    internal void UpdateMultiGpuSetup()
    {
        if (MultiGpuTopologyText is null || MultiGpuSummaryText is null)
            return;

        var plan = AiPlacement.Plan(
            _profile,
            MultiGpuOverflowBox.IsChecked == true,
            IgpuOverflowBox.IsChecked == true,
            _engine?.Report?.Flags ?? GpuCapabilityFlags.None);
        MultiGpuPlan = plan;
        MultiGpuTopologyText.Text = plan.TopologyLabel;
        MultiGpuSummaryText.Text = $"{plan.Summary}  ·  {plan.OverflowStatus}";
        MultiGpuOverflowBox.IsEnabled = plan.CanMultiGpuOverflow;
        IgpuOverflowBox.IsEnabled = plan.CanIgpuOverflow;
    }

    private static Border BadgeTile(EngineBadge badge)
    {
        static TextBlock Line(string text, double size, string brush, FontWeight weight)
        {
            var line = new TextBlock { Text = text, FontSize = size, FontWeight = weight, TextTrimming = TextTrimming.CharacterEllipsis };
            line.SetResourceReference(TextBlock.ForegroundProperty, brush);
            return line;
        }

        var tile = new Border
        {
            CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), Padding = new Thickness(8, 5, 8, 6), Margin = new Thickness(0, 0, 6, 6),
            ToolTip = badge.Tip,
            Child = new StackPanel
            {
                Children =
                {
                    Line(badge.Label, 10.5, "MutedTextBrush", FontWeights.Normal),
                    Line(badge.Value, 12.5, badge.On ? "TextBrush" : "MutedTextBrush", FontWeights.SemiBold),
                    Line(badge.Detail, 11, badge.On ? "AccentBrush" : "MutedTextBrush", FontWeights.Normal),
                },
            },
        };
        tile.SetResourceReference(Border.BackgroundProperty, "WellBrush");
        tile.SetResourceReference(Border.BorderBrushProperty, badge.On ? "AccentBrush" : "ControlBorderBrush");
        AutomationProperties.SetName(tile, $"{badge.Label}: {badge.Value}, {badge.Detail}");
        AutomationProperties.SetAutomationId(tile, badge.AutomationId);
        return tile;
    }

    private static TextBlock AdviceRow(EngineAdvice advice)
    {
        var row = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) };
        row.Inlines.Add(new Run(advice.Setting) { FontWeight = FontWeights.SemiBold });
        var value = new Run($"  {advice.Value}");
        value.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");
        row.Inlines.Add(value);
        var why = new Run($"  ·  {advice.Why}");
        why.SetResourceReference(TextElement.ForegroundProperty, "MutedTextBrush");
        row.Inlines.Add(why);
        AutomationProperties.SetName(row, $"{advice.Setting}: {advice.Value}. {advice.Why}");
        return row;
    }
}
