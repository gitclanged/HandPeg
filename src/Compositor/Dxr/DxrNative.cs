using System.Runtime.InteropServices;
using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Dxr;

// ----- DXR interop (Pass 6.0A, lane L4): acceleration structures, Opacity Micromaps, raytracing state objects (d3d12.h, Agility SDK 1.620) -----
//
// The frozen D3D12 contract (Native\D3D12.cs) carries the vtable slots (ComSlots: ID3D12Device5, ID3D12GraphicsCommandList4,
// ID3D12StateObjectProperties) and the barrier terms; the raytracing structures live here, sized and checked by DxrLayout.Verify.

/// <summary>DXR constants (d3d12.h D3D12_RAYTRACING_*, D3D12_STATE_SUBOBJECT_TYPE_*).</summary>
internal static class DxrApi
{
    // D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE.
    public const uint TopLevel = 0, BottomLevel = 1, OpacityMicromapArray = 2;

    // D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAGS.
    public const uint BuildNone = 0, BuildAllowUpdate = 0x1, BuildPreferFastTrace = 0x4, BuildPreferFastBuild = 0x8, BuildPerformUpdate = 0x20;

    // D3D12_RAYTRACING_GEOMETRY_TYPE and _FLAGS.
    public const uint GeometryTriangles = 0, GeometryOmmTriangles = 2;
    public const uint GeometryFlagNone = 0, GeometryFlagOpaque = 0x1, GeometryFlagNoDuplicateAnyHit = 0x2;

    // D3D12_RAYTRACING_INSTANCE_FLAGS.
    public const uint InstanceNone = 0, InstanceCullDisable = 0x1, InstanceForceOpaque = 0x4, InstanceForceNonOpaque = 0x8, InstanceDisableOmms = 0x20;

    public const uint LayoutArray = 0;

    // D3D12_RAYTRACING_OPACITY_MICROMAP_FORMAT and _STATE.
    public const uint OmmFormat2State = 1, OmmFormat4State = 2;
    public const uint OmmTransparent = 0, OmmOpaque = 1, OmmUnknownTransparent = 2, OmmUnknownOpaque = 3;

    /// <summary>D3D12_RAYTRACING_OPACITY_MICROMAP_OC1_MAX_SUBDIVISION_LEVEL.</summary>
    public const int OmmMaxSubdivision = 12;

    // Alignments (D3D12_RAYTRACING_*_BYTE_ALIGNMENT) and D3D12_SHADER_IDENTIFIER_SIZE_IN_BYTES.
    public const ulong AccelerationStructureAlignment = 256, InstanceDescAlignment = 16, OmmArrayAlignment = 128, ShaderRecordAlignment = 32,
        ShaderTableAlignment = 64;

    public const int ShaderIdentifierSize = 32;

    // State objects.
    public const uint StateObjectRaytracingPipeline = 3;
    public const uint SubobjectGlobalRootSignature = 1, SubobjectDxilLibrary = 5, SubobjectShaderConfig = 9, SubobjectHitGroup = 11, SubobjectPipelineConfig1 = 12;
    public const uint HitGroupTriangles = 0;
    public const uint PipelineFlagAllowOpacityMicromaps = 0x400;

    // DXGI formats of the geometry and the OMM index buffer.
    public const uint FormatUnknown = 0, FormatR32G32B32Float = 6, FormatR32Typeless = 39, FormatR32Uint = 42;
}

[StructLayout(LayoutKind.Sequential)]
internal struct GpuAddressAndStride
{
    public ulong Start;
    public ulong Stride;
}

[StructLayout(LayoutKind.Sequential)]
internal struct GpuAddressRange
{
    public ulong Start;
    public ulong Size;
}

[StructLayout(LayoutKind.Sequential)]
internal struct GpuAddressRangeAndStride
{
    public ulong Start;
    public ulong Size;
    public ulong Stride;
}

/// <summary>D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC (48 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RaytracingTrianglesDesc
{
    public ulong Transform3x4;
    public uint IndexFormat;
    public uint VertexFormat;
    public uint IndexCount;
    public uint VertexCount;
    public ulong IndexBuffer;
    public GpuAddressAndStride VertexBuffer;
}

/// <summary>D3D12_RAYTRACING_GEOMETRY_OMM_LINKAGE_DESC (32 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct OmmLinkageDesc
{
    public GpuAddressAndStride IndexBuffer;
    public uint IndexFormat;
    public uint BaseLocation;
    public ulong Array;
}

/// <summary>D3D12_RAYTRACING_GEOMETRY_OMM_TRIANGLES_DESC (16 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct OmmTrianglesDesc
{
    public RaytracingTrianglesDesc* Triangles;
    public OmmLinkageDesc* Linkage;
}

