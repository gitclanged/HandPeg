using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Dxr;

/// <summary>
/// Barriers around acceleration-structure builds in the device's model: the enhanced terms Dx12Usages lacks (a build's own sync), or
/// legacy UAV barriers and transitions.
/// </summary>
internal static unsafe class DxrBarriers
{
    /// <summary>A structure just built is read by the next build (a TLAS over a BLAS) and by the tracing shaders.</summary>
    public static void Built(Dx12Device gpu, Dx12CommandList list, nint resource) => Buffer(gpu, list, resource,
        D3D12.SyncBuildRaytracingAccelerationStructure, D3D12.AccessRaytracingAccelerationStructureWrite, D3D12.StateRaytracingAccelerationStructure,
        D3D12.SyncBuildRaytracingAccelerationStructure | D3D12.SyncRaytracing | D3D12.SyncAllShading, D3D12.AccessRaytracingAccelerationStructureRead,
        D3D12.StateRaytracingAccelerationStructure);

    /// <summary>The OMM data a compute bake wrote becomes the OMM array build's input.</summary>
    public static void BakedForBuild(Dx12Device gpu, Dx12CommandList list, nint resource) => Buffer(gpu, list, resource,
        D3D12.SyncComputeShading, D3D12.AccessUnorderedAccess, D3D12.StateUnorderedAccess,
        D3D12.SyncBuildRaytracingAccelerationStructure, D3D12.AccessShaderResource, D3D12.StateNonPixelShaderResource);

    /// <summary>Two builds share a scratch buffer: the second waits for the first's scratch writes.</summary>
    public static void ScratchReuse(Dx12Device gpu, Dx12CommandList list, nint resource) => Buffer(gpu, list, resource,
        D3D12.SyncBuildRaytracingAccelerationStructure, D3D12.AccessUnorderedAccess, D3D12.StateUnorderedAccess,
        D3D12.SyncBuildRaytracingAccelerationStructure, D3D12.AccessUnorderedAccess, D3D12.StateUnorderedAccess);

    /// <summary>A structure earlier passes traced (or built over) is rebuilt in place: their reads finish before the build writes it.</summary>
    public static void BeforeRebuild(Dx12Device gpu, Dx12CommandList list, nint resource) => Buffer(gpu, list, resource,
        D3D12.SyncBuildRaytracingAccelerationStructure | D3D12.SyncRaytracing | D3D12.SyncAllShading, D3D12.AccessRaytracingAccelerationStructureRead,
        D3D12.StateRaytracingAccelerationStructure,
        D3D12.SyncBuildRaytracingAccelerationStructure, D3D12.AccessRaytracingAccelerationStructureWrite, D3D12.StateRaytracingAccelerationStructure);

    /// <summary>Build input back to rest (buffers decay to COMMON at the end of the list anyway: the legacy state recorded matches).</summary>
    public static void Rest(Dx12Device gpu, Dx12CommandList list, nint resource) => Buffer(gpu, list, resource,
        D3D12.SyncBuildRaytracingAccelerationStructure, D3D12.AccessShaderResource, D3D12.StateNonPixelShaderResource,
        D3D12.SyncAll, D3D12.AccessCommon, D3D12.StateCommon);

    private static void Buffer(Dx12Device gpu, Dx12CommandList list, nint resource, uint syncBefore, uint accessBefore, uint stateBefore,
        uint syncAfter, uint accessAfter, uint stateAfter)
    {
        list.FlushBarriers();
        if (gpu.Capabilities.EnhancedBarriers && list.List7Pointer != 0)
        {
            var barrier = new BufferBarrier
            {
                SyncBefore = syncBefore,
                SyncAfter = syncAfter,
                AccessBefore = accessBefore,
                AccessAfter = accessAfter,
                Resource = resource,
                Offset = 0,
                Size = ulong.MaxValue,
            };
            var group = new BarrierGroup { Type = D3D12.BarrierBuffer, NumBarriers = 1, Barriers = &barrier };
            new D3D12ListRef(list.List7Pointer).Barrier(1, &group);
            return;
        }

        var legacy = stateBefore == stateAfter ? ResourceBarrier.Uav(resource) : ResourceBarrier.Transition(resource, stateBefore, stateAfter);
        list.List.ResourceBarrier(1, &legacy);
    }
}

