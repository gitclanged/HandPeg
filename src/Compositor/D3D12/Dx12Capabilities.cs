using System.Globalization;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// What a D3D12 device supports, probed once when it is made (CheckFeatureSupport only; no work is submitted), and the 3-tier raytracing
/// ladder it places the device on: (1) <see cref="GpuRenderTier.Dxr12"/> DXR 1.2 with Opacity Micromaps and Shader Execution Reordering
/// (D3D12_RAYTRACING_TIER_1_2 and Shader Model 6.9), (2) <see cref="GpuRenderTier.RayQuery"/> DXR 1.1 inline RayQuery (tier 1.1, SM 6.5),
/// (3) <see cref="GpuRenderTier.Compute"/> the pure DX12 compute fallback (every device: D3D12 WARP and ARM64 Adreno included).
/// </summary>
internal sealed unsafe record Dx12Capabilities
{
    public static Dx12Capabilities None { get; } = new();

    /// <summary>D3D_FEATURE_LEVEL, the highest the device supports.</summary>
    public uint FeatureLevel { get; init; }

    /// <summary>D3D_SHADER_MODEL, the highest the device and its runtime run (0x66 = 6.6).</summary>
    public uint ShaderModel { get; init; }

    /// <summary>D3D12_RAYTRACING_TIER (0, 10, 11, 12).</summary>
    public uint RaytracingTier { get; init; }

    public uint ResourceBindingTier { get; init; }

    public uint ResourceHeapTier { get; init; }

    public uint RenderPassTier { get; init; }

    public bool Native16BitShaderOps { get; init; }

    public bool WaveOps { get; init; }

    public uint WaveLanesMin { get; init; }

    public uint WaveLanesMax { get; init; }

    public bool EnhancedBarriers { get; init; }

    /// <summary>D3D12_HEAP_TYPE_GPU_UPLOAD: needs Resizable BAR and a runtime that knows it.</summary>
    public bool GpuUploadHeap { get; init; }

    /// <summary>D3D12_FEATURE_DATA_D3D12_OPTIONS22.ShaderExecutionReorderingActuallyReorders.</summary>
    public bool SerReorders { get; init; }

    public bool TileBasedRenderer { get; init; }

    public bool UnifiedMemory { get; init; }

    public bool CacheCoherentUnifiedMemory { get; init; }

    public bool HighPriorityGraphics { get; init; }

    public bool HighPriorityCompute { get; init; }

    public bool VideoDecode { get; init; }

    public bool PipelineLibrary { get; init; }

    public bool IsWarp { get; init; }

    /// <summary>Qualcomm Adreno under an ARM64 process (Snapdragon X): tile-based, unified memory; render passes discard what they can.</summary>
    public bool IsArm64Adreno { get; init; }

    public bool IsArm64 { get; init; }

    /// <summary>The D3D12 SDK version the device runs (ID3D12DeviceConfiguration), or the Agility SDK's when that interface is missing.</summary>
    public uint SdkVersion { get; init; }

    /// <summary>The device runs on the program's own D3D12Core.dll (the Agility SDK), not Windows' runtime.</summary>
    public bool OnAgilitySdk { get; init; }

    public bool Dred { get; init; }

    /// <summary>Shader Model 6.6 ResourceDescriptorHeap with resource binding tier 3: the standard root signature is directly indexed.</summary>
    public bool Bindless => ShaderModel >= D3D12.ShaderModel6_6 && ResourceBindingTier >= D3D12.ResourceBindingTier3;

    /// <summary>DXR 1.1 inline RayQuery from compute.</summary>
    public bool RayQuery => RaytracingTier >= D3D12.RaytracingTier1_1 && ShaderModel >= D3D12.ShaderModel6_5;

    /// <summary>DXR 1.2: Opacity Micromaps and Shader Execution Reordering (HitObject, MaybeReorderThread), Shader Model 6.9.</summary>
    public bool Dxr12 => RaytracingTier >= D3D12.RaytracingTier1_2 && ShaderModel >= D3D12.ShaderModel6_9;

    /// <summary>The raytracing ladder's rung (never <see cref="GpuRenderTier.Unknown"/> for a made device).</summary>
    public GpuRenderTier Tier => FeatureLevel == 0 ? GpuRenderTier.Unknown : Dxr12 ? GpuRenderTier.Dxr12 : RayQuery ? GpuRenderTier.RayQuery : GpuRenderTier.Compute;

