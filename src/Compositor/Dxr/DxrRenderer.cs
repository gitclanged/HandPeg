using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Dxr;

/// <summary>
/// The raytraced 2.5D effects on one D3D12 device (Pass 6.0A, lane L4): the host the compositor calls per card, on its rung of the
/// ladder (<see cref="DxrTiers"/>). A pass reads the scene's canvas (the composite so far: plane 0's SRV, readable) and the planes'
/// textures (readable), and writes the whole output UAV (UnorderedAccess, the canvas's size). <see cref="DxrEffect.Stage"/> says where
/// in the layer loop the host calls it. Shared by the preview and GpuExport, so an export is the preview's picture. Not thread-safe.
/// </summary>
internal sealed unsafe class DxrRenderer : IDisposable
{
    private readonly Dx12Device _gpu;
    private readonly DxrAccelerationStructures? _structures;
    private readonly DxrPipeline? _pipeline;
    private readonly ulong[] _blas = new ulong[DxrScene.MaxPlanes];
    private readonly Func<int, ulong> _blasOf;

    /// <param name="gpu">The compositor's device.</param>
    /// <param name="request">FrameSceneHeader.RaytracingRequest (GpuRenderTiers.Request*).</param>
    /// <param name="demoteSoftware">False keeps WARP and Adreno on the rung they report (the self-test exercises their DXR 1.1).</param>
    public DxrRenderer(Dx12Device gpu, int request = GpuRenderTiers.RequestAuto, bool demoteSoftware = true)
    {
        DxrLayout.Verify();
        _gpu = gpu;
        _blasOf = i => _blas[i];
        Choice = DxrTiers.Choose(gpu.Capabilities, request, demoteSoftware: demoteSoftware);
        if (Choice.Tier >= GpuRenderTier.RayQuery && DxrAccelerationStructures.Supported(gpu))
            _structures = new DxrAccelerationStructures(gpu);
        if (Choice.Tier == GpuRenderTier.Dxr12)
            _pipeline = DxrPipeline.Create(gpu);

        // A rung that cannot be made steps down (no ID3D12Device5, a refused state object).
        if (Choice.Tier == GpuRenderTier.Dxr12 && (_pipeline is null || _structures is null))
            Choice = DxrTiers.Choose(gpu.Capabilities, GpuRenderTiers.RequestRayQueryAtMost, demoteSoftware: demoteSoftware) with { Why = "DXR 1.2 pipeline refused: DXR 1.1" };
        if (Choice.Tier == GpuRenderTier.RayQuery && _structures is null)
            Choice = DxrTiers.Choose(gpu.Capabilities, GpuRenderTiers.RequestComputeOnly, demoteSoftware: demoteSoftware) with { Why = "no ID3D12Device5: compute" };
        GpuNativeBreadcrumbs.Mark("DXR", $"raytraced effects: {Choice.Label} ({Choice.Why})");
    }

    /// <summary>The rung the effects run at on this device.</summary>
    public DxrTierChoice Choice { get; private set; }

    /// <summary>
    /// Alpha-masked planes use their Opacity Micromaps on DXR 1.2 (on by default). The probe turns it off on a driver whose OMM picture
    /// differs from any-hit's (DxrSelfTest "dxr12-omm-parity"): every micro-triangle then reaches the any-hit shader.
    /// </summary>
    public bool UseOpacityMicromaps { get; set; } = true;

    /// <summary>
    /// Planes the last <see cref="Apply"/> traced through their OMM BLAS (DXR 1.2 with <see cref="UseOpacityMicromaps"/>, its TLAS made);
    /// 0 after any other pass. DxrSelfTest "dxr12-omm-parity" asserts it: 0 for the any-hit baseline, more for the OMM picture.
    /// </summary>
    public int LastOmmPlanes { get; private set; }

    /// <summary>True when <paramref name="tier"/> can run here (at most the device's own rung, and its structures exist).</summary>
    public bool Runs(GpuRenderTier tier) => tier switch
    {
        GpuRenderTier.Compute => Choice.Tier >= GpuRenderTier.Compute,
        GpuRenderTier.RayQuery => Choice.Tier >= GpuRenderTier.RayQuery && _structures is not null,
        GpuRenderTier.Dxr12 => Choice.Tier == GpuRenderTier.Dxr12 && _pipeline is not null && _structures is not null,
        _ => false,
    };

