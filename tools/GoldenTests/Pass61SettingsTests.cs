using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Xml.Linq;
using HandPegApp;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services;
using HandPegApp.ViewModels;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.1 goldens. 61-settings-parity: every setting the Settings window bound before the regrouping is still bound (plus Multi-GPU
/// overflow toggles), each check box has one home, toggle pills &amp; section cards are styled, the 8 category tags stay, and removed duplicates
/// are gone. 61-settings-search-routing: sections in order, moved options, card-grouped runtime layout, in-place search row highlighting,
/// match counts, folded sections, and ShowTab routing. 61-first-run-dx12-card: DX12 engine card tiles, defaults, and off-thread probe.
/// 61-first-run-popover-ai-packs: chromeless DirectComposition popover post-Frame-1 launch, background FFmpeg->yt-dlp auto-download order,
/// Screen 1 Additional Dependencies &amp; AI Models picker with pure-C# pinning and local drop-ins, and Multi-GPU topology/overflow placement.
/// 61-dialog-microcopy-ratchet: zero >12-word literal tooltips across Settings, First-Run, DependencyPanel, and all dialogs.
/// </summary>
public static class Pass61SettingsTests
{
    private static readonly XNamespace Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    public static IEnumerable<GraphResult> All()
    {
        yield return Case("61-settings-parity", "# Settings keeps every setting through the Pass 6.1 regrouping: toggle pills, cards, each bound once per check box, the 8 category tags, no duplicate homes.", Parity);
        yield return Case("61-settings-search-routing", "# Settings' card-grouped sections, in-place search highlighting, name router, and a real window's search and routing.", SearchRouting);
        yield return Case("61-first-run-dx12-card", "# The first-run Direct3D 12 engine card: six capability tiles, the defaults they recommend, its probe off the window's thread.", Dx12Card);
        yield return Case("61-first-run-popover-ai-packs", "# First-Run chromeless DirectComposition popover, post-Frame-1 FFmpeg->yt-dlp auto-download, Screen 1 AI model packs & drop-ins, and Multi-GPU setup.", PopoverAndAiPacks);
        yield return Case("61-dialog-microcopy-ratchet", "# Concise UI Microcopy Law ratchet: every literal tooltip across Settings, First-Run, DependencyPanel, and all dialogs is <= 12 words.", DialogMicrocopyRatchet);
    }

    private static string F(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static int Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    // ----- 61-settings-parity -----

    // Every AppSettings property the window bound before Pass 6.1 (DefaultPresetChoice(s) and SmartRules are the view model's).
    private static readonly string[] BoundBefore =
    [
        "AllowUnpinnedDependencyUpdates", "AudioBufferMs", "AudioOutputDeviceId", "AudioSyncOffsetMs", "AutoDownloadAppUpdates", "AutoFallbackToSoftware",
        "AutoMarkVoiceTrack", "AutoOpenLayoutPane", "AutoToggleTimelineSnap", "AutoUpdateDependencies", "AutosaveEnabled", "AutosaveMinutes",
        "BackgroundEfficiencyMode", "BackgroundGpu", "BackgroundJobs", "BackgroundPriority", "BackgroundToolThreads", "BrowserCacheMegabytes",
        "BrowserIndexDelaySeconds", "BrowserIndexMaxFiles", "BrowserIndexNetwork", "BrowserIndexOnBattery", "BrowserPreviewFrames", "BrowserPreviewHeight",
        "CacheBrowserPreviews", "CacheTimelinePreviews", "CaptionAccelerator", "CheckAppUpdatesOnStartup", "ClearProjectProxiesOnExit", "CompositorGpuAdapter",
        "CursorLockedScrubPointer", "DeadAirCaptionMinGapSeconds", "DeadAirCaptionPadAfterSeconds", "DeadAirCaptionPadBeforeSeconds", "DeadAirMinSeconds",
        "DeadAirSource", "DeadAirThresholdDb", "DecodeGpuAdapter", "DefaultAudioBitrate", "DefaultAudioChannels", "DefaultAudioEncoder", "DefaultAudioSampleRate",
        "DefaultContainer", "DefaultCustomFramerate", "DefaultEncoderPreset", "DefaultFramerate", "DefaultMergeAudio", "DefaultNormalizeAudio",
        "DefaultOutputHeight", "DefaultOutputWidth", "DefaultRateControl", "DefaultTargetBitrate", "DefaultTenBit", "DefaultTransitionSeconds",
        "DefaultVerticalVideo", "DefaultVideoEncoder", "DefaultWebOptimized", "DefaultsOverrideStyles", "DevVerboseLogging", "DoubleClickResetsTo",
        "DownloadCacheSize", "DownloadFolder", "DynamicPreviewScaling", "EditLayersOnPlayer", "EnableExtraAnimations", "EnableIgpuOverflow", "EnableMomentumScrolling", "EnableMultiGpuOverflow", "FfmpegPath",
        "FfmpegReleaseUrl", "FfprobePath", "FinishedTaskSeconds", "FollowWindowsDpiScaling", "FullyPortableProjectSave", "GenerateHoverPreviews",
        "GpuDecodeThreads", "GpuFrameCacheMb", "HardwareDecodeAdapter", "HoverPreviewScale", "KeepDownloadsUsedByProjects", "KeepOpenTabsOnClose",
        "KeybindPreset", "LayerThumbnailCount", "MissingDrivesCountAsDeleted", "NewClipSizing", "NotifyIndexingDone", "NotifyOnEncodeComplete",
        "PanTimelineWhenNotZoomed", "PauseBackgroundWhileExporting", "PauseBackgroundWhilePlaying", "PauseProxiesWhilePlaying", "PerTabWindowLayouts",
        "PlayerHardwareAcceleration", "PresetBarLocation", "PromptToSaveOnExit", "ProxyCacheGigabytes", "ProxyCodec", "ProxyEncoder", "ProxyHeavyIFrameSeconds",
        "ProxyLocation", "ProxyTier", "PurgeDelaySeconds", "PurgeMissingAtStartup", "PurgeProxiesOfDeletedFiles", "ReservedCores", "RestoreProjectWorkspaceOnOpen",
        "RippleAllTracks", "SaveTargetSizeInPresets", "SavedProjectDownloads", "ScrollbarThickness", "SendCrashReports", "ShowAdvancedPlayback",
        "ShowBackgroundTasks", "ShowBeatGrid", "ShowBuiltInMaskEffectLanes", "ShowClipFilmstrips", "ShowClipGainLines", "ShowClipKeyframes", "ShowClipWaveforms",
        "ShowCommandPreviewTab", "ShowCreatorHotbar", "ShowExplorerThumbnails", "ShowIFrames", "ShowMotionPath", "ShowProjectPreviews", "ShowSquisher",
        "ShowTimelineEffectLanes", "ShowTimelineThumbnails", "ShowTimelineUndoRedo", "ShowTimelineWaveform", "SnapClips", "SnapLayoutGuides",
        "SnapTimelineToIFrames", "SnapToBeats", "SoloIsExclusive", "SplashPresetCount", "SponsorBlockInteraction", "SponsorBlockIntro", "SponsorBlockMode",
        "SponsorBlockOutro", "SponsorBlockSelfPromo", "SponsorBlockSponsor", "SquisherEncoderPreset", "SquisherManualPreset", "SquisherOffsetMb",
        "SquisherPresetCount", "StartWithChapterMarkers", "StartWithChaptersAtCuts", "StartWithSnapToIFrames", "StartupWindowSize", "Theme",
        "ThumbnailIntervalSeconds", "TimelineCacheMegabytes", "TimelineFollowsPlayhead", "TimelineMagnetism", "TrimLongVodsOnBundle", "UiScalePercent",
        "UseFfmpegForOlderNvidiaDrivers", "UseVad", "VadMinSilenceMs", "VadMinSpeechMs", "VadSpeechPadMs", "VadThreshold", "WatchedCaptureFolder",
        "WhisperBeamSize", "WhisperBestOf", "WhisperDefaultLanguage", "WhisperPath", "WhisperReleaseUrl", "WhisperTemperature", "WhisperTemperatureFallback",
        "WhisperThreads", "YtDlpCookieSource", "YtDlpCookiesFilePath", "YtDlpPath", "YtDlpReleaseUrl",
    ];

    private static readonly string[] ViewModelBound = ["DefaultPresetChoice", "DefaultPresetChoices", "SmartRules"];

    // The settings the code-behind fills into a box instead of a binding (SettingsWindow.SetInCode): their boxes must still exist.
    private static readonly string[] FilledInCode =
    [
        "TimeFormatBox", "DroppedClipsBox", "DecodeAdapterBox", "BackgroundJobsBox", "ReservedCoresBox", "BackgroundGpuBox", "BackgroundThreadsBox",
        "WhisperThreadsBox", "WhisperModelBox", "DefaultLanguageBox", "DefaultVideoBox", "DefaultAudioBox", "DefaultBitrateBox", "DefaultContainerBox",
        "DefaultRateControlBox", "DefaultFramerateBox", "DefaultMergeBox", "DefaultQualityBox",
    ];

    private static readonly (string Header, string Tag)[] Categories =
    [
        ("General", "General"), ("Timeline & Player", "TimelinePlayer"), ("Preview & Cache", "PreviewCache"), ("Export & Hardware", "ExportHardware"),
        ("Auto-Captions", "AutoCaptions"), ("Automation & Drop Targets", "Automation"), ("Keybinds & Lightning Dial", "Keybinds"), ("Tools & Backup", "Tools"),
    ];

    private static string SettingsXaml => SourceProbe.Src("Dialogs", "SettingsWindow.xaml");

    private static void Parity(Action<bool, string> expect)
    {
        var xaml = SettingsXaml;
        var bound = Regex.Matches(xaml, @"\{Binding (?:Path=)?([A-Za-z][A-Za-z0-9]*)").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var lost = BoundBefore.Concat(ViewModelBound).Where(name => !bound.Contains(name)).ToList();
        expect(lost.Count == 0, F($"all {BoundBefore.Length} settings and {ViewModelBound.Length} view-model lists bound before Pass 6.1 are still bound{(lost.Count == 0 ? "" : ": lost " + string.Join(", ", lost))}"));
        var missing = BoundBefore.Where(name => typeof(AppSettings).GetProperty(name) is null)
            .Concat(ViewModelBound.Where(name => typeof(MainViewModel).GetProperty(name) is null)).ToList();
        expect(missing.Count == 0, "each is a real property (AppSettings, or the view model's preset lists and rules)" + (missing.Count == 0 ? "" : ": " + string.Join(", ", missing)));
        var unnamed = FilledInCode.Where(name => !xaml.Contains($"x:Name=\"{name}\"", StringComparison.Ordinal)).ToList();
        expect(unnamed.Count == 0, "the boxes the code fills in (time format, dropped clips, cores, encoders, ...) are all still there" + (unnamed.Count == 0 ? "" : ": " + string.Join(", ", unnamed)));

        var doc = XDocument.Parse(xaml);
        var twice = doc.Descendants(Wpf + "CheckBox").Select(c => (string?)c.Attribute("IsChecked") ?? "")
            .Where(b => b.StartsWith("{Binding ", StringComparison.Ordinal) && !b.Contains("ElementName", StringComparison.Ordinal))
            .GroupBy(b => b).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        expect(twice.Count == 0, "no setting has two check boxes (one canonical home each; Default to Vertical Video lives with the default output size)" + (twice.Count == 0 ? "" : ": " + string.Join(", ", twice)));

        var tabs = doc.Descendants(Wpf + "TabItem").Select(t => ((string?)t.Attribute("Header") ?? "", (string?)t.Attribute("Tag") ?? "")).ToList();
        expect(tabs.SequenceEqual(Categories), "the 8 categories keep their headers and tags in order (other windows' messages name them): " + string.Join(", ", tabs.Select(t => t.Item1)));
        expect(!xaml.Contains("UpdateDependenciesButton", StringComparison.Ordinal) && !xaml.Contains("DependencyStatusRow", StringComparison.Ordinal)
               && !xaml.Contains("ManageDependencies_Click", StringComparison.Ordinal) && !xaml.Contains("Content=\"Default to Vertical Video\"", StringComparison.Ordinal),
            "General's duplicates are gone: Update Dependencies (Tools & Backup's panel installs and updates) and Default to Vertical Video");
        var code = string.Join("\n", new[] { "SettingsWindow.xaml.cs", "SettingsWindow.Stage.cs" }.Select(f => SourceProbe.Src("Dialogs", f)));
        expect(!code.Contains("UpdateDependencies_Click", StringComparison.Ordinal) && !code.Contains("ShowDependencyMessage", StringComparison.Ordinal)
               && !code.Contains("OptionMirrors", StringComparison.Ordinal),
            "their handlers went with them, and the per-option mirror table (the Canvas options have a section of their own)");
        expect(xaml.Contains("x:Name=\"pillTrack\"", StringComparison.Ordinal) && xaml.Contains("x:Key=\"SectionCard\"", StringComparison.Ordinal)
               && xaml.Contains("x:Key=\"OptionRowHost\"", StringComparison.Ordinal) && xaml.Contains("IsSearchMatch", StringComparison.Ordinal),
            "3-pane Settings styles: toggle pill CheckBox template, card-grouped SectionCard surface, and in-place OptionRowHost search highlight");
    }

    // ----- 61-settings-search-routing -----

    private static readonly Dictionary<string, string[]> Sections = new()
    {
        ["General"] = ["About HandPeg", "Appearance", "Workspace", "Projects and saving", "Diagnostics", "Help"],
        ["TimelinePlayer"] = ["Timeline display", "Editing", "Snapping", "Navigation", "A new window starts with", "Hover previews", "Player", "Canvas", "Audio playback"],
        ["PreviewCache"] = ["Media browser", "Downloads", "SponsorBlock", "Proxies", "Caches"],
        ["ExportHardware"] = ["Default encoding settings", "When an encode finishes", "Hardware encoding", "GPU & NPU Roles", "GPU Preview Engine", "Performance"],
        ["AutoCaptions"] = ["Speech model", "Voice track", "Decoding", "Silence detection (VAD)", "Remove Dead Air", "Default caption style"],
        ["Automation"] = ["Smart rules", "Drag & drop overlay", "Social Sharing Squisher"],
        ["Keybinds"] = ["Lightning Dial", "Keybinds"],
        ["Tools"] = ["Dependencies", "Backup and export"],
    };

    private static readonly (string Setting, string Tag, string Section)[] Moved =
    [
        ("CheckAppUpdatesOnStartup", "General", "About HandPeg"), ("ShowCommandPreviewTab", "General", "Workspace"), ("PresetBarLocation", "General", "Workspace"),
        ("PerTabWindowLayouts", "General", "Workspace"), ("StartupWindowSize", "General", "Workspace"),
        ("ShowClipFilmstrips", "TimelinePlayer", "Timeline display"), ("RippleAllTracks", "TimelinePlayer", "Editing"), ("SnapClips", "TimelinePlayer", "Snapping"),
        ("SnapTimelineToIFrames", "TimelinePlayer", "Snapping"), ("CursorLockedScrubPointer", "TimelinePlayer", "Navigation"),
        ("EnableMomentumScrolling", "TimelinePlayer", "Navigation"), ("StartWithSnapToIFrames", "TimelinePlayer", "A new window starts with"),
        ("NewClipSizing", "TimelinePlayer", "Canvas"), ("ShowMotionPath", "TimelinePlayer", "Canvas"), ("SnapLayoutGuides", "TimelinePlayer", "Canvas"),
        ("SponsorBlockMode", "PreviewCache", "SponsorBlock"), ("SponsorBlockSponsor", "PreviewCache", "SponsorBlock"),
        ("AutoFallbackToSoftware", "ExportHardware", "Hardware encoding"), ("DefaultVerticalVideo", "ExportHardware", "Default encoding settings"),
        ("SmartRules", "Automation", "Smart rules"),
        ("AutoUpdateDependencies", "Tools", "Dependencies"), ("AllowUnpinnedDependencyUpdates", "Tools", "Dependencies"),
        ("UseFfmpegForOlderNvidiaDrivers", "Tools", "Dependencies"),
    ];

    private static void SearchRouting(Action<bool, string> expect)
    {
        var doc = XDocument.Parse(SettingsXaml);
        var homes = new Dictionary<string, (string Tag, string Section)>(StringComparer.Ordinal);
        foreach (var tab in doc.Descendants(Wpf + "TabItem"))
        {
            var tag = (string?)tab.Attribute("Tag") ?? "";
            var panel = tab.Elements(Wpf + "StackPanel").FirstOrDefault();
            var titles = new List<string>();
            var section = "";
            foreach (var option in panel?.Elements() ?? [])
            {
                if (option.Name == Wpf + "TextBlock" && (string?)option.Attribute("Style") == "{StaticResource SectionTitle}")
                {
                    section = (string?)option.Attribute("Text") ?? "";
                    titles.Add(section);
                    continue;
                }

                foreach (Match bound in Regex.Matches(option.ToString(), @"\{Binding (?:Path=)?([A-Za-z][A-Za-z0-9]*)"))
                    homes.TryAdd(bound.Groups[1].Value, (tag, section));
            }

            expect(Sections.TryGetValue(tag, out var wanted) && titles.SequenceEqual(wanted), F($"{tag}: {string.Join(" | ", titles)}"));
        }

        foreach (var (setting, tag, section) in Moved)
            expect(homes.TryGetValue(setting, out var home) && home == (tag, section), F($"{setting} is under {tag} > {section}"));

        (string Name, SettingsCategory Category)[] routes =
        [
            ("Timeline", SettingsCategory.TimelinePlayer), ("Preview", SettingsCategory.PreviewCache), ("Keybinds", SettingsCategory.Keybinds),
            ("Tools", SettingsCategory.Tools), ("PreviewCache", SettingsCategory.PreviewCache), ("exporthardware", SettingsCategory.ExportHardware),
            ("Export", SettingsCategory.ExportHardware), ("Lightning Dial", SettingsCategory.Keybinds), ("Captions", SettingsCategory.AutoCaptions),
            ("Squisher", SettingsCategory.Automation), ("Help", SettingsCategory.General), ("", SettingsCategory.None), ("Nope", SettingsCategory.None),
            ("4", SettingsCategory.None), ("None", SettingsCategory.None),
        ];
        var wrong = routes.Where(r => SettingsWindow.CategoryNamed(r.Name) != r.Category).Select(r => $"\"{r.Name}\" -> {SettingsWindow.CategoryNamed(r.Name)}").ToList();
        expect(wrong.Count == 0, "the name router: pane menus' Timeline and Preview, the key map's Keybinds, enum ids in any case, prefixes; unknown names and numbers route nowhere" + (wrong.Count == 0 ? "" : ": " + string.Join(", ", wrong)));

        // A real window (not shown): its search over the new sections, and routing to categories. Its App.xaml resources are stand-ins
        // while it is made (the goldens never load App.xaml), as the track-filters dialog's golden does.
        var resources = EnsureApplication().Resources;
        var standIns = new List<string>();
        foreach (var (key, value) in new (string, object)[]
                 {
                     ("CaptionBarHeight", 26.0), ("CaptionButton", new Style(typeof(Button))), ("CaptionCloseButton", new Style(typeof(Button))),
                     ("ValueBox", new Style(typeof(TextBox))),
                 })
        {
            if (!resources.Contains(key))
            {
                resources[key] = value;
                standIns.Add(key);
            }
        }

        SettingsWindow window;
        try
        {
            window = new SettingsWindow(new MainViewModel());
        }
        finally
        {
            foreach (var key in standIns)
                resources.Remove(key);
        }

        try
        {
            List<string> Visible() => window.SettingsTabs.Items.OfType<TabItem>().Where(t => t.Visibility == Visibility.Visible).Select(t => (string)t.Tag).ToList();
            string Selected() => (window.SettingsTabs.SelectedItem as TabItem)?.Tag as string ?? "";
            TextBlock Title(string text) => LogicalTreeHelper.GetChildren(Panel(window, "PreviewCache")).OfType<TextBlock>().Concat(LogicalTreeHelper.GetChildren(Panel(window, "General")).OfType<TextBlock>())
                .First(t => t.Text == text);

            expect(Selected() == "General" && Visible().Count == 8, "the window opens on General with all 8 categories");
            var generalCards = LogicalTreeHelper.GetChildren(Panel(window, "General")).OfType<Border>().Count(b => Equals(b.Tag, "SettingsSectionCard"));
            expect(generalCards == Sections["General"].Length, F($"General's {Sections["General"].Length} sections are grouped into {generalCards} visual inspector cards"));

            window.SearchBox.Text = "SponsorBlock";
            var sponsorHighlights = window.HighlightedSearchRows.Count;
            var sponsorMatches = window.SearchMatchCount;
            var sponsorTagged = window.HighlightedSearchRows.All(SettingsWindow.GetIsSearchMatch);
            expect(Visible().SequenceEqual(["PreviewCache"]) && Selected() == "PreviewCache" && Title("SponsorBlock").Visibility == Visibility.Visible
                   && Title("Caches").Visibility == Visibility.Collapsed && sponsorMatches > 0 && sponsorHighlights == sponsorMatches && sponsorTagged
                   && window.ClearSearchButton.Visibility == Visibility.Visible && window.SearchMatchCountText.Visibility == Visibility.Visible,
                F($"\"SponsorBlock\": only Preview & Cache is left, selected in place of hidden General, SponsorBlock shown and Caches hidden, {sponsorMatches} rows highlighted in-place ({string.Join(", ", Visible())})"));
            window.SearchBox.Text = "Quick-Start";
            expect(Visible().Contains("General") && !Visible().Contains("Keybinds") && Title("Help").Visibility == Visibility.Visible && window.SearchMatchCount > 0,
                "\"Quick-Start\": the tour is found under General > Help, no longer under Keybinds");
            var advanced = window.AdvancedToolsExpander;
            window.SearchBox.Text = "yt-dlp.exe";
            var opened = advanced.IsExpanded && Visible().Contains("Tools") && window.HighlightedSearchRows.Count > 0;
            window.SearchBox.Text = "";
            expect(opened && !advanced.IsExpanded && Visible().Count == 8 && Title("Caches").Visibility == Visibility.Visible
                   && window.SearchMatchCount == 0 && window.HighlightedSearchRows.Count == 0
                   && window.ClearSearchButton.Visibility == Visibility.Collapsed && window.SearchMatchCountText.Visibility == Visibility.Collapsed,
                "\"yt-dlp.exe\" opens Tools & Backup's folded Advanced section with in-place highlights; clearing search resets folds, highlights, and shows all categories");

            window.ShowTab("Preview");
            var preview = Selected();
            window.ShowTab("Keybinds");
            var keys = Selected();
            window.ShowTab("Nope");
            expect(preview == "PreviewCache" && keys == "Keybinds" && Selected() == "Keybinds" && window.CategoryRail.SelectedIndex == window.SettingsTabs.SelectedIndex,
                "ShowTab routes the Media pane's \"Preview\" and the key map's \"Keybinds\", ignores an unknown name, and the rail follows the selection");
        }
        finally
        {
            window.Close();
        }
    }

    private static Panel Panel(SettingsWindow window, string tag)
    {
        var tab = window.SettingsTabs.Items.OfType<TabItem>().First(t => (string)t.Tag == tag);
        return (Panel)(tab.Content is ScrollViewer scroller ? scroller.Content : tab.Content);
    }

    // ----- 61-first-run-dx12-card -----

    private const GpuCapabilityFlags Common = GpuCapabilityFlags.AsyncCompute | GpuCapabilityFlags.EnhancedBarriers | GpuCapabilityFlags.RenderPasses;

    // The Desktop's RX 7900 XTX as the worker reports it, the XPS 13's Adreno, and WARP.
    private static readonly EngineReport Desktop = new(0xc200, 0x69, 12, GpuRenderTier.Dxr12,
        Common | GpuCapabilityFlags.Bindless | GpuCapabilityFlags.Native16BitShaderOps | GpuCapabilityFlags.WaveOps | GpuCapabilityFlags.GpuUploadHeap
        | GpuCapabilityFlags.VideoDecode | GpuCapabilityFlags.DirectStorageGpuDecompression | GpuCapabilityFlags.AgilitySdk | GpuCapabilityFlags.RayQuery
        | GpuCapabilityFlags.OpacityMicromaps | GpuCapabilityFlags.ShaderExecutionReordering, 32, 64, "AMD Radeon RX 7900 XTX");

    private static readonly EngineReport Adreno = new(0xc100, 0x66, 0, GpuRenderTier.Compute,
        Common | GpuCapabilityFlags.Bindless | GpuCapabilityFlags.WaveOps | GpuCapabilityFlags.UnifiedMemory | GpuCapabilityFlags.Arm64 | GpuCapabilityFlags.VideoDecode,
        64, 64, "Qualcomm(R) Adreno(TM) X1-85 GPU");

    private static readonly EngineReport Warp = new(0xc100, 0x66, 0, GpuRenderTier.Compute,
        Common | GpuCapabilityFlags.Warp | GpuCapabilityFlags.Native16BitShaderOps | GpuCapabilityFlags.WaveOps, 4, 4, "Microsoft Basic Render Driver");

    private static string Tiles(EngineReport report) => string.Join(" | ", FirstRunWindow.EngineBadges(report).Select(b => $"{b.Label}: {b.Value} ({b.Detail}){(b.On ? " +" : "")}"));

    private static void Dx12Card(Action<bool, string> expect, System.Text.StringBuilder text)
    {
        expect(FirstRunWindow.FeatureLevelText(0xc200) == "12_2" && FirstRunWindow.FeatureLevelText(0xc100) == "12_1" && FirstRunWindow.FeatureLevelText(0xb000) == "11_0"
               && FirstRunWindow.FeatureLevelText(0) == "None" && FirstRunWindow.ShaderModelText(0x66) == "6.6" && FirstRunWindow.ShaderModelText(0x69) == "6.9",
            "feature levels read as 12_2, 12_1, 11_0 (None for 0); shader models as 6.6 and 6.9");

        foreach (var (name, report) in new[] { ("Desktop", Desktop), ("XPS 13", Adreno), ("WARP", Warp) })
        {
            text.Append("   ").Append(name).Append(": ").Append(Tiles(report)).Append('\n');
            foreach (var advice in FirstRunWindow.EngineAdviceFor(report))
                text.Append("      ").Append(advice.Setting).Append(" = ").Append(advice.Value).Append(": ").Append(advice.Why).Append('\n');
            text.Append("      status: ").Append(FirstRunWindow.EngineStatus(EngineCheck.Of(report), done: true)).Append('\n');
        }

        var desktop = FirstRunWindow.EngineBadges(Desktop);
        expect(desktop.Select(b => b.Value).SequenceEqual(["12_2 · SM 6.9", "DXR 1.2", "DirectStorage", "D3D12 Video", "FP16 + Waves", "ReBAR"]) && desktop.All(b => b.On)
               && desktop[1].Detail == "OMM + SER" && desktop[2].Detail == "GDeflate on GPU" && desktop[4].Detail == "32-64 lanes",
            "the Desktop: 12_2 bindless, DXR 1.2 (OMM + SER), DirectStorage with GDeflate on the GPU, native D3D12 video, FP16 + waves (32-64 lanes), ReBAR: every tile lit");
        var adreno = FirstRunWindow.EngineBadges(Adreno);
        expect(adreno[1] is { Value: "Compute", On: false } && adreno[2] is { Value: "Copy queue", On: false } && adreno[4] is { Value: "Wave ops", Detail: "64 lanes", On: false }
               && adreno[5] is { Value: "Unified", On: true } && adreno[0].On,
            "the XPS 13: compute fallback, copy-queue streaming and wave ops unlit; unified memory and bindless lit");
        expect(FirstRunWindow.EngineAdviceFor(Desktop)[0].Value == "Auto · DXR 1.2" && FirstRunWindow.EngineAdviceFor(Adreno)[0].Value == "Auto · Compute"
               && FirstRunWindow.EngineAdviceFor(Desktop)[1].Why.StartsWith("A safety net", StringComparison.Ordinal)
               && FirstRunWindow.EngineAdviceFor(Adreno)[1].Why.Contains("shared or software GPU", StringComparison.Ordinal)
               && FirstRunWindow.EngineAdviceFor(Adreno)[3].Why.StartsWith("Unified memory", StringComparison.Ordinal)
               && FirstRunWindow.EngineAdviceFor(Warp)[2].Why.Contains("WARP", StringComparison.Ordinal)
               && FirstRunWindow.EngineStatus(EngineCheck.Of(Warp), done: true).Contains("WARP software device", StringComparison.Ordinal),
            "the advice follows the device: raytraced effects at its rung, preview scaling a safety net on the big card and the lifeline on shared or software GPUs, a lean cache on unified memory, software decoding on WARP");

        var copy = FirstRunWindow.EngineBadges(Desktop).Concat(FirstRunWindow.EngineBadges(Adreno)).Concat(FirstRunWindow.EngineBadges(Warp)).ToList();
        var advices = new[] { Desktop, Adreno, Warp }.SelectMany(FirstRunWindow.EngineAdviceFor).ToList();
        var wordy = copy.Where(b => Words(b.Tip) > 12 || Words(b.Label) > 4).Select(b => b.Label)
            .Concat(advices.Where(a => Words(a.Why) > 12 || Words(a.Setting) > 4).Select(a => a.Setting)).Distinct().ToList();
        expect(wordy.Count == 0, "every tile label and setting is 4 words at most, every tooltip and reason 12 at most (Concise UI Microcopy Law)" + (wordy.Count == 0 ? "" : ": " + string.Join(", ", wordy)));
        var d3d11 = FirstRunWindow.EngineStatus(new EngineCheck(null, GpuRenderBackend.D3D11, "Qualcomm(R) Adreno(TM) X1-85 GPU"), done: true);
        expect(FirstRunWindow.EngineStatus(null, done: false).StartsWith("Checking", StringComparison.Ordinal) && FirstRunWindow.EngineStatus(null, done: true).Contains("Auto", StringComparison.Ordinal)
               && d3d11 == "Qualcomm(R) Adreno(TM) X1-85 GPU  ·  Direct3D 11 compositor: no D3D12 features to show; defaults stay on Auto."
               && FirstRunWindow.DeviceName("Qualcomm(R) Adreno(TM) X1-85 GPU, 73 shaders") == "Qualcomm(R) Adreno(TM) X1-85 GPU",
            "before a report the card says it is checking; with none, that every default stays on Auto; a D3D11 worker (until Pass 6.0A3) is named as one, by its card");

        var engine = SourceProbe.Src("Dialogs", "FirstRunWindow.Engine.cs");
        string[] forbidden = ["GpuAdapters.", "DxCore", "Dx12Device", "D3D12CreateDevice", "Dx12Capabilities.Probe", "MediaFoundation."];
        expect(!forbidden.Any(f => engine.Contains(f, StringComparison.Ordinal))
               && SourceProbe.Member(engine, "private async Task CheckEngineAsync()").Contains("await Task.Run(() => ProbeEngine(adapter, token), CancellationToken.None);", StringComparison.Ordinal)
               && SourceProbe.Member(engine, "internal static EngineCheck? ProbeEngine(").Contains("new CompositorClient(adapter, keepStandby: false, announcesRecovery: false)", StringComparison.Ordinal)
               && SourceProbe.Member(engine, "internal static EngineCheck? ProbeEngine(").Contains("client?.Dispose();", StringComparison.Ordinal),
            "the probe makes no device in the window's process: a no-standby compositor worker started from a pool thread, always closed");
        var profile = SourceProbe.Member(SourceProbe.Src("Dialogs", "FirstRunWindow.Profile.cs"), "private async Task MeasureFullyAsync()");
        var code = SourceProbe.Src("Dialogs", "FirstRunWindow.xaml.cs");
        expect(SourceProbe.InOrder(profile, "await _estimate;", "await Task.WhenAny(_engineCheck);", "Task.Run(() => HardwareBenchmarkService.RunAsync(progress, token), CancellationToken.None)")
               && SourceProbe.InOrder(SourceProbe.Member(code, "private void StartLiveWork()"), "StartProfile();", "StartEngineCheck();"),
            "the check starts with the estimate (live windows only) and the full test waits for it, never failing with it");

        var window = new FirstRunWindow(live: false);
        try
        {
            var idle = window.EngineBadgesPanel.Visibility == Visibility.Collapsed && window.EngineAdvicePanel.Visibility == Visibility.Collapsed;
            window.ShowEngine(EngineCheck.Of(Desktop), done: true);
            var tiles = window.EngineBadgesPanel.Children.OfType<FrameworkElement>().ToList();
            expect(idle && tiles.Count == 6 && window.EngineAdvicePanel.Children.Count == 4 && window.EngineBadgesPanel.Visibility == Visibility.Visible
                   && AutomationProperties.GetAutomationId(tiles[1]) == "EngineRaytracing" && AutomationProperties.GetName(tiles[1]) == "Raytracing: DXR 1.2, OMM + SER"
                   && (string?)tiles[2].ToolTip == "Media packs stream to video memory, decompressed by the GPU" && window.Engine == Desktop
                   && window.EngineStatusText.Text == "AMD Radeon RX 7900 XTX  ·  Agility SDK",
                "a window without workers keeps the tiles collapsed; given the Desktop's report: six named tiles with tooltips, four defaults, the card and its runtime");
            window.ShowEngine(null, done: true);
            expect(window.EngineBadgesPanel.Children.Count == 0 && window.EngineAdviceTitle.Visibility == Visibility.Collapsed,
                "a failed check clears the tiles and the defaults again");
        }
        finally
        {
            window.Close();
        }

        // This PC's real device (the golden host runs the compositor worker as HandPeg.exe does): printed, never written into the golden.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var real = FirstRunWindow.ProbeEngine(-1, CancellationToken.None);
        Console.WriteLine(real switch
        {
            null => "        this PC's engine check gave no answer",
            { Report: { } device } => F($"        this PC's engine ({clock.ElapsedMilliseconds} ms): {device.Device}: {Tiles(device)}"),
            _ => F($"        this PC's engine ({clock.ElapsedMilliseconds} ms): {real.Device} on a {real.Backend} worker, no D3D12 report"),
        });
        expect(real is { Report: { FeatureLevel: >= 0xb000, Tier: not GpuRenderTier.Unknown } } or { Report: null, Backend: GpuRenderBackend.D3D11 },
            "this PC's probe worker answers: a Direct3D 12 report (feature level 11_0 or higher, a raytracing rung), or its D3D11 backend until Pass 6.0A3 retires it");
    }

    // ----- 61-first-run-popover-ai-packs -----

    private static void PopoverAndAiPacks(Action<bool, string> expect)
    {
        // 1. Chromeless floating DirectComposition popover & post-Frame-1 startup hook (never blocks Frame 1).
        var firstRunXaml = SourceProbe.Src("Dialogs", "FirstRunWindow.xaml");
        var firstRunCode = SourceProbe.Src("Dialogs", "FirstRunWindow.xaml.cs");
        var appCode = SourceProbe.Src("App.xaml.cs");
        expect(firstRunXaml.Contains("WindowStyle=\"None\"", StringComparison.Ordinal) && firstRunXaml.Contains("<WindowChrome ", StringComparison.Ordinal)
               && firstRunCode.Contains("ThemeManager.ApplyPopoverBackdrop(this);", StringComparison.Ordinal)
               && firstRunCode.Contains("WindowFrame.FrameHook", StringComparison.Ordinal),
            "FirstRunWindow renders as a chromeless floating DirectComposition popover (WindowStyle=None, WindowChrome, FrameHook, ApplyPopoverBackdrop)");
        var onStartup = SourceProbe.Member(appCode, "protected override void OnStartup(");
        var postFrame1 = SourceProbe.Member(appCode, "internal static void StartPostFrame1Startup(");
        expect(!onStartup.Contains("new FirstRunWindow().ShowDialog()", StringComparison.Ordinal)
               && SourceProbe.InOrder(onStartup, "base.OnStartup(e);", "StartPostFrame1Startup(main);", "main.ContentRendered += onRendered;")
               && SourceProbe.InOrder(postFrame1, "DependencyUpdater.StartBackgroundCoreAutoDownload()", "FirstRunWindow.ShowFloatingOver(owner);"),
            "App.OnStartup never blocks Frame 1: after ContentRendered, StartPostFrame1Startup auto-starts background core downloads and floats FirstRunWindow");

        // 2. Immediate background core auto-download: strict sequential order FFmpeg first, then yt-dlp; skips installed/custom; never throws offline.
        var installedOrder = new List<string>();
        var coreStates = new Dictionary<string, DependencyState>
        {
            [DependencyUpdater.Ffmpeg] = DependencyState.Missing,
            [DependencyUpdater.YtDlp] = DependencyState.Missing,
        };
        var events = new List<CoreAutoDownloadProgress>();
        var progress = new SyncProgress<CoreAutoDownloadProgress>(events.Add);
        var done = DependencyUpdater.RunCoreAutoDownloadAsync(
            (tool, _, _) => { installedOrder.Add(tool); coreStates[tool] = DependencyState.Installed; return Task.FromResult(true); },
            tool => coreStates[tool],
            progress,
            CancellationToken.None).GetAwaiter().GetResult();
        expect(DependencyUpdater.CoreAutoDownloadOrder.SequenceEqual([DependencyUpdater.Ffmpeg, DependencyUpdater.YtDlp])
               && installedOrder.SequenceEqual([DependencyUpdater.Ffmpeg, DependencyUpdater.YtDlp])
               && done.SequenceEqual([DependencyUpdater.Ffmpeg, DependencyUpdater.YtDlp])
               && events.Any(e => e.Active && e.Tool == DependencyUpdater.Ffmpeg)
               && events.Any(e => e.Active && e.Tool == DependencyUpdater.YtDlp)
               && events.Last().Completed,
            "background core auto-download strictly fetches FFmpeg first, then yt-dlp, reporting progress without blocking UI");

        var skipped = new List<string>();
        var partialDone = DependencyUpdater.RunCoreAutoDownloadAsync(
            (tool, _, _) => { skipped.Add(tool); return Task.FromResult(true); },
            tool => tool == DependencyUpdater.Ffmpeg ? DependencyState.CustomPath : DependencyState.Missing,
            null,
            CancellationToken.None).GetAwaiter().GetResult();
        var offlineDone = DependencyUpdater.RunCoreAutoDownloadAsync(
            (_, _, _) => throw new System.Net.Http.HttpRequestException("offline"),
            _ => DependencyState.Missing,
            null,
            CancellationToken.None).GetAwaiter().GetResult();
        expect(skipped.SequenceEqual([DependencyUpdater.YtDlp]) && partialDone.SequenceEqual([DependencyUpdater.YtDlp]) && offlineDone.Count == 0,
            "custom-path FFmpeg is left untouched while missing yt-dlp downloads; offline network failures fail gracefully without throwing");

        // 3. Screen 1 Additional Dependencies & AI Models picker: pure-C# pinned catalog + local drop-in detection.
        string[] expectedPacks = [DependencyUpdater.PackWhisper, DependencyUpdater.PackEdgeSam, DependencyUpdater.PackRife, DependencyUpdater.PackDeepFilterNet3, DependencyUpdater.PackNvidiaCuda];
        expect(DependencyUpdater.OptionalPacks.Select(p => p.Id).SequenceEqual(expectedPacks)
               && DependencyUpdater.OptionalPacks.All(p => p.Sha256.Length == 64 && Words(p.Summary) <= 12)
               && DependencyUpdater.FindOptionalPack(DependencyUpdater.PackNvidiaCuda)?.RequiresNvidiaCuda == true,
            "Screen 1 offers all 5 pure-C# SHA-256 pinned packs (whisper.cpp, EdgeSAM/SAM-2, RIFE, DeepFilterNet3, optional NVIDIA CUDA pack)");

        var dropInDir = DependencyUpdater.LocalDropInFolder;
        var fakeEdgeSam = Path.Combine(dropInDir, "edgesam_sam2.onnx");
        Directory.CreateDirectory(dropInDir);
        try
        {
            File.WriteAllBytes(fakeEdgeSam, [0x4F, 0x4E, 0x4E, 0x58]);
            var detected = DependencyUpdater.GetOptionalPackState(DependencyUpdater.PackEdgeSam);
            var window = new FirstRunWindow(live: false);
            try
            {
                var edgeRow = window.OptionalPacks.First(p => p.Id == DependencyUpdater.PackEdgeSam);
                expect(detected == OptionalPackState.LocalDropIn && window.OptionalPacks.Count == 5
                       && edgeRow.StateLabel == "Local drop-in" && edgeRow.IsSelected,
                    "local drop-in in deps\\drop-in is auto-detected on Screen 1 without hitting the network");

                // 4. Multi-GPU topology detection & opt-in overflow setup (single, dual dGPU+dGPU, dual dGPU+iGPU, triple GPU).
                static HardwareBenchmarkResult MakeProfile(params HardwareBenchmarkAdapter[] cards) => new()
                {
                    Kind = HardwareBenchmarkResult.KindEstimate,
                    Adapters = [.. cards],
                    Recommended = new HardwareBenchmarkRoles { Compositor = 0, Decode = -1, Background = -1, Export = -1 },
                };
                var rx7900 = new HardwareBenchmarkAdapter { Index = 0, Name = "AMD Radeon RX 7900 XTX", VendorId = 0x1002, DedicatedVideoMemoryMb = 24560 };
                var arc310 = new HardwareBenchmarkAdapter { Index = 1, Name = "Intel(R) Arc(TM) A310 Graphics", VendorId = 0x8086, DedicatedVideoMemoryMb = 3956 };
                var igpu = new HardwareBenchmarkAdapter { Index = 2, Name = "AMD Radeon(TM) Graphics", VendorId = 0x1002, DedicatedVideoMemoryMb = 512, UnifiedMemory = true };

                var singlePlan = AiPlacement.Plan(MakeProfile(rx7900), enableMultiGpuOverflow: false, enableIgpuOverflow: false);
                var dualDefault = AiPlacement.Plan(MakeProfile(rx7900, arc310), enableMultiGpuOverflow: false, enableIgpuOverflow: false);
                var dualOptIn = AiPlacement.Plan(MakeProfile(rx7900, arc310), enableMultiGpuOverflow: true, enableIgpuOverflow: false);
                var tripleIgpuOptIn = AiPlacement.Plan(MakeProfile(rx7900, arc310, igpu), enableMultiGpuOverflow: false, enableIgpuOverflow: true);
                var tripleBothOptIn = AiPlacement.Plan(MakeProfile(rx7900, arc310, igpu), enableMultiGpuOverflow: true, enableIgpuOverflow: true);

                expect(singlePlan.Topology == MultiGpuTopology.SingleGpu && !singlePlan.CanMultiGpuOverflow && !singlePlan.CanIgpuOverflow
                       && dualDefault.Topology == MultiGpuTopology.DualGpuDiscretePlusDiscrete && dualDefault.AiOverflowGpuIndex is null
                       && dualOptIn.AiOverflowGpuIndex == 1 && dualOptIn.MultiGpuOverflowEnabled
                       && tripleIgpuOptIn.Topology == MultiGpuTopology.TripleGpuMixed && tripleIgpuOptIn.AiOverflowGpuIndex == 2 && tripleIgpuOptIn.IgpuOverflowEnabled
                       && tripleBothOptIn.AiOverflowGpuIndex == 1,
                    "AiPlacement classifies single/dual/triple-GPU topologies, keeps overflow off by default (TDR safety), and routes opted-in Multi-GPU / iGPU overflow");

                window.ShowProfile(MakeProfile(rx7900, arc310, igpu));
                expect(window.MultiGpuTopologyText.Text == "Triple GPU Setup" && window.MultiGpuOverflowBox.IsEnabled && window.IgpuOverflowBox.IsEnabled
                       && window.MultiGpuOverflowBox.IsChecked != true && window.IgpuOverflowBox.IsChecked != true,
                    "First-Run Screen 2 displays Triple GPU Setup badge with opt-in Multi-GPU and iGPU overflow toggles enabled and off by default");
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            if (File.Exists(fakeEdgeSam))
                File.Delete(fakeEdgeSam);
        }
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    // ----- 61-dialog-microcopy-ratchet -----

    private static void DialogMicrocopyRatchet(Action<bool, string> expect)
    {
        var dialogsDir = Path.Combine(SourceProbe.Root, "src", "Dialogs");
        var xamlFiles = Directory.GetFiles(dialogsDir, "*.xaml")
            .Append(Path.Combine(SourceProbe.Root, "src", "Controls", "DependencyPanel.xaml"))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var csFiles = Directory.GetFiles(dialogsDir, "*.cs")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var violations = new List<string>();
        var totalChecked = 0;

        foreach (var file in xamlFiles)
        {
            var name = Path.GetFileName(file);
            var text = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(text, "ToolTip=\"([^\"{][^\"]*)\""))
            {
                totalChecked++;
                var count = Words(m.Groups[1].Value);
                if (count > 12)
                    violations.Add($"{name} ({count}w): {m.Groups[1].Value}");
            }
        }

        foreach (var file in csFiles)
        {
            var name = Path.GetFileName(file);
            var text = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(text, @"ToolTip\s*=\s*""([^""]+)"""))
            {
                totalChecked++;
                var count = Words(m.Groups[1].Value);
                if (count > 12)
                    violations.Add($"{name} ({count}w): {m.Groups[1].Value}");
            }
        }

        expect(totalChecked > 250 && violations.Count == 0,
            F($"every literal tooltip across {xamlFiles.Count} dialog XAML files and {csFiles.Count} dialog code-behind files ({totalChecked} total) is <= 12 words{(violations.Count == 0 ? "" : ": " + string.Join(" | ", violations.Take(5)))}"));
    }
}