    public GpuCapabilityFlags Flags
    {
        get
        {
            var flags = GpuCapabilityFlags.AsyncCompute;
            void Set(bool on, GpuCapabilityFlags flag)
            {
                if (on)
                    flags |= flag;
            }

            Set(Native16BitShaderOps, GpuCapabilityFlags.Native16BitShaderOps);
            Set(WaveOps, GpuCapabilityFlags.WaveOps);
            Set(Bindless, GpuCapabilityFlags.Bindless);
            Set(EnhancedBarriers, GpuCapabilityFlags.EnhancedBarriers);
            Set(GpuUploadHeap, GpuCapabilityFlags.GpuUploadHeap);
            Set(RenderPassTier >= D3D12.RenderPassTier1, GpuCapabilityFlags.RenderPasses);
            Set(TileBasedRenderer, GpuCapabilityFlags.TileBasedRenderer);
            Set(UnifiedMemory, GpuCapabilityFlags.UnifiedMemory);
            Set(CacheCoherentUnifiedMemory, GpuCapabilityFlags.CacheCoherentUnifiedMemory);
            Set(HighPriorityGraphics, GpuCapabilityFlags.HighPriorityGraphicsQueue);
            Set(HighPriorityCompute, GpuCapabilityFlags.HighPriorityComputeQueue);
            Set(Dxr12, GpuCapabilityFlags.OpacityMicromaps | GpuCapabilityFlags.ShaderExecutionReordering);
            Set(Dxr12 && SerReorders, GpuCapabilityFlags.SerReorders);
            Set(RayQuery, GpuCapabilityFlags.RayQuery);
            Set(IsWarp, GpuCapabilityFlags.Warp);
            Set(IsArm64, GpuCapabilityFlags.Arm64);
            Set(PipelineLibrary, GpuCapabilityFlags.PipelineLibrary);
            Set(Dred, GpuCapabilityFlags.Dred);
            Set(OnAgilitySdk, GpuCapabilityFlags.AgilitySdk);
            Set(VideoDecode, GpuCapabilityFlags.VideoDecode);
            return flags;
        }
    }