    /// <summary>The rays per pixel <paramref name="effect"/> takes on this device (DxrTiers.Samples; the same on every rung).</summary>
    public int SamplesFor(DxrEffect effect) => DxrTiers.Samples(effect.Kind, effect.Samples, Choice, _gpu.Capabilities);

    /// <summary>Starts a frame: its passes take the TLAS slots from the first.</summary>
    public void BeginFrame() => _structures?.BeginFrame();

    /// <summary>
    /// Records <paramref name="effect"/> into <paramref name="outputUav"/> on the device's rung, or on <paramref name="tier"/> when it
    /// runs here (the self-test's A/B). False when nothing was recorded (raytracing off, the effect's plane missing): the host draws the
    /// clip as it would without the card. <paramref name="seed"/> changes the sample pattern per frame (0: the same every frame).
    /// </summary>
    public bool Apply(Dx12CommandList list, DxrScene scene, DxrEffect effect, uint outputUav, uint seed = 0, GpuRenderTier? tier = null)
    {
        LastOmmPlanes = 0;
        var rung = tier is { } asked && Runs(asked) ? asked : Choice.Tier;
        if (rung == GpuRenderTier.Unknown || effect.Plane <= 0 || effect.Plane >= scene.Count)
            return false;

        var samples = SamplesFor(effect);
        var planes = _gpu.Upload.Upload(scene.PlaneSpan, D3D12.ConstantBufferAlignment);
        var planesSrv = _gpu.Descriptors.AllocateFrame(1);
        var view = new ShaderResourceViewDesc12
        {
            Format = 0,
            ViewDimension = D3D12.SrvDimensionBuffer,
            Shader4ComponentMapping = D3D12.DefaultComponentMapping,
            BufferFirstElement = planes.Offset / (ulong)sizeof(DxrPlane),
            BufferNumElements = (uint)scene.Count,
            BufferStructureByteStride = (uint)sizeof(DxrPlane),
        };
        _gpu.Device.CreateShaderResourceView(planes.Resource, &view, _gpu.Descriptors.Cpu(planesSrv));

        uint sceneSrv = 0;
        if (rung >= GpuRenderTier.RayQuery)
        {
            var omm = rung == GpuRenderTier.Dxr12 && UseOpacityMicromaps;
            var quad = _structures!.QuadBlas(list);
            var ommPlanes = 0;
            for (var i = 0; i < scene.Count; i++)
            {
                var built = omm ? _structures.OmmBlas(list, i, scene.Planes[i], scene.StampOf(i)) : 0;
                _blas[i] = built != 0 ? built : quad;
                ommPlanes += built != 0 ? 1 : 0;
            }

            // OMMs off: every plane takes the plain quad, which has none to disable and was built without ALLOW_DISABLE_OMMS (DISABLE_OMMS
            // on its instances is undefined), so any-hit alone decides: the parity baseline.
            sceneSrv = _structures.Tlas(list, scene, effect.Plane, _blasOf, disableOmms: false);
            if (sceneSrv == 0)
                rung = GpuRenderTier.Compute;
            else
                LastOmmPlanes = ommPlanes;
        }

        var constants = _gpu.Upload.Constants(scene.Constants(effect, samples, planesSrv, sceneSrv, outputUav, seed));
        switch (rung)
        {
            case GpuRenderTier.Dxr12:
                _pipeline!.Dispatch(list, constants.Gpu, scene.Width, scene.Height);
                break;
            default:
                var kernel = rung == GpuRenderTier.RayQuery ? DxrTiers.RayQueryKernel : DxrTiers.ComputeKernel;
                Dx12Passes.Dispatch(_gpu, list, kernel, Dx12DrawIndices.Of(0, outputUav, scene.Width, scene.Height), constants.Gpu,
                    (uint)(scene.Width + 7) / 8, (uint)(scene.Height + 7) / 8);
                break;
        }

        return true;
    }

    /// <summary>
    /// Frees the planes' OMM BLASes (the worker's idle trim, a tab deactivated); the next DXR 1.2 pass bakes them again. The caller has
    /// waited for the GPU to finish the frames that used them.
    /// </summary>
    public void ReleaseCaches() => _structures?.ReleaseOmm();

    /// <summary>Frees the structures and the pipeline (the caller has waited for the GPU).</summary>
    public void Dispose()
    {
        _structures?.Dispose();
        _pipeline?.Dispose();
    }
}