/// <summary>
/// The scene's acceleration structures (DXR 1.1 and 1.2): one unit-quad BLAS every plain plane instances (two triangles, non-opaque so
/// the alpha test runs), a BLAS with Opacity Micromaps per alpha-masked plane on DXR 1.2 (baked on the GPU, rebuilt when the plane's
/// stamp changes), and one TLAS per pass of a frame (its masks say which plane the effect is on), rebuilt each pass from the upload ring
/// (PREFER_FAST_BUILD: at most <see cref="DxrScene.MaxPlanes"/> instances). Not thread-safe: the recording thread's.
/// </summary>
internal sealed unsafe class DxrAccelerationStructures : IDisposable
{
    /// <summary>TLAS slots a frame may use (one per raytraced pass); a pass past them falls back to the compute rung.</summary>
    public const int MaxPassesPerFrame = 32;

    private readonly Dx12Device _gpu;
    private readonly List<(nint Tlas, nint Scratch, uint Srv, ulong Address)> _tlas = [];
    private readonly Dictionary<int, OmmPlane> _omm = [];

    // OMM buffers (and data UAVs) replaced while a recorded or in-flight pass may still read them: stamped at the next BeginFrame (the
    // list that used them is submitted by then), freed once the GPU is past that stamp.
    private readonly List<OmmPlane> _unstamped = [];
    private readonly List<(GpuStamp Stamp, OmmPlane Buffers)> _retired = [];
    private nint _quad, _quadScratch, _ommIndices;
    private ulong _quadAddress, _tlasBytes, _tlasScratchBytes;
    private bool _quadBuilt;
    private int _slot;

    private sealed class OmmPlane
    {
        public nint Data, Array, Blas, Scratch;
        public uint DataUav;
        public ulong Stamp, ArrayAddress, BlasAddress, ArrayBytes, BlasBytes, ScratchBytes, DataBytes;
        public int Level;
        public (uint Texture, uint Width, uint Height, float Opacity, float Cut) Source;
    }

    public DxrAccelerationStructures(Dx12Device gpu) => _gpu = gpu;

    /// <summary>The device builds acceleration structures (ID3D12Device5, DXR tier 1.0 or later).</summary>
    public static bool Supported(Dx12Device gpu) => gpu.Device5Pointer != 0 && gpu.Capabilities.RaytracingTier >= D3D12.RaytracingTier1_0;

    /// <summary>OMM BLASes held (DXR 1.2), for the goldens and the memory report.</summary>
    public int OmmPlanes => _omm.Count;

    /// <summary>
    /// The next frame's passes start again at the first TLAS slot (its previous use finished with the last frame's list). OMM buffers
    /// retired while the last frame was recorded are stamped now, and those the GPU is past are freed.
    /// </summary>
    public void BeginFrame()
    {
        _slot = 0;
        if (_unstamped.Count > 0)
        {
            var stamp = GpuStamp.Now(_gpu);
            foreach (var buffers in _unstamped)
                _retired.Add((stamp, buffers));
            _unstamped.Clear();
        }

        for (var i = _retired.Count - 1; i >= 0; i--)
        {
            if (!_retired[i].Stamp.IsDone(_gpu))
                continue;
            Free(_retired[i].Buffers);
            _retired.RemoveAt(i);
        }
    }

    // ----- The unit quad -----

    /// <summary>The unit quad's vertices: triangles (0,0)(1,0)(0,1) and (1,1)(0,1)(1,0) (DxrScene.hlsli DxrQuadUv).</summary>
    public static ReadOnlySpan<float> UnitQuad => [0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0, 0, 1, 0, 1, 0, 0];

    private RaytracingTrianglesDesc QuadTriangles(ulong vertices) => new()
    {
        Transform3x4 = 0,
        IndexFormat = DxrApi.FormatUnknown,
        VertexFormat = DxrApi.FormatR32G32B32Float,
        IndexCount = 0,
        VertexCount = 6,
        IndexBuffer = 0,
        VertexBuffer = new GpuAddressAndStride { Start = vertices, Stride = 12 },
    };

