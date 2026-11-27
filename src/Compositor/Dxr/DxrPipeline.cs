using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Dxr;

/// <summary>
/// The DXR 1.2 raytracing pipeline (Pass 6.0A, lane L4): DxrSer.hlsl's library (LibDxrSer: DxrSerRayGen, DxrSerAnyHit, DxrSerMiss)
/// under the standard root signature as its global one (bindless: the shaders index the heap), one triangle hit group with the
/// alpha-test any-hit, Opacity Micromaps allowed, recursion 1 (the ray generation traces; nothing traces again). The shader table is
/// three 64-byte-aligned records in an upload-heap buffer written once. Made on DXR 1.2 devices only.
/// </summary>
internal sealed unsafe class DxrPipeline : IDisposable
{
    public const string RayGen = "DxrSerRayGen", AnyHit = "DxrSerAnyHit", Miss = "DxrSerMiss", HitGroup = "DxrSerHits";

    private readonly Dx12Device _gpu;
    private nint _state, _properties, _table;
    private ulong _tableAddress;

    private DxrPipeline(Dx12Device gpu) => _gpu = gpu;

    /// <summary>The pipeline, or null where DXR 1.2 or the build's library is missing, or the driver refuses the state object.</summary>
    public static DxrPipeline? Create(Dx12Device gpu)
    {
        if (!gpu.Capabilities.Dxr12 || gpu.Device5Pointer == 0 || !DxilLibrary.Has(DxrTiers.SerLibrary))
            return null;
        var pipeline = new DxrPipeline(gpu);
        try
        {
            if (pipeline.Make())
                return pipeline;
        }
        catch (GpuException ex)
        {
            AppLog.Write("DXR 1.2 pipeline", ex);
        }

        pipeline.Dispose();
        return null;
    }

    private bool Make()
    {
        var library = DxilLibrary.Get(DxrTiers.SerLibrary, _gpu.Capabilities.Native16BitShaderOps);
        var signature = _gpu.Pipelines.RootSignature;
        fixed (char* hitGroup = HitGroup)
        fixed (char* anyHit = AnyHit)
        {
            var dxil = new DxilLibraryDesc { Library = library, ExportCount = 0, Exports = null };
            var hits = new HitGroupDesc { Export = hitGroup, Type = DxrApi.HitGroupTriangles, AnyHit = anyHit };
            var shader = new ShaderConfig { MaxPayloadBytes = 4, MaxAttributeBytes = 8 };
            var config = new PipelineConfig1 { MaxRecursion = 1, Flags = DxrApi.PipelineFlagAllowOpacityMicromaps };
            var subobjects = stackalloc StateSubobject[5];
            subobjects[0] = new StateSubobject { Type = DxrApi.SubobjectDxilLibrary, Desc = &dxil };
            subobjects[1] = new StateSubobject { Type = DxrApi.SubobjectHitGroup, Desc = &hits };
            subobjects[2] = new StateSubobject { Type = DxrApi.SubobjectShaderConfig, Desc = &shader };
            subobjects[3] = new StateSubobject { Type = DxrApi.SubobjectPipelineConfig1, Desc = &config };
            subobjects[4] = new StateSubobject { Type = DxrApi.SubobjectGlobalRootSignature, Desc = &signature };
            var desc = new StateObjectDesc { Type = DxrApi.StateObjectRaytracingPipeline, Count = 5, Subobjects = subobjects };
            var crumb = GpuNativeBreadcrumbs.Enter("CreateStateObject", "DXR 1.2");
            var hr = DxrCalls.CreateStateObject(_gpu.Device5Pointer, desc, out _state);
            crumb.Leave(hr);
            if (hr < 0)
            {
                AppLog.Write(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"DXR 1.2 pipeline: CreateStateObject 0x{hr:X8}"));
                return false;
            }
        }

        D3D12.Name(_state, "HandPeg DXR 1.2 pipeline");
        _properties = Com.Query(_state, Iid.D3D12StateObjectProperties);
        if (_properties == 0)
            return false;

        // Three records: ray generation at 0, miss at 64, hit group at 128 (D3D12_RAYTRACING_SHADER_TABLE_BYTE_ALIGNMENT).
        var desc12 = D3D12.Buffer(3 * DxrApi.ShaderTableAlignment);
        Com.Check(_gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeUpload), D3D12.HeapFlagNone, desc12, D3D12.StateGenericRead, null, out _table),
            "CreateCommittedResource (DXR shader table)");
        D3D12.Name(_table, "HandPeg DXR shader table");
        var table = new D3D12ResourceRef(_table);
        Com.Check(table.Map(writeOnly: true, out var mapped), "Map (DXR shader table)");
        try
        {
            string[] records = [RayGen, Miss, HitGroup];
            for (var i = 0; i < records.Length; i++)
            {
                var identifier = DxrCalls.ShaderIdentifier(_properties, records[i]);
                if (identifier == null)
                    return false;
                Buffer.MemoryCopy(identifier, (byte*)mapped + i * (int)DxrApi.ShaderTableAlignment, DxrApi.ShaderIdentifierSize, DxrApi.ShaderIdentifierSize);
            }
        }
        finally
        {
            table.Unmap();
        }

        _tableAddress = table.GpuAddress;
        return true;
    }

    /// <summary>Records the ray generation over <paramref name="width"/> x <paramref name="height"/> with the pass constants at <paramref name="constants"/>.</summary>
    public void Dispatch(Dx12CommandList list, ulong constants, int width, int height)
    {
        var commands = list.List;
        commands.SetComputeRootSignature(_gpu.Pipelines.RootSignature);
        commands.SetComputeRootConstantBufferView(Dx12RootSignatures.PassConstants, constants);
        DxrCalls.SetPipelineState1(list.List4Pointer, _state);
        list.FlushBarriers();
        var record = (ulong)DxrApi.ShaderIdentifierSize;
        DxrCalls.DispatchRays(list.List4Pointer, new DispatchRaysDesc
        {
            RayGeneration = new GpuAddressRange { Start = _tableAddress, Size = record },
            Miss = new GpuAddressRangeAndStride { Start = _tableAddress + DxrApi.ShaderTableAlignment, Size = record, Stride = record },
            HitGroups = new GpuAddressRangeAndStride { Start = _tableAddress + 2 * DxrApi.ShaderTableAlignment, Size = record, Stride = record },
            Width = (uint)Math.Max(width, 1),
            Height = (uint)Math.Max(height, 1),
            Depth = 1,
        });
    }

    public void Dispose()
    {
        Com.Release(ref _table);
        Com.Release(ref _properties);
        Com.Release(ref _state);
    }
}
