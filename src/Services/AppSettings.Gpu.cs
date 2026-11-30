namespace HandPegApp.Services;

// ----- GPU roles -----
//
// Four roles, each a DXGI adapter index (as listed by GpuAdapters and accepted by FFmpeg -hwaccel_device), -1 for Auto. Shown in
// Settings > Export & Hardware > GPU & NPU Roles; Test & Auto-Tune Hardware (HardwareBenchmarkService) sets all four (user-editable).
// The fourth, Background, is BackgroundGpu (AppSettings.cs).

public sealed partial class AppSettings : System.Text.Json.Serialization.IJsonOnDeserializing, System.Text.Json.Serialization.IJsonOnDeserialized
{
    /// <summary>
    /// Viewport &amp; HLSL Shader Compositor GPU: renders the player and export frames. -1 Auto = Windows' high-performance GPU.
    /// </summary>
    public int CompositorGpuAdapter { get; set; } = -1;

    /// <summary>
    /// Timeline Clip Hardware Decode GPU. -1 Auto = the compositor adapter (zero-copy); another adapter copies each frame across.
    /// </summary>
    public int DecodeGpuAdapter { get; set; } = -1;

    /// <summary>
    /// Export GPU: composites and decodes exports (GpuExport.ExportAdapter); -1 Auto or a missing adapter falls back to
    /// <see cref="CompositorGpuAdapter"/>. Frames reach the encoder via system memory, so it need not host the chosen hardware encoder.
    /// Alias of <see cref="HardwareDecodeAdapter"/> (which keeps the saved name).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int ExportGpuAdapter
    {
        get => HardwareDecodeAdapter;
        set => HardwareDecodeAdapter = value;
    }

    // ----- Preview engine -----
    // The player is the GPU compositor with Instant Seek and the WASAPI mixer (GpuPreviewEngine); Timeline and Media Browser strips
    // use a compositor too (GpuFilmstrips, Background GPU). Settings > Export &amp; Hardware > GPU Preview Engine (SettingsWindow.GpuEngine.cs).

    /// <summary>
    /// Instant Seek frame cache cap in MB (Settings "Maximum Frame Cache (GB)"). Adaptive: starts near 2 GB (less on small unified
    /// memory; 512 MB on WARP or small GPUs), grows 1 GB at a time up to this, and resets when a tab is backgrounded or closed. 0 Auto =
    /// hardware ceiling (Compositor.MemoryTier); N = min(N, ceiling); -1 disables caching. Always capped by the OS process budget and
    /// commit. Read at compositor start and applied live on Settings save (<see cref="CompositorClient.FrameCacheBudget"/>).
    /// </summary>
    public int GpuFrameCacheMb { get; set; }

    /// <summary>
    /// Compositor decode threads (0 Auto = 2, since most GPUs decode two streams at full speed; max 4). Applied at compositor start.
    /// </summary>
    public int GpuDecodeThreads { get; set; }

    /// <summary>
    /// Dynamic Preview Scaling (Settings > Timeline &amp; Player > Player): during play/scrub the picture may render smaller and upscale.
    /// On battery or unified memory with multiple tabs it starts at "1:1 DIP" (player size at monitor scale, short side &lt;= 720 px),
    /// else full; late frames step it down (GpuPreviewEngine.Scaling.cs). Always full when paused. Read every frame.
    /// </summary>
    public bool DynamicPreviewScaling { get; set; } = true;

    public const string InterpolationAuto = "auto", InterpolationShader = "shader", InterpolationVendor = "vendor", InterpolationRife = "rife";

    /// <summary>The choices of <see cref="FrameInterpolationEngine"/>, in the order the Speed &amp; Time list shows them.</summary>
    public static IReadOnlyList<string> FrameInterpolationEngines { get; } = [InterpolationAuto, InterpolationShader, InterpolationVendor, InterpolationRife];

    /// <summary>
    /// Smooth Slow-Mo frame interpolation engine (Speed &amp; Time card): "auto" (the built-in shader; it never starts the AI worker),
    /// "shader" (built-in HLSL optical flow), "vendor" (optical-flow hardware, listed but disabled) or "rife" (AI frame generation in
    /// HandPeg.AiWorker.exe: live while it fits the frame budget, else the shader for that frame; exact RIFE when paused and in exports;
    /// FrameGeneration.Choose). Per machine, not per clip. Unknown values read as "auto".
    /// </summary>
    public string FrameInterpolationEngine { get; set; } = InterpolationAuto;

    private bool _deserializing, _legacyMultiGpuOverflow, _legacyIgpuOverflow;