    /// <summary>Probes <paramref name="gpu"/>'s device (made, not yet used).</summary>
    public static Dx12Capabilities Probe(Dx12Device gpu)
    {
        var device = gpu.Device;

        var levels = stackalloc uint[] { D3D12.FeatureLevel12_2, D3D12.FeatureLevel12_1, D3D12.FeatureLevel12_0, D3D12.FeatureLevel11_1, D3D12.FeatureLevel11_0 };
        var featureLevels = new FeatureDataFeatureLevels { NumFeatureLevels = 5, FeatureLevelsRequested = levels };
        var level = device.CheckFeatureSupport(D3D12.FeatureFeatureLevels, ref featureLevels) >= 0 ? featureLevels.MaxSupportedFeatureLevel : D3D12.FeatureLevel11_0;

        // The highest shader model: an older runtime refuses a model it does not know (E_INVALIDARG), so ask from the newest down.
        uint shaderModel = 0;
        for (var model = D3D12.HighestShaderModel; model >= D3D12.ShaderModel6_0 && shaderModel == 0; model--)
        {
            var data = new FeatureDataShaderModel { HighestShaderModel = model };
            if (device.CheckFeatureSupport(D3D12.FeatureShaderModel, ref data) >= 0)
                shaderModel = data.HighestShaderModel;
        }

        var options = default(FeatureDataOptions);
        device.CheckFeatureSupport(D3D12.FeatureOptions, ref options);
        var options1 = default(FeatureDataOptions1);
        device.CheckFeatureSupport(D3D12.FeatureOptions1, ref options1);
        var options4 = default(FeatureDataOptions4);
        device.CheckFeatureSupport(D3D12.FeatureOptions4, ref options4);
        var options5 = default(FeatureDataOptions5);
        device.CheckFeatureSupport(D3D12.FeatureOptions5, ref options5);
        var options12 = default(FeatureDataOptions12);
        device.CheckFeatureSupport(D3D12.FeatureOptions12, ref options12);
        var options16 = default(FeatureDataOptions16);
        device.CheckFeatureSupport(D3D12.FeatureOptions16, ref options16);
        var options22 = default(FeatureDataOptions22);
        device.CheckFeatureSupport(D3D12.FeatureOptions22, ref options22);
        var architecture = default(FeatureDataArchitecture1);
        device.CheckFeatureSupport(D3D12.FeatureArchitecture1, ref architecture);

        bool High(uint type)
        {
            var data = new FeatureDataCommandQueuePriority { CommandListType = type, Priority = D3D12.QueuePriorityHigh };
            return device.CheckFeatureSupport(D3D12.FeatureCommandQueuePriority, ref data) >= 0 && data.PriorityForTypeIsSupported != 0;
        }

        var video = Com.Query(gpu.DevicePointer, Iid.D3D12VideoDevice);
        var hasVideo = video != 0;
        Com.Release(ref video);

        var arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        return new Dx12Capabilities
        {
            FeatureLevel = level,
            ShaderModel = shaderModel,
            RaytracingTier = options5.RaytracingTier,
            ResourceBindingTier = options.ResourceBindingTier,
            ResourceHeapTier = options.ResourceHeapTier,
            RenderPassTier = options5.RenderPassesTier,
            Native16BitShaderOps = options4.Native16BitShaderOpsSupported != 0,
            WaveOps = options1.WaveOps != 0,
            WaveLanesMin = options1.WaveLaneCountMin,
            WaveLanesMax = options1.WaveLaneCountMax,
            EnhancedBarriers = options12.EnhancedBarriersSupported != 0 && gpu.Device10Pointer != 0,
            GpuUploadHeap = options16.GpuUploadHeapSupported != 0,
            SerReorders = options22.ShaderExecutionReorderingActuallyReorders != 0,
            TileBasedRenderer = architecture.TileBasedRenderer != 0,
            UnifiedMemory = architecture.Uma != 0,
            CacheCoherentUnifiedMemory = architecture.CacheCoherentUma != 0,
            HighPriorityGraphics = High(D3D12.CommandListDirect),
            HighPriorityCompute = High(D3D12.CommandListCompute),
            VideoDecode = hasVideo && !gpu.IsWarp,
            PipelineLibrary = gpu.Device1Pointer != 0,
            IsWarp = gpu.IsWarp,
            IsArm64 = arm64,
            IsArm64Adreno = arm64 && gpu.VendorId is 0x5143 or 0x4D4F4351,
            SdkVersion = Dx12.AgilitySdk.RunningVersion(gpu.DevicePointer),
            OnAgilitySdk = gpu.Sdk != AgilitySdkMode.Windows && Dx12.AgilitySdk.RunningVersion(gpu.DevicePointer) >= Dx12.AgilitySdk.Version,
            Dred = GpuNativeBreadcrumbs.DredOn,
        };
    }

    /// <summary>Writes the report fields of <see cref="ControlBlock"/> (the backend is the device's to write).</summary>
    public void Publish(ref ControlBlock control)
    {
        control.RenderTier = (int)Tier;
        control.ShaderModel = (int)ShaderModel;
        control.RaytracingTier = (int)RaytracingTier;
        control.CapabilityFlags = (long)Flags;
        control.AgilitySdkVersion = OnAgilitySdk ? (int)SdkVersion : 0;
        control.FeatureLevel = (int)FeatureLevel;
        control.WaveLanesMin = (int)WaveLanesMin;
        control.WaveLanesMax = (int)WaveLanesMax;
    }

    /// <summary>A one-line summary for breadcrumbs and logs, e.g. "FL 12_1, SM 6.8, DXR 1.1 (RayQuery), bindless, FP16, waves 32-64, ...".</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"FL {FeatureLevel >> 12}_{(FeatureLevel >> 8) & 0xF}, SM {ShaderModel >> 4}.{ShaderModel & 0xF}, DXR {RaytracingTier / 10}.{RaytracingTier % 10} ({Tier}), binding tier {ResourceBindingTier}, heap tier {ResourceHeapTier}"
        + $"{(Bindless ? ", bindless" : "")}{(Native16BitShaderOps ? ", FP16" : "")}{(WaveOps ? $", waves {WaveLanesMin}-{WaveLanesMax}" : "")}{(EnhancedBarriers ? ", enhanced barriers" : "")}"
        + $"{(GpuUploadHeap ? ", GPU upload heap" : "")}{(TileBasedRenderer ? ", tile-based" : "")}{(UnifiedMemory ? ", UMA" : "")}{(IsWarp ? ", WARP" : "")}");
}