/// <summary>D3D12_RAYTRACING_GEOMETRY_DESC (56 bytes): type, flags, then the triangles or OMM-triangles arm.</summary>
[StructLayout(LayoutKind.Explicit, Size = 56)]
internal struct RaytracingGeometryDesc
{
    [FieldOffset(0)] public uint Type;
    [FieldOffset(4)] public uint Flags;
    [FieldOffset(8)] public RaytracingTrianglesDesc Triangles;
    [FieldOffset(8)] public OmmTrianglesDesc OmmTriangles;
}

/// <summary>D3D12_RAYTRACING_OPACITY_MICROMAP_HISTOGRAM_ENTRY (12 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct OmmHistogramEntry
{
    public uint Count;
    public uint SubdivisionLevel;
    public uint Format;
}

/// <summary>D3D12_RAYTRACING_OPACITY_MICROMAP_ARRAY_DESC (40 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct OmmArrayDesc
{
    public uint HistogramCount;
    public OmmHistogramEntry* Histogram;
    public ulong InputBuffer;
    public GpuAddressAndStride PerOmmDescs;
}

/// <summary>D3D12_RAYTRACING_OPACITY_MICROMAP_DESC (8 bytes): the data's offset, then SubdivisionLevel : 16 and Format : 16.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct OmmDesc
{
    public uint ByteOffset;
    public uint LevelAndFormat;

    public static OmmDesc Of(uint byteOffset, int level, uint format) => new() { ByteOffset = byteOffset, LevelAndFormat = (uint)level & 0xffff | format << 16 };
}

/// <summary>D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS (24 bytes).</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal unsafe struct BuildInputs
{
    [FieldOffset(0)] public uint Type;
    [FieldOffset(4)] public uint Flags;
    [FieldOffset(8)] public uint NumDescs;
    [FieldOffset(12)] public uint DescsLayout;
    [FieldOffset(16)] public ulong InstanceDescs;
    [FieldOffset(16)] public RaytracingGeometryDesc* Geometries;
    [FieldOffset(16)] public OmmArrayDesc* OmmArray;
}

/// <summary>D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC (48 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct BuildDesc
{
    public ulong Destination;
    public BuildInputs Inputs;
    public ulong Source;
    public ulong Scratch;
}

/// <summary>D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO (24 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PrebuildInfo
{
    public ulong ResultMax;
    public ulong Scratch;
    public ulong UpdateScratch;
}

/// <summary>D3D12_RAYTRACING_INSTANCE_DESC (64 bytes): a row-major 3x4 transform, InstanceID : 24 | Mask : 8, Contribution : 24 | Flags : 8, the BLAS.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct InstanceDesc
{
    public fixed float Transform[12];
    public uint IdAndMask;
    public uint ContributionAndFlags;
    public ulong AccelerationStructure;

    public readonly uint Id => IdAndMask & 0xffffff;

    public readonly uint Mask => IdAndMask >> 24;

    public readonly uint Flags => ContributionAndFlags >> 24;
}

/// <summary>D3D12_STATE_SUBOBJECT (16 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct StateSubobject
{
    public uint Type;
    public void* Desc;
}

/// <summary>D3D12_STATE_OBJECT_DESC (16 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct StateObjectDesc
{
    public uint Type;
    public uint Count;
    public StateSubobject* Subobjects;
}

/// <summary>D3D12_EXPORT_DESC (24 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ExportDesc
{
    public char* Name;
    public char* Rename;
    public uint Flags;
}

/// <summary>D3D12_DXIL_LIBRARY_DESC (32 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DxilLibraryDesc
{
    public ShaderBytecode Library;
    public uint ExportCount;
    public ExportDesc* Exports;
}

/// <summary>D3D12_HIT_GROUP_DESC (40 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HitGroupDesc
{
    public char* Export;
    public uint Type;
    public char* AnyHit;
    public char* ClosestHit;
    public char* Intersection;
}

/// <summary>D3D12_RAYTRACING_SHADER_CONFIG.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ShaderConfig
{
    public uint MaxPayloadBytes;
    public uint MaxAttributeBytes;
}

/// <summary>D3D12_RAYTRACING_PIPELINE_CONFIG1.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PipelineConfig1
{
    public uint MaxRecursion;
    public uint Flags;
}

/// <summary>D3D12_DISPATCH_RAYS_DESC (104 bytes with its tail padding).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DispatchRaysDesc
{
    public GpuAddressRange RayGeneration;
    public GpuAddressRangeAndStride Miss;
    public GpuAddressRangeAndStride HitGroups;
    public GpuAddressRangeAndStride Callable;
    public uint Width;
    public uint Height;
    public uint Depth;
}

/// <summary>The DXR calls the frozen typed refs do not carry, through their vtable slots.</summary>
internal static unsafe class DxrCalls
{
    /// <summary>ID3D12Device5::GetRaytracingAccelerationStructurePrebuildInfo.</summary>
    public static PrebuildInfo Prebuild(nint device5, in BuildInputs inputs)
    {
        PrebuildInfo info = default;
        fixed (BuildInputs* i = &inputs)
            ((delegate* unmanaged<nint, BuildInputs*, PrebuildInfo*, void>)Com.Table(device5)[ID3D12Device5Slot.GetRaytracingAccelerationStructurePrebuildInfo])(device5, i, &info);
        return info;
    }