    /// <summary>
    /// Opt-in Multi-GPU overflow (off by default for TDR safety): alias of <see cref="MultiGpuEnabled"/> so First-Run and Settings
    /// toggles control live Multi-GPU routing. Legacy JSON keys with <c>true</c> merge cleanly on deserialize without clobbering.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool EnableMultiGpuOverflow
    {
        get => MultiGpuEnabled;
        set
        {
            if (_deserializing)
            {
                if (value)
                    _legacyMultiGpuOverflow = true;
            }
            else
            {
                MultiGpuEnabled = value;
            }
        }
    }

    /// <summary>
    /// Opt-in integrated GPU overflow (off by default): alias of <see cref="MultiGpuIntegratedOverflow"/> so First-Run and Settings
    /// toggles control live Tier 3 iGPU routing. Legacy JSON keys with <c>true</c> merge cleanly on deserialize without clobbering.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool EnableIgpuOverflow
    {
        get => MultiGpuIntegratedOverflow;
        set
        {
            if (_deserializing)
            {
                if (value)
                    _legacyIgpuOverflow = true;
            }
            else
            {
                MultiGpuIntegratedOverflow = value;
            }
        }
    }

    void System.Text.Json.Serialization.IJsonOnDeserializing.OnDeserializing()
    {
        _deserializing = true;
        (_legacyMultiGpuOverflow, _legacyIgpuOverflow) = (false, false);
    }

    /// <summary>Applies legacy v6.1.0 EnableMultiGpuOverflow / EnableIgpuOverflow JSON keys into the live Multi-GPU flags.</summary>
    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized()
    {
        _deserializing = false;
        if (_legacyMultiGpuOverflow)
            MultiGpuEnabled = true;
        if (_legacyIgpuOverflow)
            MultiGpuIntegratedOverflow = true;
        (_legacyMultiGpuOverflow, _legacyIgpuOverflow) = (false, false);
    }

    // ----- AI worker (Pass 6.0B) -----
    // HandPeg.AiWorker.exe runs every AI model (ONNX Runtime with DirectML or Qualcomm QNN, CPU as the last resort) out of process: started
    // on first use, never before Frame 1, never loaded into HandPeg.exe (Law 2 counts the editor only). Models download on first use.
    // Settings > Export &amp; Hardware > AI Worker; AiBridge.AiWorkerProtocol resolves these values.

    /// <summary>
    /// AI features on (Smart Lasso, RIFE, Studio Voice's DeepFilterNet3, NPU captions). False never starts the AI worker: every feature
    /// keeps its native path (manual lasso, shader interpolation, the native Studio Voice chain, whisper.cpp captions).
    /// </summary>
    public bool AiWorkerEnabled { get; set; } = true;

    /// <summary><see cref="AiAdapter"/> value for the NPU (DXCore; QNN on Snapdragon, else DirectML). -1 Auto and -2 Processor are <see cref="HardwareRoles"/>'.</summary>
    public const int AiAdapterNpu = -3;

    /// <summary>
    /// AI adapter: -1 Auto (vision models on the Compositor GPU, which hosts the zero-copy ring; audio models on the NPU when one exists,
    /// else the Compositor GPU; never an automatic secondary GPU), <see cref="AiAdapterNpu"/>, -2 Processor, else a DXGI index (a card other
    /// than the compositor's gets frames through system memory). AiPlacements.Resolve; applied at the next AI worker start.
    /// </summary>
    public int AiAdapter { get; set; } = HardwareRoles.Auto;

    /// <summary>
    /// AI worker memory cap in MB: 0 Auto (a quarter of RAM within 1-8 GB), else N (at least 512, at most half of RAM;
    /// AiWorkerPolicy.MemoryCapBytes). The worker's job object enforces it: going over ends the worker, never the editor, and the feature
    /// falls back to its native path. Applied at the next AI worker start.
    /// </summary>
    public int AiWorkerMemoryCapMb { get; set; }

    public const string SmartLassoAuto = "auto", SmartLassoEdgeSam = "edgesam", SmartLassoSam2 = "sam2";

    /// <summary>The choices of <see cref="SmartLassoModel"/>, in list order.</summary>
    public static IReadOnlyList<string> SmartLassoModels { get; } = [SmartLassoAuto, SmartLassoEdgeSam, SmartLassoSam2];

    /// <summary>
    /// Cutout Studio's Smart Lasso segmentation model: "auto" by device tier (SAM-2 on a big discrete card, EdgeSAM on an NPU, unified
    /// memory, a small card, WARP or the processor), "edgesam" or "sam2" (AiModels.PickSegmentation).
    /// </summary>
    public string SmartLassoModel { get; set; } = SmartLassoAuto;

    public const string VoiceModelAuto = "auto", VoiceModelNative = "native";

    /// <summary>
    /// Studio Voice's spectral stage: "auto" (DeepFilterNet3 in the AI worker once its model is downloaded, fed ahead of the mixer through
    /// lock-free rings; any block it misses is the native result) or "native" (the built-in chain only).
    /// </summary>
    public string StudioVoiceModel { get; set; } = VoiceModelAuto;
}