    /// <summary>Records the plain unit-quad BLAS (once per device) and returns its address.</summary>
    public ulong QuadBlas(Dx12CommandList list)
    {
        if (_quadBuilt)
            return _quadAddress;
        var vertices = _gpu.Upload.Upload(UnitQuad, 16);
        var triangles = QuadTriangles(vertices.Gpu);
        var geometry = new RaytracingGeometryDesc { Type = DxrApi.GeometryTriangles, Flags = DxrApi.GeometryFlagNone, Triangles = triangles };
        var inputs = new BuildInputs { Type = DxrApi.BottomLevel, Flags = DxrApi.BuildPreferFastTrace, NumDescs = 1, DescsLayout = DxrApi.LayoutArray, Geometries = &geometry };
        var info = DxrCalls.Prebuild(_gpu.Device5Pointer, inputs);
        _quad = Buffer(info.ResultMax, D3D12.StateRaytracingAccelerationStructure, "HandPeg DXR quad BLAS");
        _quadScratch = Buffer(info.Scratch, D3D12.StateUnorderedAccess, "HandPeg DXR quad BLAS scratch");
        _quadAddress = new D3D12ResourceRef(_quad).GpuAddress;
        list.FlushBarriers();
        DxrCalls.Build(list.List4Pointer, new BuildDesc { Destination = _quadAddress, Inputs = inputs, Scratch = new D3D12ResourceRef(_quadScratch).GpuAddress });
        DxrBarriers.Built(_gpu, list, _quad);
        _quadBuilt = true;
        return _quadAddress;
    }

    // ----- Opacity Micromaps (DXR 1.2) -----