    /// <summary>ID3D12GraphicsCommandList4::BuildRaytracingAccelerationStructure (no post-build info).</summary>
    public static void Build(nint list4, in BuildDesc desc)
    {
        fixed (BuildDesc* d = &desc)
            ((delegate* unmanaged<nint, BuildDesc*, uint, void*, void>)Com.Table(list4)[ID3D12GraphicsCommandList4Slot.BuildRaytracingAccelerationStructure])(list4, d, 0, null);
    }

    /// <summary>ID3D12Device5::CreateStateObject (an ID3D12StateObject).</summary>
    public static int CreateStateObject(nint device5, in StateObjectDesc desc, out nint state)
    {
        nint made = 0;
        var id = Iid.D3D12StateObject;
        int hr;
        fixed (StateObjectDesc* d = &desc)
            hr = ((delegate* unmanaged<nint, StateObjectDesc*, Guid*, nint*, int>)Com.Table(device5)[ID3D12Device5Slot.CreateStateObject])(device5, d, &id, &made);
        state = hr < 0 ? 0 : made;
        return hr;
    }

    /// <summary>ID3D12StateObjectProperties::GetShaderIdentifier: 32 bytes the state object keeps, or null for an unknown export.</summary>
    public static void* ShaderIdentifier(nint properties, string export)
    {
        fixed (char* name = export)
            return ((delegate* unmanaged<nint, char*, void*>)Com.Table(properties)[ID3D12StateObjectPropertiesSlot.GetShaderIdentifier])(properties, name);
    }

    public static void SetPipelineState1(nint list4, nint state) =>
        ((delegate* unmanaged<nint, nint, void>)Com.Table(list4)[ID3D12GraphicsCommandList4Slot.SetPipelineState1])(list4, state);

    public static void DispatchRays(nint list4, in DispatchRaysDesc desc)
    {
        fixed (DispatchRaysDesc* d = &desc)
            ((delegate* unmanaged<nint, DispatchRaysDesc*, void>)Com.Table(list4)[ID3D12GraphicsCommandList4Slot.DispatchRays])(list4, d);
    }
}

/// <summary>The DXR structures' sizes against d3d12.h's, for the dxr-native-layout golden and the first device made.</summary>
internal static unsafe class DxrLayout
{
    public static IReadOnlyList<(string Name, int Size, int Expected)> Sizes() =>
    [
        ("D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC", sizeof(RaytracingTrianglesDesc), 48),
        ("D3D12_RAYTRACING_GEOMETRY_OMM_LINKAGE_DESC", sizeof(OmmLinkageDesc), 32),
        ("D3D12_RAYTRACING_GEOMETRY_OMM_TRIANGLES_DESC", sizeof(OmmTrianglesDesc), 16),
        ("D3D12_RAYTRACING_GEOMETRY_DESC", sizeof(RaytracingGeometryDesc), 56),
        ("D3D12_RAYTRACING_OPACITY_MICROMAP_HISTOGRAM_ENTRY", sizeof(OmmHistogramEntry), 12),
        ("D3D12_RAYTRACING_OPACITY_MICROMAP_ARRAY_DESC", sizeof(OmmArrayDesc), 40),
        ("D3D12_RAYTRACING_OPACITY_MICROMAP_DESC", sizeof(OmmDesc), 8),
        ("D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS", sizeof(BuildInputs), 24),
        ("D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC", sizeof(BuildDesc), 48),
        ("D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO", sizeof(PrebuildInfo), 24),
        ("D3D12_RAYTRACING_INSTANCE_DESC", sizeof(InstanceDesc), 64),
        ("D3D12_STATE_SUBOBJECT", sizeof(StateSubobject), 16),
        ("D3D12_STATE_OBJECT_DESC", sizeof(StateObjectDesc), 16),
        ("D3D12_EXPORT_DESC", sizeof(ExportDesc), 24),
        ("D3D12_DXIL_LIBRARY_DESC", sizeof(DxilLibraryDesc), 32),
        ("D3D12_HIT_GROUP_DESC", sizeof(HitGroupDesc), 40),
        ("D3D12_DISPATCH_RAYS_DESC", sizeof(DispatchRaysDesc), 104),
        ("DxrPlane (DxrScene.hlsli)", sizeof(DxrPlane), 64),
        ("DxrConstants (DxrScene.hlsli)", sizeof(DxrConstants), 128),
    ];

    /// <summary>Throws when a structure's size is not d3d12.h's (an ABI slip would corrupt the driver's reads).</summary>
    public static void Verify()
    {
        foreach (var (name, size, expected) in Sizes())
        {
            if (size != expected)
                throw new InvalidOperationException($"{name} is {size} bytes here, {expected} in d3d12.h.");
        }
    }
}