    /// <summary>
    /// Records plane <paramref name="index"/>'s OMM BLAS when its alpha (texture, opacity, cut) or <paramref name="stamp"/> changed (0:
    /// every call), baking its micromaps on the GPU, and returns its address; 0 when the device cannot (the plane uses the plain quad).
    /// The plane's texture must be readable (ShaderResource).
    /// </summary>
    public ulong OmmBlas(Dx12CommandList list, int index, in DxrPlane plane, ulong stamp)
    {
        if (!_gpu.Capabilities.Dxr12 || plane.IsCanvas || (plane.Flags & DxrPlane.FlagOpaque) != 0)
            return 0;
        var source = (plane.Texture, plane.Width, plane.Height, plane.Opacity, plane.AlphaCut);
        if (_omm.TryGetValue(index, out var held) && stamp != 0 && held.Stamp == stamp && held.Source == source)
            return held.BlasAddress;

        var level = DxrOmmBaker.LevelFor((int)plane.Width, (int)plane.Height);
        var words = DxrOmmBaker.WordsPerTriangle(level);
        var omm = held ?? new OmmPlane();
        if (omm.Level != level || omm.Data == 0)
        {
            Retire(omm);
            omm.Level = level;
            omm.DataBytes = (ulong)(2 * words * 4);
            (omm.Data, omm.DataUav) = Dx12Passes.RawBuffer(_gpu, omm.DataBytes, "HandPeg DXR OMM data");
        }

        // Rebuilt in place (same level): earlier passes' traversal of the OMM array and BLAS, and their builds' scratch writes, go first.
        var inPlace = omm.Blas != 0;

        // Bake (compute) -> OMM array build -> BLAS build over it.
        Dx12Passes.Use(list, omm.Data, Dx12Usage.UnorderedAccess);
        if (!DxrOmmBaker.BakeGpu(_gpu, list, plane.Texture, (int)plane.Width, (int)plane.Height, level, plane.Opacity, plane.AlphaCut, omm.DataUav))
        {
            Dx12Passes.Rest(list, omm.Data, Dx12Usage.UnorderedAccess);
            return Unbuilt(index, omm);
        }

        DxrBarriers.BakedForBuild(_gpu, list, omm.Data);
        var descs = stackalloc OmmDesc[2];
        descs[0] = OmmDesc.Of(0, level, DxrApi.OmmFormat4State);
        descs[1] = OmmDesc.Of((uint)(words * 4), level, DxrApi.OmmFormat4State);
        var perOmm = _gpu.Upload.Upload(new ReadOnlySpan<OmmDesc>(descs, 2), 16);
        var histogram = new OmmHistogramEntry { Count = 2, SubdivisionLevel = (uint)level, Format = DxrApi.OmmFormat4State };
        var array = new OmmArrayDesc
        {
            HistogramCount = 1,
            Histogram = &histogram,
            InputBuffer = new D3D12ResourceRef(omm.Data).GpuAddress,
            PerOmmDescs = new GpuAddressAndStride { Start = perOmm.Gpu, Stride = 8 },
        };
        var arrayInputs = new BuildInputs { Type = DxrApi.OpacityMicromapArray, Flags = DxrApi.BuildPreferFastTrace, NumDescs = 1, DescsLayout = DxrApi.LayoutArray, OmmArray = &array };
        var arrayInfo = DxrCalls.Prebuild(_gpu.Device5Pointer, arrayInputs);
        if (arrayInfo.ResultMax == 0)
        {
            DxrBarriers.Rest(_gpu, list, omm.Data); // a driver sizing it at 0 cannot build it: the plane keeps the plain quad
            return Unbuilt(index, omm);
        }

        // The array exists before the BLAS is sized, so its prebuild and its build both see the array's (nonzero) address.
        Grow(ref omm.Array, ref omm.ArrayBytes, arrayInfo.ResultMax, D3D12.StateRaytracingAccelerationStructure, "HandPeg DXR OMM array");
        omm.ArrayAddress = new D3D12ResourceRef(omm.Array).GpuAddress;

        var vertices = _gpu.Upload.Upload(UnitQuad, 16);
        var triangles = QuadTriangles(vertices.Gpu);
        var linkage = new OmmLinkageDesc
        {
            IndexBuffer = new GpuAddressAndStride { Start = OmmIndices(list), Stride = 4 },
            IndexFormat = DxrApi.FormatR32Uint,
            BaseLocation = 0,
            Array = omm.ArrayAddress,
        };
        var geometry = new RaytracingGeometryDesc
        {
            Type = DxrApi.GeometryOmmTriangles,
            Flags = DxrApi.GeometryFlagNone,
            OmmTriangles = new OmmTrianglesDesc { Triangles = &triangles, Linkage = &linkage },
        };
        var blasInputs = new BuildInputs { Type = DxrApi.BottomLevel, Flags = DxrApi.BuildPreferFastTrace, NumDescs = 1, DescsLayout = DxrApi.LayoutArray, Geometries = &geometry };
        var blasInfo = DxrCalls.Prebuild(_gpu.Device5Pointer, blasInputs);
        if (blasInfo.ResultMax == 0)
        {
            DxrBarriers.Rest(_gpu, list, omm.Data);
            return Unbuilt(index, omm);
        }

        Grow(ref omm.Blas, ref omm.BlasBytes, blasInfo.ResultMax, D3D12.StateRaytracingAccelerationStructure, "HandPeg DXR OMM BLAS");
        Grow(ref omm.Scratch, ref omm.ScratchBytes, Math.Max(arrayInfo.Scratch, blasInfo.Scratch), D3D12.StateUnorderedAccess, "HandPeg DXR OMM scratch");
        omm.BlasAddress = new D3D12ResourceRef(omm.Blas).GpuAddress;
        var scratch = new D3D12ResourceRef(omm.Scratch).GpuAddress;

        if (inPlace)
        {
            DxrBarriers.BeforeRebuild(_gpu, list, omm.Array);
            DxrBarriers.BeforeRebuild(_gpu, list, omm.Blas);
            DxrBarriers.ScratchReuse(_gpu, list, omm.Scratch);
        }

        list.FlushBarriers();
        DxrCalls.Build(list.List4Pointer, new BuildDesc { Destination = omm.ArrayAddress, Inputs = arrayInputs, Scratch = scratch });
        DxrBarriers.Built(_gpu, list, omm.Array);
        DxrBarriers.ScratchReuse(_gpu, list, omm.Scratch);
        DxrCalls.Build(list.List4Pointer, new BuildDesc { Destination = omm.BlasAddress, Inputs = blasInputs, Scratch = scratch });
        DxrBarriers.Built(_gpu, list, omm.Blas);
        DxrBarriers.Rest(_gpu, list, omm.Data);

        omm.Stamp = stamp;
        omm.Source = source;
        _omm[index] = omm;
        return omm.BlasAddress;
    }

    // A plane whose OMMs could not be built this time keeps the buffers made for it in the table (reused by its next attempt, freed by
    // ReleaseOmm and Dispose): a first attempt's data buffer and UAV are never dropped, which leaked one of each per frame while the bake
    // or a prebuild kept failing (Pass 6.0A3 L2). The plane uses the plain quad meanwhile.
    private ulong Unbuilt(int index, OmmPlane omm)
    {
        omm.Stamp = 0;
        _omm[index] = omm;
        return 0;
    }

    // Both triangles' OMM indices {0, 1}: a default-heap buffer written once.
    private ulong OmmIndices(Dx12CommandList list)
    {
        if (_ommIndices != 0)
            return new D3D12ResourceRef(_ommIndices).GpuAddress;
        var desc = D3D12.Buffer(256);
        Com.Check(_gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone, desc, D3D12.StateCommon, null, out _ommIndices),
            "CreateCommittedResource (DXR OMM indices)");
        D3D12.Name(_ommIndices, "HandPeg DXR OMM indices");
        ReadOnlySpan<uint> indices = [0, 1];
        var slice = _gpu.Upload.Upload(indices, 16);
        list.Buffer(_ommIndices, Dx12Usage.Common, Dx12Usage.CopyDest);
        list.CopyBuffer(_ommIndices, 0, slice.Resource, slice.Offset, 8);
        list.Buffer(_ommIndices, Dx12Usage.CopyDest, Dx12Usage.ShaderResource);
        list.FlushBarriers();
        return new D3D12ResourceRef(_ommIndices).GpuAddress;
    }

    // ----- The TLAS of a pass -----

    /// <summary>
    /// Records the TLAS of the pass of the effect on <paramref name="effectPlane"/> and returns its SRV (a persistent heap slot), or 0
    /// when the frame's slots are spent. <paramref name="blasOf"/> gives each plane's BLAS.
    /// </summary>
    public uint Tlas(Dx12CommandList list, DxrScene scene, int effectPlane, Func<int, ulong> blasOf, bool disableOmms)
    {
        if (_slot >= MaxPassesPerFrame)
            return 0;
        if (_tlasBytes == 0)
        {
            var sizing = new BuildInputs { Type = DxrApi.TopLevel, Flags = DxrApi.BuildPreferFastBuild, NumDescs = DxrScene.MaxPlanes, DescsLayout = DxrApi.LayoutArray };
            var info = DxrCalls.Prebuild(_gpu.Device5Pointer, sizing);
            (_tlasBytes, _tlasScratchBytes) = (info.ResultMax, info.Scratch);
        }

        if (_slot == _tlas.Count)
        {
            var tlas = Buffer(_tlasBytes, D3D12.StateRaytracingAccelerationStructure, "HandPeg DXR TLAS");
            var scratch = Buffer(_tlasScratchBytes, D3D12.StateUnorderedAccess, "HandPeg DXR TLAS scratch");
            var address = new D3D12ResourceRef(tlas).GpuAddress;
            var srv = _gpu.Descriptors.AllocatePersistent();
            var view = new ShaderResourceViewDesc12
            {
                Format = 0,
                ViewDimension = D3D12.SrvDimensionRaytracingAccelerationStructure,
                Shader4ComponentMapping = D3D12.DefaultComponentMapping,
                AccelerationStructure = address,
            };
            _gpu.Device.CreateShaderResourceView(0, &view, _gpu.Descriptors.Cpu(srv));
            _tlas.Add((tlas, scratch, srv, address));
        }

        var slot = _tlas[_slot++];
        var instances = stackalloc InstanceDesc[DxrScene.MaxPlanes];
        var span = new Span<InstanceDesc>(instances, scene.Count);
        scene.WriteInstances(span, effectPlane, blasOf, disableOmms);
        var upload = _gpu.Upload.Upload<InstanceDesc>(span, DxrApi.InstanceDescAlignment);
        var inputs = new BuildInputs
        {
            Type = DxrApi.TopLevel,
            Flags = DxrApi.BuildPreferFastBuild,
            NumDescs = (uint)scene.Count,
            DescsLayout = DxrApi.LayoutArray,
            InstanceDescs = upload.Gpu,
        };
        list.FlushBarriers();
        DxrCalls.Build(list.List4Pointer, new BuildDesc { Destination = slot.Address, Inputs = inputs, Scratch = new D3D12ResourceRef(slot.Scratch).GpuAddress });
        DxrBarriers.Built(_gpu, list, slot.Tlas);
        return slot.Srv;
    }

    // ----- Buffers -----

    private nint Buffer(ulong bytes, uint state, string name)
    {
        var desc = D3D12.Buffer((Math.Max(bytes, 256) + 255) & ~255UL, D3D12.ResourceFlagAllowUnorderedAccess);
        Com.Check(_gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone, desc, state, null, out var buffer), "CreateCommittedResource " + name);
        D3D12.Name(buffer, name);
        return buffer;
    }

    private void Grow(ref nint buffer, ref ulong held, ulong bytes, uint state, string name)
    {
        if (buffer != 0 && held >= bytes)
            return;
        if (buffer != 0)
            _unstamped.Add(new OmmPlane { Blas = buffer }); // a recorded or in-flight pass may still read it
        buffer = Buffer(bytes, state, name);
        held = Math.Max(bytes, 256);
    }

    private void Free(OmmPlane omm)
    {
        Dx12Passes.FreeRawBuffer(_gpu, ref omm.Data, ref omm.DataUav);
        Com.Release(ref omm.Array);
        Com.Release(ref omm.Blas);
        Com.Release(ref omm.Scratch);
        (omm.ArrayBytes, omm.BlasBytes, omm.ScratchBytes) = (0, 0, 0);
    }

    // Hands the plane's buffers and data UAV to the retired list (freed once the GPU is past every pass that used them) and forgets
    // what it built, so its old BLAS address is never handed out again.
    private void Retire(OmmPlane omm)
    {
        if (omm.Data != 0 || omm.Array != 0 || omm.Blas != 0 || omm.Scratch != 0)
            _unstamped.Add(new OmmPlane { Data = omm.Data, DataUav = omm.DataUav, Array = omm.Array, Blas = omm.Blas, Scratch = omm.Scratch });
        (omm.Data, omm.DataUav, omm.Array, omm.Blas, omm.Scratch) = (0, 0, 0, 0, 0);
        (omm.ArrayBytes, omm.BlasBytes, omm.ScratchBytes, omm.ArrayAddress, omm.BlasAddress, omm.Stamp) = (0, 0, 0, 0, 0, 0);
    }

    /// <summary>Frees the OMM BLASes and every retired OMM buffer (the caller has waited for the GPU); they are baked again on their next pass.</summary>
    public void ReleaseOmm()
    {
        foreach (var omm in _omm.Values)
            Free(omm);
        _omm.Clear();
        foreach (var buffers in _unstamped)
            Free(buffers);
        _unstamped.Clear();
        foreach (var (_, buffers) in _retired)
            Free(buffers);
        _retired.Clear();
    }

    /// <summary>Frees every structure (the caller has waited for the GPU to finish with them).</summary>
    public void Dispose()
    {
        ReleaseOmm();
        foreach (var (tlas, scratch, srv, _) in _tlas)
        {
            var (t, s) = (tlas, scratch);
            Com.Release(ref t);
            Com.Release(ref s);
            _gpu.Descriptors.FreePersistent(srv);
        }

        _tlas.Clear();
        Com.Release(ref _quad);
        Com.Release(ref _quadScratch);
        Com.Release(ref _ommIndices);
        _quadBuilt = false;
    }
}
