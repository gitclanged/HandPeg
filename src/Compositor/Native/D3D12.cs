using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace HandPegApp.Compositor.Native;

// ----- Direct3D 12 (d3d12.h of the Agility SDK 1.620) -----
//
// The same hand-rolled COM as D3D11.cs: raw vtables through ComSlots (generated from the SDK header's C vtables and checked there at
// compile time), blittable structs laid out as the header's (sizes and offsets checked by D3D12Layout.Verify against cl.exe's for x64 and
// ARM64), no NuGet wrappers, no allocation on the hot path. Methods the C header declares as returning a struct take it through a
// trailing out-pointer after 'this' (the Windows x64 and ARM64 C++ ABI for member functions returning a user-defined type).
// d3d12.dll is never linked: [LibraryImport] binds it on first call, made only by the compositor worker (Dx12Device.EnsureAllowedHere),
// so the editor process never loads D3D12 (Law 1/2).

/// <summary>Direct3D 12 entry points, enumerations and limits.</summary>
internal static unsafe partial class D3D12
{
    // ----- Entry points (d3d12.dll, System32; the Agility SDK's D3D12Core.dll is chosen by d3d12.dll itself) -----

    [LibraryImport("d3d12.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int D3D12CreateDevice(nint adapter, uint minimumFeatureLevel, Guid* interfaceId, nint* device);

    [LibraryImport("d3d12.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int D3D12GetDebugInterface(Guid* interfaceId, nint* debug);

    /// <summary>Configuration objects by class id (CLSID_D3D12SDKConfiguration, CLSID_D3D12DeviceFactory, ...); Windows 10 2004+ runtimes.</summary>
    [LibraryImport("d3d12.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int D3D12GetInterface(Guid* classId, Guid* interfaceId, nint* instance);

    [LibraryImport("d3d12.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int D3D12SerializeVersionedRootSignature(VersionedRootSignatureDesc* desc, nint* blob, nint* errorBlob);

    [LibraryImport("dxgi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int CreateDXGIFactory2(uint flags, Guid* interfaceId, nint* factory);

    // ----- Feature levels, shader models, tiers -----

    public const uint FeatureLevel11_0 = 0xb000, FeatureLevel11_1 = 0xb100, FeatureLevel12_0 = 0xc000, FeatureLevel12_1 = 0xc100, FeatureLevel12_2 = 0xc200;

    public const uint ShaderModel6_0 = 0x60, ShaderModel6_5 = 0x65, ShaderModel6_6 = 0x66, ShaderModel6_7 = 0x67, ShaderModel6_8 = 0x68,
        ShaderModel6_9 = 0x69, ShaderModel6_10 = 0x6a, HighestShaderModel = ShaderModel6_10;

    public const uint RaytracingTierNone = 0, RaytracingTier1_0 = 10, RaytracingTier1_1 = 11, RaytracingTier1_2 = 12;

    public const uint ResourceBindingTier1 = 1, ResourceBindingTier2 = 2, ResourceBindingTier3 = 3;

    public const uint ResourceHeapTier1 = 1, ResourceHeapTier2 = 2;

    public const uint RenderPassTier0 = 0, RenderPassTier1 = 1, RenderPassTier2 = 2;

    // ----- D3D12_FEATURE (CheckFeatureSupport) -----

    public const uint FeatureOptions = 0, FeatureArchitecture = 1, FeatureFeatureLevels = 2, FeatureFormatSupport = 3, FeatureShaderModel = 7,
        FeatureOptions1 = 8, FeatureRootSignature = 12, FeatureArchitecture1 = 16, FeatureShaderCache = 19, FeatureCommandQueuePriority = 20,
        FeatureOptions3 = 21, FeatureOptions4 = 23, FeatureOptions5 = 27, FeatureOptions7 = 32, FeatureOptions12 = 41, FeatureOptions16 = 45,
        FeatureOptions21 = 53, FeatureOptions22 = 65;

    // ----- Command lists and queues -----

    public const uint CommandListDirect = 0, CommandListBundle = 1, CommandListCompute = 2, CommandListCopy = 3, CommandListVideoDecode = 4,
        CommandListVideoProcess = 5, CommandListVideoEncode = 6;

    /// <summary>D3D12_COMMAND_QUEUE_PRIORITY: Normal, High (the preview's queues), GlobalRealtime (needs a privilege HandPeg never asks for).</summary>
    public const int QueuePriorityNormal = 0, QueuePriorityHigh = 100, QueuePriorityGlobalRealtime = 10000;

    public const uint QueueFlagNone = 0, QueueFlagDisableGpuTimeout = 1;

    public const uint FenceFlagNone = 0, FenceFlagShared = 1, FenceFlagSharedCrossAdapter = 2, FenceFlagNonMonitored = 4;

    // ----- Heaps and resources -----

    public const uint HeapTypeDefault = 1, HeapTypeUpload = 2, HeapTypeReadback = 3, HeapTypeCustom = 4, HeapTypeGpuUpload = 5;

    public const uint CpuPageUnknown = 0, CpuPageNotAvailable = 1, CpuPageWriteCombine = 2, CpuPageWriteBack = 3;

    public const uint MemoryPoolUnknown = 0, MemoryPoolL0 = 1, MemoryPoolL1 = 2;

    public const uint HeapFlagNone = 0, HeapFlagShared = 0x1, HeapFlagDenyBuffers = 0x4, HeapFlagAllowDisplay = 0x8, HeapFlagSharedCrossAdapter = 0x20,
        HeapFlagDenyRtDsTextures = 0x40, HeapFlagDenyNonRtDsTextures = 0x80, HeapFlagHardwareProtected = 0x100, HeapFlagAllowWriteWatch = 0x200,
        HeapFlagAllowShaderAtomics = 0x400, HeapFlagCreateNotResident = 0x800, HeapFlagCreateNotZeroed = 0x1000,
        HeapFlagAllowAllBuffersAndTextures = 0, HeapFlagAllowOnlyBuffers = 0xC0, HeapFlagAllowOnlyNonRtDsTextures = 0x44, HeapFlagAllowOnlyRtDsTextures = 0x84;

    public const uint DimensionUnknown = 0, DimensionBuffer = 1, DimensionTexture1D = 2, DimensionTexture2D = 3, DimensionTexture3D = 4;

    public const uint LayoutUnknown = 0, LayoutRowMajor = 1;

    public const uint ResourceFlagNone = 0, ResourceFlagAllowRenderTarget = 0x1, ResourceFlagAllowDepthStencil = 0x2, ResourceFlagAllowUnorderedAccess = 0x4,
        ResourceFlagDenyShaderResource = 0x8, ResourceFlagAllowCrossAdapter = 0x10, ResourceFlagAllowSimultaneousAccess = 0x20,
        ResourceFlagVideoDecodeReferenceOnly = 0x40, ResourceFlagRaytracingAccelerationStructure = 0x100;

    /// <summary>D3D12_RESOURCE_STATES (legacy barriers, and the initial state of CreateCommittedResource).</summary>
    public const uint StateCommon = 0, StateVertexAndConstantBuffer = 0x1, StateIndexBuffer = 0x2, StateRenderTarget = 0x4, StateUnorderedAccess = 0x8,
        StateDepthWrite = 0x10, StateDepthRead = 0x20, StateNonPixelShaderResource = 0x40, StatePixelShaderResource = 0x80, StateIndirectArgument = 0x200,
        StateCopyDest = 0x400, StateCopySource = 0x800, StateResolveDest = 0x1000, StateResolveSource = 0x2000,
        StateRaytracingAccelerationStructure = 0x400000, StateGenericRead = 0xAC3, StateAllShaderResource = 0xC0, StatePresent = 0,
        StateVideoDecodeRead = 0x10000, StateVideoDecodeWrite = 0x20000;

    /// <summary>D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES.</summary>
    public const uint AllSubresources = 0xffffffff;

    public const uint BarrierTypeTransition = 0, BarrierTypeAliasing = 1, BarrierTypeUav = 2;

    // ----- Descriptors and views -----

    public const uint DescriptorHeapCbvSrvUav = 0, DescriptorHeapSampler = 1, DescriptorHeapRtv = 2, DescriptorHeapDsv = 3;

    public const uint DescriptorHeapFlagNone = 0, DescriptorHeapFlagShaderVisible = 1;

    /// <summary>D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING: R, G, B, A as stored.</summary>
    public const uint DefaultComponentMapping = 0x1688;

    public const uint SrvDimensionBuffer = 1, SrvDimensionTexture2D = 4, SrvDimensionTexture2DArray = 5, SrvDimensionTexture3D = 8,
        SrvDimensionRaytracingAccelerationStructure = 11;

    public const uint UavDimensionBuffer = 1, UavDimensionTexture2D = 4, UavDimensionTexture2DArray = 5, UavDimensionTexture3D = 8;

    public const uint RtvDimensionTexture2D = 4;

    public const uint BufferSrvFlagRaw = 1, BufferUavFlagRaw = 1;

    // ----- Root signatures and pipelines -----

    public const uint RootSignatureVersion1_1 = 2, RootSignatureVersion1_2 = 3;

    public const uint RootParameterDescriptorTable = 0, RootParameter32BitConstants = 1, RootParameterCbv = 2, RootParameterSrv = 3, RootParameterUav = 4;

    public const uint DescriptorRangeSrv = 0, DescriptorRangeUav = 1, DescriptorRangeCbv = 2, DescriptorRangeSampler = 3;

    /// <summary>D3D12_DESCRIPTOR_RANGE_FLAG_DESCRIPTORS_VOLATILE | DATA_VOLATILE: a table whose descriptors may change between recordings.</summary>
    public const uint DescriptorRangeFlagVolatile = 0x1 | 0x2;

    public const uint RootDescriptorFlagDataStaticWhileSetAtExecute = 0x4;

    /// <summary>D3D12_DESCRIPTOR_RANGE_OFFSET_APPEND.</summary>
    public const uint RangeOffsetAppend = 0xffffffff;

    public const uint ShaderVisibilityAll = 0, ShaderVisibilityVertex = 1, ShaderVisibilityPixel = 5;

    public const uint RootSignatureFlagNone = 0, RootSignatureFlagAllowInputAssemblerInputLayout = 0x1,
        RootSignatureFlagCbvSrvUavHeapDirectlyIndexed = 0x400, RootSignatureFlagSamplerHeapDirectlyIndexed = 0x800;

    public const uint FilterMinMagMipPoint = 0, FilterMinMagMipLinear = 0x15;

    public const uint AddressWrap = 1, AddressMirror = 2, AddressClamp = 3, AddressBorder = 4;

    public const uint ComparisonNever = 1;

    public const uint BorderTransparentBlack = 0, BorderOpaqueBlack = 1, BorderOpaqueWhite = 2;

    public const uint PrimitiveTopologyTypeTriangle = 3;

    /// <summary>D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST and TRIANGLESTRIP (IASetPrimitiveTopology).</summary>
    public const uint TopologyTriangleList = 4, TopologyTriangleStrip = 5;

    public const uint FillSolid = 3, CullNone = 1;

    public const uint BlendZero = 1, BlendOne = 2, BlendSrcAlpha = 5, BlendInvSrcAlpha = 6, BlendOpAdd = 1, LogicOpNoop = 4, ColorWriteAll = 0xF;

    public const uint PipelineStateFlagNone = 0;

    // ----- Enhanced barriers (d3d12.h D3D12_BARRIER_*; ID3D12GraphicsCommandList7::Barrier) -----

    public const uint BarrierGlobal = 0, BarrierTexture = 1, BarrierBuffer = 2;

    public const uint SyncNone = 0, SyncAll = 0x1, SyncDraw = 0x2, SyncIndexInput = 0x4, SyncVertexShading = 0x8, SyncPixelShading = 0x10,
        SyncDepthStencil = 0x20, SyncRenderTarget = 0x40, SyncComputeShading = 0x80, SyncRaytracing = 0x100, SyncCopy = 0x200, SyncResolve = 0x400,
        SyncExecuteIndirect = 0x800, SyncAllShading = 0x1000, SyncNonPixelShading = 0x2000, SyncClearUnorderedAccessView = 0x8000,
        SyncVideoDecode = 0x100000, SyncVideoProcess = 0x200000, SyncBuildRaytracingAccelerationStructure = 0x800000,
        SyncCopyRaytracingAccelerationStructure = 0x1000000, SyncSplit = 0x80000000;

    public const uint AccessCommon = 0, AccessVertexBuffer = 0x1, AccessConstantBuffer = 0x2, AccessIndexBuffer = 0x4, AccessRenderTarget = 0x8,
        AccessUnorderedAccess = 0x10, AccessDepthStencilWrite = 0x20, AccessDepthStencilRead = 0x40, AccessShaderResource = 0x80,
        AccessIndirectArgument = 0x200, AccessCopyDest = 0x400, AccessCopySource = 0x800, AccessResolveDest = 0x1000, AccessResolveSource = 0x2000,
        AccessRaytracingAccelerationStructureRead = 0x4000, AccessRaytracingAccelerationStructureWrite = 0x8000, AccessVideoDecodeRead = 0x20000,
        AccessVideoDecodeWrite = 0x40000, AccessNoAccess = 0x80000000;

    public const uint LayoutUndefined = 0xffffffff, LayoutCommon = 0, LayoutPresent = 0, LayoutGenericRead = 1, LayoutRenderTarget = 2,
        LayoutUnorderedAccess = 3, LayoutDepthStencilWrite = 4, LayoutDepthStencilRead = 5, LayoutShaderResource = 6, LayoutCopySource = 7,
        LayoutCopyDest = 8, LayoutVideoDecodeRead = 12, LayoutVideoDecodeWrite = 13, LayoutDirectQueueCommon = 18, LayoutDirectQueueGenericRead = 19,
        LayoutDirectQueueUnorderedAccess = 20, LayoutDirectQueueShaderResource = 21, LayoutDirectQueueCopySource = 22, LayoutDirectQueueCopyDest = 23,
        LayoutComputeQueueCommon = 24, LayoutComputeQueueGenericRead = 25, LayoutComputeQueueUnorderedAccess = 26, LayoutComputeQueueShaderResource = 27,
        LayoutComputeQueueCopySource = 28, LayoutComputeQueueCopyDest = 29, LayoutVideoQueueCommon = 30;

    public const uint TextureBarrierFlagNone = 0, TextureBarrierFlagDiscard = 1;

    // ----- Render passes (ID3D12GraphicsCommandList4::BeginRenderPass; tile-based GPUs skip loads and stores they are told to) -----

    public const uint RenderPassBeginDiscard = 0, RenderPassBeginPreserve = 1, RenderPassBeginClear = 2, RenderPassBeginNoAccess = 3;

    public const uint RenderPassEndDiscard = 0, RenderPassEndPreserve = 1, RenderPassEndResolve = 2, RenderPassEndNoAccess = 3;

    public const uint RenderPassFlagNone = 0, RenderPassFlagAllowUavWrites = 0x1;

    // ----- Residency (ID3D12Device1::SetResidencyPriority) -----

    public const uint ResidencyMinimum = 0x28000000, ResidencyLow = 0x50000000, ResidencyNormal = 0x78000000, ResidencyHigh = 0xa0010000,
        ResidencyMaximum = 0xc8000000;

    // ----- DRED (d3d12.h D3D12_DRED_*) -----

    public const uint DredSystemControlled = 0, DredForcedOff = 1, DredForcedOn = 2;

    public const uint DredDeviceUnknown = 0, DredDeviceHung = 3, DredDeviceFault = 6, DredDevicePageFault = 7;

    /// <summary>GENERIC_ALL, the access of CreateSharedHandle / OpenSharedHandleByName for fences and heaps shared with the AI worker.</summary>
    public const uint GenericAll = 0x10000000;

    /// <summary>D3D12_REQ_TEXTURE2D_U_OR_V_DIMENSION.</summary>
    public const int MaxTexture2D = 16384;

    /// <summary>D3D12_DEFAULT_RESOURCE_PLACEMENT_ALIGNMENT (64 KB) and D3D12_CONSTANT_BUFFER_DATA_PLACEMENT_ALIGNMENT (256 B).</summary>
    public const ulong PlacementAlignment = 65536, ConstantBufferAlignment = 256;

    /// <summary>D3D12_TEXTURE_DATA_PITCH_ALIGNMENT and D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT.</summary>
    public const uint TexturePitchAlignment = 256, TexturePlacementAlignment = 512;

    /// <summary>
    /// D3D12_AUTO_BREADCRUMB_OP names by value (D3D12_MARKER_API order, 0 = SetMarker), for DRED reports; out-of-range values print as numbers.
    /// </summary>
    public static readonly string[] BreadcrumbOps =
    [
        "SetMarker", "BeginEvent", "EndEvent", "DrawInstanced", "DrawIndexedInstanced", "ExecuteIndirect", "Dispatch", "CopyBufferRegion",
        "CopyTextureRegion", "CopyResource", "CopyTiles", "ResolveSubresource", "ClearRenderTargetView", "ClearUnorderedAccessView",
        "ClearDepthStencilView", "ResourceBarrier", "ExecuteBundle", "Present", "ResolveQueryData", "BeginSubmission", "EndSubmission",
        "DecodeFrame", "ProcessFrames", "AtomicCopyBufferUint", "AtomicCopyBufferUint64", "ResolveSubresourceRegion", "WriteBufferImmediate",
        "DecodeFrame1", "SetProtectedResourceSession", "DecodeFrame2", "ProcessFrames1", "BuildRaytracingAccelerationStructure",
        "EmitRaytracingAccelerationStructurePostbuildInfo", "CopyRaytracingAccelerationStructure", "DispatchRays", "InitializeMetaCommand",
        "ExecuteMetaCommand", "EstimateMotion", "ResolveMotionVectorHeap", "SetPipelineState1", "InitializeExtensionCommand",
        "ExecuteExtensionCommand", "DispatchMesh", "EncodeFrame", "ResolveEncoderOutputMetadata", "Barrier", "BeginCommandList",
        "DispatchGraph", "SetProgram",
    ];

    public static string BreadcrumbOpName(uint op) => op < BreadcrumbOps.Length ? BreadcrumbOps[op] : op.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>ID3D12Object::SetName (debug layer, PIX and DRED reports name the object); ignored when it fails.</summary>
    public static void Name(nint instance, string name)
    {
        if (instance == 0)
            return;
        fixed (char* text = name)
            ((delegate* unmanaged<nint, char*, int>)Com.Table(instance)[ID3D12ObjectSlot.SetName])(instance, text);
    }

    /// <summary>A D3D12_RESOURCE_DESC for a 2D texture.</summary>
    public static ResourceDesc Texture2D(int width, int height, uint format, uint flags = ResourceFlagNone, ushort mipLevels = 1, ushort arraySize = 1) => new()
    {
        Dimension = DimensionTexture2D,
        Width = (ulong)Math.Clamp(width, 1, MaxTexture2D),
        Height = (uint)Math.Clamp(height, 1, MaxTexture2D),
        DepthOrArraySize = arraySize,
        MipLevels = mipLevels,
        Format = format,
        SampleCount = 1,
        Layout = LayoutUnknown,
        Flags = flags,
    };

    /// <summary>A D3D12_RESOURCE_DESC for a buffer.</summary>
    public static ResourceDesc Buffer(ulong bytes, uint flags = ResourceFlagNone) => new()
    {
        Dimension = DimensionBuffer,
        Width = Math.Max(bytes, 1),
        Height = 1,
        DepthOrArraySize = 1,
        MipLevels = 1,
        SampleCount = 1,
        Layout = LayoutRowMajor,
        Flags = flags,
    };

    public static HeapProperties Heap(uint type) => new() { Type = type, CreationNodeMask = 1, VisibleNodeMask = 1 };

    /// <summary>The message of a D3D blob (ID3DBlob: GetBufferPointer 3, GetBufferSize 4) as text; empty for none.</summary>
    public static string BlobText(nint blob)
    {
        if (blob == 0)
            return "";
        var pointer = ((delegate* unmanaged<nint, byte*>)Com.Table(blob)[IUnknownSlot.End])(blob);
        var size = (int)((delegate* unmanaged<nint, nuint>)Com.Table(blob)[IUnknownSlot.End + 1])(blob);
        return pointer == null ? "" : Encoding.UTF8.GetString(pointer, size).TrimEnd('\0', '\r', '\n');
    }

    /// <summary>The bytes of a D3D blob (pointer, size); the blob keeps them.</summary>
    public static (nint Pointer, nuint Size) BlobBytes(nint blob) => blob == 0 ? (0, 0)
        : ((nint)((delegate* unmanaged<nint, byte*>)Com.Table(blob)[IUnknownSlot.End])(blob), ((delegate* unmanaged<nint, nuint>)Com.Table(blob)[IUnknownSlot.End + 1])(blob));
}

/// <summary>
/// DXGI_FORMAT values the D3D12 path uses (dxgiformat.h), defined here so the D3D12 compositor needs nothing of D3D11.cs (the legacy
/// DxgiFormat class there carries the same numbers).
/// </summary>
internal static class Dxgi12Format
{
    public const uint Unknown = 0, R32G32B32A32Float = 2, R16G16B16A16Float = 10, R16G16B16A16Unorm = 11, R32G32Float = 16, R10G10B10A2Unorm = 24,
        R11G11B10Float = 26, R8G8B8A8Unorm = 28, R8G8B8A8UnormSrgb = 29, R8G8B8A8Uint = 30, R16G16Float = 34, R16G16Unorm = 35, R32Typeless = 39,
        R32Float = 41, R32Uint = 42, R8G8Unorm = 49, R16Float = 54, R16Unorm = 56, R16Uint = 57, R8Unorm = 61, B8G8R8A8Unorm = 87,
        B8G8R8A8UnormSrgb = 91, Nv12 = 103, P010 = 104;

    /// <summary>Bytes per pixel of the single-plane formats above (NV12/P010 count their luma plane's 1/2 bytes); 4 for anything else.</summary>
    public static int BytesPerPixel(uint format) => format switch
    {
        R32G32B32A32Float => 16,
        R16G16B16A16Float or R16G16B16A16Unorm or R32G32Float => 8,
        R16G16Float or R16G16Unorm or R32Float or R32Uint or R32Typeless or R8G8B8A8Unorm or R8G8B8A8UnormSrgb or R8G8B8A8Uint
            or R10G10B10A2Unorm or R11G11B10Float or B8G8R8A8Unorm or B8G8R8A8UnormSrgb => 4,
        R8G8Unorm or R16Float or R16Unorm or R16Uint or P010 => 2,
        R8Unorm or Nv12 => 1,
        _ => 4,
    };
}

// ----- Structures (d3d12.h; x64 and ARM64 share one layout) -----

[StructLayout(LayoutKind.Sequential)]
internal struct CommandQueueDesc
{
    public uint Type;
    public int Priority;
    public uint Flags;
    public uint NodeMask;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HeapProperties
{
    public uint Type;
    public uint CpuPageProperty;
    public uint MemoryPoolPreference;
    public uint CreationNodeMask;
    public uint VisibleNodeMask;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HeapDesc
{
    public ulong SizeInBytes;
    public HeapProperties Properties;
    public ulong Alignment;
    public uint Flags;
}

/// <summary>D3D12_RESOURCE_DESC (DXGI_SAMPLE_DESC inlined as SampleCount, SampleQuality).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ResourceDesc
{
    public uint Dimension;
    public ulong Alignment;
    public ulong Width;
    public uint Height;
    public ushort DepthOrArraySize;
    public ushort MipLevels;
    public uint Format;
    public uint SampleCount;
    public uint SampleQuality;
    public uint Layout;
    public uint Flags;
}

/// <summary>
/// D3D12_RESOURCE_DESC1 (ID3D12Device10 creation methods): <see cref="ResourceDesc"/>'s fields, then the sampler-feedback mip region in what
/// is that struct's tail padding (64 bytes, not 56 + 12).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 64)]
internal struct ResourceDesc1
{
    [FieldOffset(0)] public uint Dimension;
    [FieldOffset(8)] public ulong Alignment;
    [FieldOffset(16)] public ulong Width;
    [FieldOffset(24)] public uint Height;
    [FieldOffset(28)] public ushort DepthOrArraySize;
    [FieldOffset(30)] public ushort MipLevels;
    [FieldOffset(32)] public uint Format;
    [FieldOffset(36)] public uint SampleCount;
    [FieldOffset(40)] public uint SampleQuality;
    [FieldOffset(44)] public uint Layout;
    [FieldOffset(48)] public uint Flags;
    [FieldOffset(52)] public uint MipRegionWidth;
    [FieldOffset(56)] public uint MipRegionHeight;
    [FieldOffset(60)] public uint MipRegionDepth;

    public static ResourceDesc1 From(in ResourceDesc desc) => new()
    {
        Dimension = desc.Dimension,
        Alignment = desc.Alignment,
        Width = desc.Width,
        Height = desc.Height,
        DepthOrArraySize = desc.DepthOrArraySize,
        MipLevels = desc.MipLevels,
        Format = desc.Format,
        SampleCount = desc.SampleCount,
        SampleQuality = desc.SampleQuality,
        Layout = desc.Layout,
        Flags = desc.Flags,
    };
}

/// <summary>D3D12_RESOURCE_ALLOCATION_INFO.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ResourceAllocationInfo
{
    public ulong SizeInBytes;
    public ulong Alignment;
}

/// <summary>D3D12_CLEAR_VALUE for a colour target (the depth-stencil arm of the union is never used).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ClearValue
{
    public uint Format;
    public float R, G, B, A;
}

/// <summary>D3D12_RANGE (bytes; Begin == End means "none read" for Map).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Range12
{
    public nuint Begin;
    public nuint End;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DescriptorHeapDesc
{
    public uint Type;
    public uint NumDescriptors;
    public uint Flags;
    public uint NodeMask;
}

/// <summary>D3D12_CPU_DESCRIPTOR_HANDLE.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CpuDescriptor
{
    public nuint Ptr;

    public readonly CpuDescriptor Offset(uint index, uint increment) => new() { Ptr = Ptr + (nuint)index * increment };
}

/// <summary>D3D12_GPU_DESCRIPTOR_HANDLE.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuDescriptor
{
    public ulong Ptr;

    public readonly GpuDescriptor Offset(uint index, uint increment) => new() { Ptr = Ptr + (ulong)index * increment };
}

/// <summary>D3D12_SHADER_RESOURCE_VIEW_DESC: format, dimension, mapping, then the dimension's union arm (24 bytes; Texture2D or Buffer used).</summary>
[StructLayout(LayoutKind.Explicit, Size = 40)]
internal struct ShaderResourceViewDesc12
{
    [FieldOffset(0)] public uint Format;
    [FieldOffset(4)] public uint ViewDimension;
    [FieldOffset(8)] public uint Shader4ComponentMapping;

    // Texture2D: MostDetailedMip, MipLevels, PlaneSlice, ResourceMinLODClamp.
    [FieldOffset(16)] public uint Texture2DMostDetailedMip;
    [FieldOffset(20)] public uint Texture2DMipLevels;
    [FieldOffset(24)] public uint Texture2DPlaneSlice;
    [FieldOffset(28)] public float Texture2DMinLodClamp;

    // Buffer: FirstElement (UINT64), NumElements, StructureByteStride, Flags.
    [FieldOffset(16)] public ulong BufferFirstElement;
    [FieldOffset(24)] public uint BufferNumElements;
    [FieldOffset(28)] public uint BufferStructureByteStride;
    [FieldOffset(32)] public uint BufferFlags;

    // RaytracingAccelerationStructure: Location (GPU virtual address).
    [FieldOffset(16)] public ulong AccelerationStructure;
}

/// <summary>D3D12_UNORDERED_ACCESS_VIEW_DESC: format, dimension, then the dimension's union arm (Texture2D or Buffer used; 40 bytes in 1.620).</summary>
[StructLayout(LayoutKind.Explicit, Size = 48)]
internal struct UnorderedAccessViewDesc12
{
    [FieldOffset(0)] public uint Format;
    [FieldOffset(4)] public uint ViewDimension;

    // Texture2D: MipSlice, PlaneSlice.
    [FieldOffset(8)] public uint Texture2DMipSlice;
    [FieldOffset(12)] public uint Texture2DPlaneSlice;

    // Buffer: FirstElement, NumElements, StructureByteStride, CounterOffsetInBytes, Flags.
    [FieldOffset(8)] public ulong BufferFirstElement;
    [FieldOffset(16)] public uint BufferNumElements;
    [FieldOffset(20)] public uint BufferStructureByteStride;
    [FieldOffset(24)] public ulong BufferCounterOffsetInBytes;
    [FieldOffset(32)] public uint BufferFlags;
}

/// <summary>D3D12_RENDER_TARGET_VIEW_DESC (Texture2D arm: MipSlice, PlaneSlice; the union is 8-aligned by the buffer arm).</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct RenderTargetViewDesc12
{
    [FieldOffset(0)] public uint Format;
    [FieldOffset(4)] public uint ViewDimension;
    [FieldOffset(8)] public uint Texture2DMipSlice;
    [FieldOffset(12)] public uint Texture2DPlaneSlice;
}

/// <summary>D3D12_CONSTANT_BUFFER_VIEW_DESC.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ConstantBufferViewDesc
{
    public ulong BufferLocation;
    public uint SizeInBytes;
}

/// <summary>D3D12_SHADER_BYTECODE.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ShaderBytecode
{
    public void* Code;
    public nuint Length;
}

/// <summary>D3D12_CACHED_PIPELINE_STATE.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CachedPipelineState
{
    public void* Blob;
    public nuint Size;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ComputePipelineStateDesc
{
    public nint RootSignature;
    public ShaderBytecode CS;
    public uint NodeMask;
    public CachedPipelineState CachedPso;
    public uint Flags;
}

/// <summary>D3D12_RENDER_TARGET_BLEND_DESC.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RenderTargetBlendDesc12
{
    public int BlendEnable;
    public int LogicOpEnable;
    public uint SrcBlend;
    public uint DestBlend;
    public uint BlendOp;
    public uint SrcBlendAlpha;
    public uint DestBlendAlpha;
    public uint BlendOpAlpha;
    public uint LogicOp;
    public byte RenderTargetWriteMask;
}

[InlineArray(8)]
internal struct RenderTargetBlendDescs12
{
    private RenderTargetBlendDesc12 _first;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BlendDesc12
{
    public int AlphaToCoverageEnable;
    public int IndependentBlendEnable;
    public RenderTargetBlendDescs12 RenderTarget;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RasterizerDesc12
{
    public uint FillMode;
    public uint CullMode;
    public int FrontCounterClockwise;
    public int DepthBias;
    public float DepthBiasClamp;
    public float SlopeScaledDepthBias;
    public int DepthClipEnable;
    public int MultisampleEnable;
    public int AntialiasedLineEnable;
    public uint ForcedSampleCount;
    public uint ConservativeRaster;
}

/// <summary>D3D12_DEPTH_STENCIL_DESC (stencil op descs inlined as 8 values; HandPeg never enables depth or stencil).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DepthStencilDesc12
{
    public int DepthEnable;
    public uint DepthWriteMask;
    public uint DepthFunc;
    public int StencilEnable;
    public byte StencilReadMask;
    public byte StencilWriteMask;
    public fixed uint StencilOps[8];
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct StreamOutputDesc12
{
    public nint SoDeclaration;
    public uint NumEntries;
    public nint BufferStrides;
    public uint NumStrides;
    public uint RasterizedStream;
}

[StructLayout(LayoutKind.Sequential)]
internal struct InputLayoutDesc12
{
    public nint InputElementDescs;
    public uint NumElements;
}

/// <summary>D3D12_GRAPHICS_PIPELINE_STATE_DESC (656 bytes on 64-bit).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct GraphicsPipelineStateDesc
{
    public nint RootSignature;
    public ShaderBytecode VS;
    public ShaderBytecode PS;
    public ShaderBytecode DS;
    public ShaderBytecode HS;
    public ShaderBytecode GS;
    public StreamOutputDesc12 StreamOutput;
    public BlendDesc12 BlendState;
    public uint SampleMask;
    public RasterizerDesc12 RasterizerState;
    public DepthStencilDesc12 DepthStencilState;
    public InputLayoutDesc12 InputLayout;
    public uint IBStripCutValue;
    public uint PrimitiveTopologyType;
    public uint NumRenderTargets;
    public fixed uint RtvFormats[8];
    public uint DsvFormat;
    public uint SampleCount;
    public uint SampleQuality;
    public uint NodeMask;
    public CachedPipelineState CachedPso;
    public uint Flags;
}

/// <summary>D3D12_DESCRIPTOR_RANGE1.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DescriptorRange1
{
    public uint RangeType;
    public uint NumDescriptors;
    public uint BaseShaderRegister;
    public uint RegisterSpace;
    public uint Flags;
    public uint OffsetInDescriptorsFromTableStart;
}

/// <summary>D3D12_ROOT_PARAMETER1: type, the union (table: count + ranges pointer; constants: register, space, count; descriptor: register, space, flags), visibility.</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
internal unsafe struct RootParameter1
{
    [FieldOffset(0)] public uint ParameterType;

    [FieldOffset(8)] public uint TableRangeCount;
    [FieldOffset(16)] public DescriptorRange1* TableRanges;

    [FieldOffset(8)] public uint ShaderRegister;
    [FieldOffset(12)] public uint RegisterSpace;
    [FieldOffset(16)] public uint Num32BitValuesOrFlags;

    [FieldOffset(24)] public uint ShaderVisibility;
}

/// <summary>D3D12_STATIC_SAMPLER_DESC.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct StaticSamplerDesc
{
    public uint Filter;
    public uint AddressU;
    public uint AddressV;
    public uint AddressW;
    public float MipLodBias;
    public uint MaxAnisotropy;
    public uint ComparisonFunc;
    public uint BorderColor;
    public float MinLod;
    public float MaxLod;
    public uint ShaderRegister;
    public uint RegisterSpace;
    public uint ShaderVisibility;
}

/// <summary>D3D12_VERSIONED_ROOT_SIGNATURE_DESC with the 1.1 arm (D3D12_ROOT_SIGNATURE_DESC1).</summary>
[StructLayout(LayoutKind.Explicit, Size = 48)]
internal unsafe struct VersionedRootSignatureDesc
{
    [FieldOffset(0)] public uint Version;
    [FieldOffset(8)] public uint NumParameters;
    [FieldOffset(16)] public RootParameter1* Parameters;
    [FieldOffset(24)] public uint NumStaticSamplers;
    [FieldOffset(32)] public StaticSamplerDesc* StaticSamplers;
    [FieldOffset(40)] public uint Flags;
}

/// <summary>D3D12_RESOURCE_BARRIER (legacy): type, flags, then the transition arm (resource, subresource, before, after) or aliasing/UAV.</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
internal struct ResourceBarrier
{
    [FieldOffset(0)] public uint Type;
    [FieldOffset(4)] public uint Flags;
    [FieldOffset(8)] public nint Resource;
    [FieldOffset(16)] public uint Subresource;
    [FieldOffset(20)] public uint StateBefore;
    [FieldOffset(24)] public uint StateAfter;

    // Aliasing: before (at 8) and after (at 16) resources.
    [FieldOffset(16)] public nint ResourceAfter;

    public static ResourceBarrier Transition(nint resource, uint before, uint after, uint subresource = D3D12.AllSubresources) =>
        new() { Type = D3D12.BarrierTypeTransition, Resource = resource, Subresource = subresource, StateBefore = before, StateAfter = after };

    public static ResourceBarrier Uav(nint resource) => new() { Type = D3D12.BarrierTypeUav, Resource = resource };

    public static ResourceBarrier Aliasing(nint before, nint after) => new() { Type = D3D12.BarrierTypeAliasing, Resource = before, ResourceAfter = after };
}

/// <summary>D3D12_GLOBAL_BARRIER.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GlobalBarrier
{
    public uint SyncBefore;
    public uint SyncAfter;
    public uint AccessBefore;
    public uint AccessAfter;
}

/// <summary>D3D12_BARRIER_SUBRESOURCE_RANGE (IndexOrFirstMipLevel 0xffffffff = every subresource).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct BarrierSubresourceRange
{
    public uint IndexOrFirstMipLevel;
    public uint NumMipLevels;
    public uint FirstArraySlice;
    public uint NumArraySlices;
    public uint FirstPlane;
    public uint NumPlanes;

    public static BarrierSubresourceRange All => new() { IndexOrFirstMipLevel = 0xffffffff };
}

/// <summary>D3D12_TEXTURE_BARRIER.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct TextureBarrier
{
    public uint SyncBefore;
    public uint SyncAfter;
    public uint AccessBefore;
    public uint AccessAfter;
    public uint LayoutBefore;
    public uint LayoutAfter;
    public nint Resource;
    public BarrierSubresourceRange Subresources;
    public uint Flags;
}

/// <summary>D3D12_BUFFER_BARRIER (Offset 0, Size UINT64_MAX: the whole buffer).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct BufferBarrier
{
    public uint SyncBefore;
    public uint SyncAfter;
    public uint AccessBefore;
    public uint AccessAfter;
    public nint Resource;
    public ulong Offset;
    public ulong Size;
}

/// <summary>D3D12_BARRIER_GROUP: type, count, then a pointer to that many global, texture or buffer barriers.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct BarrierGroup
{
    public uint Type;
    public uint NumBarriers;
    public void* Barriers;
}

/// <summary>D3D12_TEXTURE_COPY_LOCATION: resource, type (0 subresource index, 1 placed footprint), then the arm.</summary>
[StructLayout(LayoutKind.Explicit, Size = 48)]
internal struct TextureCopyLocation
{
    [FieldOffset(0)] public nint Resource;
    [FieldOffset(8)] public uint Type;
    [FieldOffset(16)] public uint SubresourceIndex;

    // PlacedFootprint: Offset (UINT64), then D3D12_SUBRESOURCE_FOOTPRINT (Format, Width, Height, Depth, RowPitch).
    [FieldOffset(16)] public ulong FootprintOffset;
    [FieldOffset(24)] public uint FootprintFormat;
    [FieldOffset(28)] public uint FootprintWidth;
    [FieldOffset(32)] public uint FootprintHeight;
    [FieldOffset(36)] public uint FootprintDepth;
    [FieldOffset(40)] public uint FootprintRowPitch;

    public const uint TypeSubresourceIndex = 0, TypePlacedFootprint = 1;
}

/// <summary>D3D12_PLACED_SUBRESOURCE_FOOTPRINT (GetCopyableFootprints).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PlacedSubresourceFootprint
{
    public ulong Offset;
    public uint Format;
    public uint Width;
    public uint Height;
    public uint Depth;
    public uint RowPitch;
}

/// <summary>D3D12_VIEWPORT.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Viewport12
{
    public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth;
}

/// <summary>D3D12_RECT (scissor).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Rect12
{
    public int Left, Top, Right, Bottom;
}

/// <summary>
/// D3D12_RENDER_PASS_RENDER_TARGET_DESC: the view, then D3D12_RENDER_PASS_BEGINNING_ACCESS (type + clear value) and
/// D3D12_RENDER_PASS_ENDING_ACCESS (type + the resolve arm, unused: HandPeg never resolves in a pass).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 88)]
internal struct RenderPassRenderTargetDesc
{
    [FieldOffset(0)] public CpuDescriptor CpuDescriptor;
    [FieldOffset(8)] public uint BeginningAccessType;
    [FieldOffset(12)] public ClearValue Clear;
    [FieldOffset(32)] public uint EndingAccessType;
}

// ----- Feature data (CheckFeatureSupport) -----

[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataOptions
{
    public int DoublePrecisionFloatShaderOps;
    public int OutputMergerLogicOp;
    public uint MinPrecisionSupport;
    public uint TiledResourcesTier;
    public uint ResourceBindingTier;
    public int PSSpecifiedStencilRefSupported;
    public int TypedUavLoadAdditionalFormats;
    public int RovsSupported;
    public uint ConservativeRasterizationTier;
    public uint MaxGpuVirtualAddressBitsPerResource;
    public int StandardSwizzle64KBSupported;
    public uint CrossNodeSharingTier;
    public int CrossAdapterRowMajorTextureSupported;
    public int VPAndRTArrayIndexFromAnyShaderFeedingRasterizerSupportedWithoutGSEmulation;
    public uint ResourceHeapTier;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataOptions1
{
    public int WaveOps;
    public uint WaveLaneCountMin;
    public uint WaveLaneCountMax;
    public uint TotalLaneCount;
    public int ExpandedComputeResourceStates;
    public int Int64ShaderOps;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataOptions4
{
    public int Msaa64KBAlignedTextureSupported;
    public uint SharedResourceCompatibilityTier;
    public int Native16BitShaderOpsSupported;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataOptions5
{
    public int SrvOnlyTiledResourceTier3;
    public uint RenderPassesTier;
    public uint RaytracingTier;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataOptions12
{
    public int MSPrimitivesPipelineStatisticIncludesCulledPrimitives;
    public int EnhancedBarriersSupported;
    public int RelaxedFormatCastingSupported;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataOptions16
{
    public int DynamicDepthBiasSupported;
    public int GpuUploadHeapSupported;
}

/// <summary>D3D12_FEATURE_DATA_D3D12_OPTIONS22 (Agility SDK 1.7xx/1.62x runtimes): whether DXR 1.2 SER actually reorders threads.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataOptions22
{
    public int ShaderExecutionReorderingActuallyReorders;
    public int CreateByteOffsetViewsSupported;
    public uint Max1DDispatchSize;
    public uint Max1DDispatchMeshSize;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataArchitecture1
{
    public uint NodeIndex;
    public int TileBasedRenderer;
    public int Uma;
    public int CacheCoherentUma;
    public int IsolatedMmu;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataShaderModel
{
    public uint HighestShaderModel;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FeatureDataFeatureLevels
{
    public uint NumFeatureLevels;
    public uint* FeatureLevelsRequested;
    public uint MaxSupportedFeatureLevel;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataCommandQueuePriority
{
    public uint CommandListType;
    public uint Priority;
    public int PriorityForTypeIsSupported;
}

// ----- DRED output (d3d12.h D3D12_AUTO_BREADCRUMB_NODE1, D3D12_DRED_*_OUTPUT*) -----

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct AutoBreadcrumbNode1
{
    public byte* CommandListDebugNameA;
    public char* CommandListDebugNameW;
    public byte* CommandQueueDebugNameA;
    public char* CommandQueueDebugNameW;
    public nint CommandList;
    public nint CommandQueue;
    public uint BreadcrumbCount;
    public uint* LastBreadcrumbValue;
    public uint* CommandHistory;
    public AutoBreadcrumbNode1* Next;
    public uint BreadcrumbContextsCount;
    public DredBreadcrumbContext* BreadcrumbContexts;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DredBreadcrumbContext
{
    public uint BreadcrumbIndex;
    public char* ContextString;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DredAllocationNode1
{
    public byte* ObjectNameA;
    public char* ObjectNameW;
    public uint AllocationType;
    public DredAllocationNode1* Next;
    public nint Object;
}

/// <summary>D3D12_DRED_PAGE_FAULT_OUTPUT2 (its first three fields are D3D12_DRED_PAGE_FAULT_OUTPUT1).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DredPageFaultOutput2
{
    public ulong PageFaultVa;
    public DredAllocationNode1* HeadExistingAllocationNode;
    public DredAllocationNode1* HeadRecentFreedAllocationNode;
    public uint PageFaultFlags;
}

/// <summary>D3D12_DEVICE_CONFIGURATION_DESC (ID3D12DeviceConfiguration::GetDesc): the SDK version the device actually runs.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DeviceConfigurationDesc
{
    public uint Flags;
    public uint GpuBasedValidationFlags;
    public uint SdkVersion;
    public uint NumEnabledExperimentalFeatures;
}

/// <summary>
/// Layout guard for the structures above: their sizes as d3d12.h gives them (cl.exe, x64 and ARM64 alike). Checked once when the first
/// D3D12 device is made (<see cref="Verify"/>); a mismatch is a build fault, never a driver's.
/// </summary>
internal static class D3D12Layout
{
    private static bool _verified;

    internal static readonly (string Name, int Size, int Expected)[] Sizes =
    [
        (nameof(CommandQueueDesc), Unsafe.SizeOf<CommandQueueDesc>(), 16),
        (nameof(HeapProperties), Unsafe.SizeOf<HeapProperties>(), 20),
        (nameof(HeapDesc), Unsafe.SizeOf<HeapDesc>(), 48),
        (nameof(ResourceDesc), Unsafe.SizeOf<ResourceDesc>(), 56),
        (nameof(ResourceDesc1), Unsafe.SizeOf<ResourceDesc1>(), 64),
        (nameof(ClearValue), Unsafe.SizeOf<ClearValue>(), 20),
        (nameof(ShaderResourceViewDesc12), Unsafe.SizeOf<ShaderResourceViewDesc12>(), 40),
        (nameof(UnorderedAccessViewDesc12), Unsafe.SizeOf<UnorderedAccessViewDesc12>(), 48),
        (nameof(RenderTargetViewDesc12), Unsafe.SizeOf<RenderTargetViewDesc12>(), 24),
        (nameof(ComputePipelineStateDesc), Unsafe.SizeOf<ComputePipelineStateDesc>(), 56),
        (nameof(RenderTargetBlendDesc12), Unsafe.SizeOf<RenderTargetBlendDesc12>(), 40),
        (nameof(BlendDesc12), Unsafe.SizeOf<BlendDesc12>(), 328),
        (nameof(RasterizerDesc12), Unsafe.SizeOf<RasterizerDesc12>(), 44),
        (nameof(DepthStencilDesc12), Unsafe.SizeOf<DepthStencilDesc12>(), 52),
        (nameof(GraphicsPipelineStateDesc), Unsafe.SizeOf<GraphicsPipelineStateDesc>(), 656),
        (nameof(DescriptorRange1), Unsafe.SizeOf<DescriptorRange1>(), 24),
        (nameof(RootParameter1), Unsafe.SizeOf<RootParameter1>(), 32),
        (nameof(StaticSamplerDesc), Unsafe.SizeOf<StaticSamplerDesc>(), 52),
        (nameof(VersionedRootSignatureDesc), Unsafe.SizeOf<VersionedRootSignatureDesc>(), 48),
        (nameof(ResourceBarrier), Unsafe.SizeOf<ResourceBarrier>(), 32),
        (nameof(TextureBarrier), Unsafe.SizeOf<TextureBarrier>(), 64),
        (nameof(BufferBarrier), Unsafe.SizeOf<BufferBarrier>(), 40),
        (nameof(BarrierGroup), Unsafe.SizeOf<BarrierGroup>(), 16),
        (nameof(TextureCopyLocation), Unsafe.SizeOf<TextureCopyLocation>(), 48),
        (nameof(PlacedSubresourceFootprint), Unsafe.SizeOf<PlacedSubresourceFootprint>(), 32),
        (nameof(RenderPassRenderTargetDesc), Unsafe.SizeOf<RenderPassRenderTargetDesc>(), 88),
        (nameof(FeatureDataOptions), Unsafe.SizeOf<FeatureDataOptions>(), 60),
        (nameof(FeatureDataFeatureLevels), Unsafe.SizeOf<FeatureDataFeatureLevels>(), 24),
        (nameof(AutoBreadcrumbNode1), Unsafe.SizeOf<AutoBreadcrumbNode1>(), 96),
        (nameof(DredAllocationNode1), Unsafe.SizeOf<DredAllocationNode1>(), 40),
        (nameof(DredPageFaultOutput2), Unsafe.SizeOf<DredPageFaultOutput2>(), 32),
        (nameof(DeviceConfigurationDesc), Unsafe.SizeOf<DeviceConfigurationDesc>(), 16),
        (nameof(FeatureDataOptions22), Unsafe.SizeOf<FeatureDataOptions22>(), 16),
        (nameof(DxgiAdapterDesc1), Unsafe.SizeOf<DxgiAdapterDesc1>(), 312),
    ];

    /// <summary>Throws <see cref="InvalidOperationException"/> naming every structure whose size differs from the header's.</summary>
    public static void Verify()
    {
        if (_verified)
            return;
        var wrong = Sizes.Where(s => s.Size != s.Expected).Select(s => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{s.Name} {s.Size} (d3d12.h {s.Expected})")).ToList();
        if (wrong.Count > 0)
            throw new InvalidOperationException("The D3D12 structures do not match d3d12.h: " + string.Join(", ", wrong));
        _verified = true;
    }
}

// ----- Typed calls (one readonly struct per interface; the struct holds the COM pointer and never owns it) -----

/// <summary>ID3D12Device (and, where noted, the Device1 and Device10 methods: the pointer must then be that interface).</summary>
internal readonly unsafe struct D3D12DeviceRef(nint pointer)
{
    public nint Pointer { get; } = pointer;

    private void** T => Com.Table(Pointer);

    public int CheckFeatureSupport<TData>(uint feature, ref TData data) where TData : unmanaged
    {
        fixed (TData* d = &data)
            return ((delegate* unmanaged<nint, uint, void*, uint, int>)T[ID3D12DeviceSlot.CheckFeatureSupport])(Pointer, feature, d, (uint)sizeof(TData));
    }

    public int CreateCommandQueue(in CommandQueueDesc desc, out nint queue)
    {
        nint made = 0;
        var id = Iid.D3D12CommandQueue;
        fixed (CommandQueueDesc* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, CommandQueueDesc*, Guid*, nint*, int>)T[ID3D12DeviceSlot.CreateCommandQueue])(Pointer, d, &id, &made);
            queue = made;
            return hr;
        }
    }

    public int CreateCommandAllocator(uint type, out nint allocator)
    {
        nint made = 0;
        var id = Iid.D3D12CommandAllocator;
        var hr = ((delegate* unmanaged<nint, uint, Guid*, nint*, int>)T[ID3D12DeviceSlot.CreateCommandAllocator])(Pointer, type, &id, &made);
        allocator = made;
        return hr;
    }

    /// <summary>A command list, open (recording) on creation; its interface is <paramref name="interfaceId"/>.</summary>
    public int CreateCommandList(uint type, nint allocator, nint initialState, in Guid interfaceId, out nint list)
    {
        nint made = 0;
        fixed (Guid* id = &interfaceId)
        {
            var hr = ((delegate* unmanaged<nint, uint, uint, nint, nint, Guid*, nint*, int>)T[ID3D12DeviceSlot.CreateCommandList])(Pointer, 0, type, allocator, initialState, id, &made);
            list = made;
            return hr;
        }
    }

    public int CreateGraphicsPipelineState(in GraphicsPipelineStateDesc desc, out nint state)
    {
        nint made = 0;
        var id = Iid.D3D12PipelineState;
        fixed (GraphicsPipelineStateDesc* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, GraphicsPipelineStateDesc*, Guid*, nint*, int>)T[ID3D12DeviceSlot.CreateGraphicsPipelineState])(Pointer, d, &id, &made);
            state = made;
            return hr;
        }
    }

    public int CreateComputePipelineState(in ComputePipelineStateDesc desc, out nint state)
    {
        nint made = 0;
        var id = Iid.D3D12PipelineState;
        fixed (ComputePipelineStateDesc* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, ComputePipelineStateDesc*, Guid*, nint*, int>)T[ID3D12DeviceSlot.CreateComputePipelineState])(Pointer, d, &id, &made);
            state = made;
            return hr;
        }
    }

    public int CreateDescriptorHeap(in DescriptorHeapDesc desc, out nint heap)
    {
        nint made = 0;
        var id = Iid.D3D12DescriptorHeap;
        fixed (DescriptorHeapDesc* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, DescriptorHeapDesc*, Guid*, nint*, int>)T[ID3D12DeviceSlot.CreateDescriptorHeap])(Pointer, d, &id, &made);
            heap = made;
            return hr;
        }
    }

    public uint DescriptorIncrement(uint heapType) => ((delegate* unmanaged<nint, uint, uint>)T[ID3D12DeviceSlot.GetDescriptorHandleIncrementSize])(Pointer, heapType);

    public int CreateRootSignature(void* blob, nuint size, out nint signature)
    {
        nint made = 0;
        var id = Iid.D3D12RootSignature;
        var hr = ((delegate* unmanaged<nint, uint, void*, nuint, Guid*, nint*, int>)T[ID3D12DeviceSlot.CreateRootSignature])(Pointer, 0, blob, size, &id, &made);
        signature = made;
        return hr;
    }

    public void CreateConstantBufferView(in ConstantBufferViewDesc desc, CpuDescriptor at)
    {
        fixed (ConstantBufferViewDesc* d = &desc)
            ((delegate* unmanaged<nint, ConstantBufferViewDesc*, CpuDescriptor, void>)T[ID3D12DeviceSlot.CreateConstantBufferView])(Pointer, d, at);
    }

    /// <summary>A view of <paramref name="resource"/> (null <paramref name="desc"/>: its own format, every mip); resource 0 with a desc writes a null view.</summary>
    public void CreateShaderResourceView(nint resource, ShaderResourceViewDesc12* desc, CpuDescriptor at) =>
        ((delegate* unmanaged<nint, nint, ShaderResourceViewDesc12*, CpuDescriptor, void>)T[ID3D12DeviceSlot.CreateShaderResourceView])(Pointer, resource, desc, at);

    public void CreateUnorderedAccessView(nint resource, nint counter, UnorderedAccessViewDesc12* desc, CpuDescriptor at) =>
        ((delegate* unmanaged<nint, nint, nint, UnorderedAccessViewDesc12*, CpuDescriptor, void>)T[ID3D12DeviceSlot.CreateUnorderedAccessView])(Pointer, resource, counter, desc, at);

    public void CreateRenderTargetView(nint resource, RenderTargetViewDesc12* desc, CpuDescriptor at) =>
        ((delegate* unmanaged<nint, nint, RenderTargetViewDesc12*, CpuDescriptor, void>)T[ID3D12DeviceSlot.CreateRenderTargetView])(Pointer, resource, desc, at);

    public void CopyDescriptorsSimple(uint count, CpuDescriptor destination, CpuDescriptor source, uint heapType) =>
        ((delegate* unmanaged<nint, uint, CpuDescriptor, CpuDescriptor, uint, void>)T[ID3D12DeviceSlot.CopyDescriptorsSimple])(Pointer, count, destination, source, heapType);

    public ResourceAllocationInfo GetResourceAllocationInfo(in ResourceDesc desc)
    {
        ResourceAllocationInfo info;
        fixed (ResourceDesc* d = &desc)
            ((delegate* unmanaged<nint, ResourceAllocationInfo*, uint, uint, ResourceDesc*, ResourceAllocationInfo*>)T[ID3D12DeviceSlot.GetResourceAllocationInfo])(Pointer, &info, 0, 1, d);
        return info;
    }

    public int CreateCommittedResource(in HeapProperties heap, uint heapFlags, in ResourceDesc desc, uint initialState, ClearValue* clear, out nint resource)
    {
        nint made = 0;
        var id = Iid.D3D12Resource;
        fixed (HeapProperties* h = &heap)
        fixed (ResourceDesc* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, HeapProperties*, uint, ResourceDesc*, uint, ClearValue*, Guid*, nint*, int>)T[ID3D12DeviceSlot.CreateCommittedResource])(
                Pointer, h, heapFlags, d, initialState, clear, &id, &made);
            resource = made;
            return hr;
        }
    }

    public int CreateHeap(in HeapDesc desc, out nint heap)
    {
        nint made = 0;
        var id = Iid.D3D12Heap;
        fixed (HeapDesc* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, HeapDesc*, Guid*, nint*, int>)T[ID3D12DeviceSlot.CreateHeap])(Pointer, d, &id, &made);
            heap = made;
            return hr;
        }
    }

    public int CreatePlacedResource(nint heap, ulong offset, in ResourceDesc desc, uint initialState, ClearValue* clear, out nint resource)
    {
        nint made = 0;
        var id = Iid.D3D12Resource;
        fixed (ResourceDesc* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, nint, ulong, ResourceDesc*, uint, ClearValue*, Guid*, nint*, int>)T[ID3D12DeviceSlot.CreatePlacedResource])(
                Pointer, heap, offset, d, initialState, clear, &id, &made);
            resource = made;
            return hr;
        }
    }

    /// <summary>An NT handle to a shared heap, resource or fence, named so another process opens it with <see cref="OpenSharedHandleByName"/>.</summary>
    public int CreateSharedHandle(nint child, string? name, out nint handle)
    {
        nint made = 0;
        fixed (char* n = name)
        {
            var hr = ((delegate* unmanaged<nint, nint, void*, uint, char*, nint*, int>)T[ID3D12DeviceSlot.CreateSharedHandle])(Pointer, child, null, D3D12.GenericAll, n, &made);
            handle = made;
            return hr;
        }
    }

    public int OpenSharedHandle(nint handle, in Guid interfaceId, out nint instance)
    {
        nint made = 0;
        fixed (Guid* id = &interfaceId)
        {
            var hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)T[ID3D12DeviceSlot.OpenSharedHandle])(Pointer, handle, id, &made);
            instance = made;
            return hr;
        }
    }

    public int OpenSharedHandleByName(string name, out nint handle)
    {
        nint made = 0;
        fixed (char* n = name)
        {
            var hr = ((delegate* unmanaged<nint, char*, uint, nint*, int>)T[ID3D12DeviceSlot.OpenSharedHandleByName])(Pointer, n, D3D12.GenericAll, &made);
            handle = made;
            return hr;
        }
    }

    public int MakeResident(uint count, nint* objects) => ((delegate* unmanaged<nint, uint, nint*, int>)T[ID3D12DeviceSlot.MakeResident])(Pointer, count, objects);

    public int Evict(uint count, nint* objects) => ((delegate* unmanaged<nint, uint, nint*, int>)T[ID3D12DeviceSlot.Evict])(Pointer, count, objects);

    public int CreateFence(ulong initialValue, uint flags, out nint fence)
    {
        nint made = 0;
        var id = Iid.D3D12Fence;
        var hr = ((delegate* unmanaged<nint, ulong, uint, Guid*, nint*, int>)T[ID3D12DeviceSlot.CreateFence])(Pointer, initialValue, flags, &id, &made);
        fence = made;
        return hr;
    }

    public int GetDeviceRemovedReason() => ((delegate* unmanaged<nint, int>)T[ID3D12DeviceSlot.GetDeviceRemovedReason])(Pointer);

    public void GetCopyableFootprints(in ResourceDesc desc, uint first, uint count, ulong baseOffset, PlacedSubresourceFootprint* layouts, uint* rows, ulong* rowBytes, ulong* total)
    {
        fixed (ResourceDesc* d = &desc)
        {
            ((delegate* unmanaged<nint, ResourceDesc*, uint, uint, ulong, PlacedSubresourceFootprint*, uint*, ulong*, ulong*, void>)T[ID3D12DeviceSlot.GetCopyableFootprints])(
                Pointer, d, first, count, baseOffset, layouts, rows, rowBytes, total);
        }
    }

    public long GetAdapterLuid()
    {
        long luid;
        ((delegate* unmanaged<nint, long*, long*>)T[ID3D12DeviceSlot.GetAdapterLuid])(Pointer, &luid);
        return luid;
    }

    /// <summary>ID3D12Device1::CreatePipelineLibrary: the blob must outlive the library (D3D12 reads it lazily).</summary>
    public int CreatePipelineLibrary(void* blob, nuint size, out nint library)
    {
        nint made = 0;
        var id = Iid.D3D12PipelineLibrary;
        var hr = ((delegate* unmanaged<nint, void*, nuint, Guid*, nint*, int>)T[ID3D12Device1Slot.CreatePipelineLibrary])(Pointer, blob, size, &id, &made);
        library = made;
        return hr;
    }

    /// <summary>ID3D12Device1::SetResidencyPriority (the pointer must be an ID3D12Device1 or later).</summary>
    public int SetResidencyPriority(uint count, nint* objects, uint* priorities) =>
        ((delegate* unmanaged<nint, uint, nint*, uint*, int>)T[ID3D12Device1Slot.SetResidencyPriority])(Pointer, count, objects, priorities);

    /// <summary>ID3D12Device10::CreateCommittedResource3, with an enhanced-barrier initial layout (the pointer must be an ID3D12Device10).</summary>
    public int CreateCommittedResource3(in HeapProperties heap, uint heapFlags, in ResourceDesc1 desc, uint initialLayout, ClearValue* clear, out nint resource)
    {
        nint made = 0;
        var id = Iid.D3D12Resource;
        fixed (HeapProperties* h = &heap)
        fixed (ResourceDesc1* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, HeapProperties*, uint, ResourceDesc1*, uint, ClearValue*, nint, uint, uint*, Guid*, nint*, int>)T[ID3D12Device10Slot.CreateCommittedResource3])(
                Pointer, h, heapFlags, d, initialLayout, clear, 0, 0, null, &id, &made);
            resource = made;
            return hr;
        }
    }

    /// <summary>ID3D12Device10::CreatePlacedResource2, with an enhanced-barrier initial layout (the pointer must be an ID3D12Device10).</summary>
    public int CreatePlacedResource2(nint heap, ulong offset, in ResourceDesc1 desc, uint initialLayout, ClearValue* clear, out nint resource)
    {
        nint made = 0;
        var id = Iid.D3D12Resource;
        fixed (ResourceDesc1* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, nint, ulong, ResourceDesc1*, uint, ClearValue*, uint, uint*, Guid*, nint*, int>)T[ID3D12Device10Slot.CreatePlacedResource2])(
                Pointer, heap, offset, d, initialLayout, clear, 0, null, &id, &made);
            resource = made;
            return hr;
        }
    }
}

/// <summary>ID3D12GraphicsCommandList (and its 4 and 7 additions where noted: the pointer must then be that interface).</summary>
internal readonly unsafe struct D3D12ListRef(nint pointer)
{
    public nint Pointer { get; } = pointer;

    private void** T => Com.Table(Pointer);

    public int Close() => ((delegate* unmanaged<nint, int>)T[ID3D12GraphicsCommandListSlot.Close])(Pointer);

    public int Reset(nint allocator, nint initialState) => ((delegate* unmanaged<nint, nint, nint, int>)T[ID3D12GraphicsCommandListSlot.Reset])(Pointer, allocator, initialState);

    public void DrawInstanced(uint vertices, uint instances, uint firstVertex, uint firstInstance) =>
        ((delegate* unmanaged<nint, uint, uint, uint, uint, void>)T[ID3D12GraphicsCommandListSlot.DrawInstanced])(Pointer, vertices, instances, firstVertex, firstInstance);

    public void Dispatch(uint x, uint y, uint z) => ((delegate* unmanaged<nint, uint, uint, uint, void>)T[ID3D12GraphicsCommandListSlot.Dispatch])(Pointer, x, y, z);

    public void CopyBufferRegion(nint destination, ulong destinationOffset, nint source, ulong sourceOffset, ulong bytes) =>
        ((delegate* unmanaged<nint, nint, ulong, nint, ulong, ulong, void>)T[ID3D12GraphicsCommandListSlot.CopyBufferRegion])(Pointer, destination, destinationOffset, source, sourceOffset, bytes);

    public void CopyTextureRegion(TextureCopyLocation* destination, uint x, uint y, uint z, TextureCopyLocation* source, void* box) =>
        ((delegate* unmanaged<nint, TextureCopyLocation*, uint, uint, uint, TextureCopyLocation*, void*, void>)T[ID3D12GraphicsCommandListSlot.CopyTextureRegion])(Pointer, destination, x, y, z, source, box);

    public void CopyResource(nint destination, nint source) => ((delegate* unmanaged<nint, nint, nint, void>)T[ID3D12GraphicsCommandListSlot.CopyResource])(Pointer, destination, source);

    public void IASetPrimitiveTopology(uint topology) => ((delegate* unmanaged<nint, uint, void>)T[ID3D12GraphicsCommandListSlot.IASetPrimitiveTopology])(Pointer, topology);

    public void RSSetViewports(uint count, Viewport12* viewports) => ((delegate* unmanaged<nint, uint, Viewport12*, void>)T[ID3D12GraphicsCommandListSlot.RSSetViewports])(Pointer, count, viewports);

    public void RSSetScissorRects(uint count, Rect12* rects) => ((delegate* unmanaged<nint, uint, Rect12*, void>)T[ID3D12GraphicsCommandListSlot.RSSetScissorRects])(Pointer, count, rects);

    public void SetPipelineState(nint state) => ((delegate* unmanaged<nint, nint, void>)T[ID3D12GraphicsCommandListSlot.SetPipelineState])(Pointer, state);

    public void ResourceBarrier(uint count, ResourceBarrier* barriers) => ((delegate* unmanaged<nint, uint, ResourceBarrier*, void>)T[ID3D12GraphicsCommandListSlot.ResourceBarrier])(Pointer, count, barriers);

    public void SetDescriptorHeaps(uint count, nint* heaps) => ((delegate* unmanaged<nint, uint, nint*, void>)T[ID3D12GraphicsCommandListSlot.SetDescriptorHeaps])(Pointer, count, heaps);

    public void SetComputeRootSignature(nint signature) => ((delegate* unmanaged<nint, nint, void>)T[ID3D12GraphicsCommandListSlot.SetComputeRootSignature])(Pointer, signature);

    public void SetGraphicsRootSignature(nint signature) => ((delegate* unmanaged<nint, nint, void>)T[ID3D12GraphicsCommandListSlot.SetGraphicsRootSignature])(Pointer, signature);

    public void SetComputeRootDescriptorTable(uint parameter, GpuDescriptor table) =>
        ((delegate* unmanaged<nint, uint, GpuDescriptor, void>)T[ID3D12GraphicsCommandListSlot.SetComputeRootDescriptorTable])(Pointer, parameter, table);

    public void SetGraphicsRootDescriptorTable(uint parameter, GpuDescriptor table) =>
        ((delegate* unmanaged<nint, uint, GpuDescriptor, void>)T[ID3D12GraphicsCommandListSlot.SetGraphicsRootDescriptorTable])(Pointer, parameter, table);

    public void SetComputeRoot32BitConstants(uint parameter, uint count, void* values, uint offset) =>
        ((delegate* unmanaged<nint, uint, uint, void*, uint, void>)T[ID3D12GraphicsCommandListSlot.SetComputeRoot32BitConstants])(Pointer, parameter, count, values, offset);

    public void SetGraphicsRoot32BitConstants(uint parameter, uint count, void* values, uint offset) =>
        ((delegate* unmanaged<nint, uint, uint, void*, uint, void>)T[ID3D12GraphicsCommandListSlot.SetGraphicsRoot32BitConstants])(Pointer, parameter, count, values, offset);

    public void SetComputeRootConstantBufferView(uint parameter, ulong address) =>
        ((delegate* unmanaged<nint, uint, ulong, void>)T[ID3D12GraphicsCommandListSlot.SetComputeRootConstantBufferView])(Pointer, parameter, address);

    public void SetGraphicsRootConstantBufferView(uint parameter, ulong address) =>
        ((delegate* unmanaged<nint, uint, ulong, void>)T[ID3D12GraphicsCommandListSlot.SetGraphicsRootConstantBufferView])(Pointer, parameter, address);

    public void OMSetRenderTargets(uint count, CpuDescriptor* targets, int singleRange, CpuDescriptor* depthStencil) =>
        ((delegate* unmanaged<nint, uint, CpuDescriptor*, int, CpuDescriptor*, void>)T[ID3D12GraphicsCommandListSlot.OMSetRenderTargets])(Pointer, count, targets, singleRange, depthStencil);

    public void ClearRenderTargetView(CpuDescriptor target, float* rgba) =>
        ((delegate* unmanaged<nint, CpuDescriptor, float*, uint, Rect12*, void>)T[ID3D12GraphicsCommandListSlot.ClearRenderTargetView])(Pointer, target, rgba, 0, null);

    public void DiscardResource(nint resource) => ((delegate* unmanaged<nint, nint, void*, void>)T[ID3D12GraphicsCommandListSlot.DiscardResource])(Pointer, resource, null);

    public void EndQuery(nint heap, uint type, uint index) => ((delegate* unmanaged<nint, nint, uint, uint, void>)T[ID3D12GraphicsCommandListSlot.EndQuery])(Pointer, heap, type, index);

    public void ResolveQueryData(nint heap, uint type, uint start, uint count, nint destination, ulong offset) =>
        ((delegate* unmanaged<nint, nint, uint, uint, uint, nint, ulong, void>)T[ID3D12GraphicsCommandListSlot.ResolveQueryData])(Pointer, heap, type, start, count, destination, offset);

    /// <summary>A PIX and DRED marker (metadata 1: a UTF-16 string, terminator included).</summary>
    public void SetMarker(string text)
    {
        fixed (char* t = text)
            ((delegate* unmanaged<nint, uint, void*, uint, void>)T[ID3D12GraphicsCommandListSlot.SetMarker])(Pointer, 1, t, (uint)((text.Length + 1) * 2));
    }

    public void BeginEvent(string text)
    {
        fixed (char* t = text)
            ((delegate* unmanaged<nint, uint, void*, uint, void>)T[ID3D12GraphicsCommandListSlot.BeginEvent])(Pointer, 1, t, (uint)((text.Length + 1) * 2));
    }

    public void EndEvent() => ((delegate* unmanaged<nint, void>)T[ID3D12GraphicsCommandListSlot.EndEvent])(Pointer);

    /// <summary>ID3D12GraphicsCommandList4::BeginRenderPass, colour targets only (the pointer must be an ID3D12GraphicsCommandList4 or later).</summary>
    public void BeginRenderPass(uint count, RenderPassRenderTargetDesc* targets, uint flags) =>
        ((delegate* unmanaged<nint, uint, RenderPassRenderTargetDesc*, void*, uint, void>)T[ID3D12GraphicsCommandList4Slot.BeginRenderPass])(Pointer, count, targets, null, flags);

    public void EndRenderPass() => ((delegate* unmanaged<nint, void>)T[ID3D12GraphicsCommandList4Slot.EndRenderPass])(Pointer);

    /// <summary>ID3D12GraphicsCommandList7::Barrier, the enhanced barrier (the pointer must be an ID3D12GraphicsCommandList7).</summary>
    public void Barrier(uint groups, BarrierGroup* barrierGroups) => ((delegate* unmanaged<nint, uint, BarrierGroup*, void>)T[ID3D12GraphicsCommandList7Slot.Barrier])(Pointer, groups, barrierGroups);
}

/// <summary>ID3D12CommandQueue.</summary>
internal readonly unsafe struct D3D12QueueRef(nint pointer)
{
    public nint Pointer { get; } = pointer;

    private void** T => Com.Table(Pointer);

    public void ExecuteCommandLists(uint count, nint* lists) => ((delegate* unmanaged<nint, uint, nint*, void>)T[ID3D12CommandQueueSlot.ExecuteCommandLists])(Pointer, count, lists);

    public int Signal(nint fence, ulong value) => ((delegate* unmanaged<nint, nint, ulong, int>)T[ID3D12CommandQueueSlot.Signal])(Pointer, fence, value);

    /// <summary>A GPU-side wait: later work on this queue waits until <paramref name="fence"/> reaches <paramref name="value"/> (no CPU block).</summary>
    public int Wait(nint fence, ulong value) => ((delegate* unmanaged<nint, nint, ulong, int>)T[ID3D12CommandQueueSlot.Wait])(Pointer, fence, value);

    public int GetTimestampFrequency(out ulong frequency)
    {
        ulong f = 0;
        var hr = ((delegate* unmanaged<nint, ulong*, int>)T[ID3D12CommandQueueSlot.GetTimestampFrequency])(Pointer, &f);
        frequency = f;
        return hr;
    }
}

/// <summary>ID3D12Resource.</summary>
internal readonly unsafe struct D3D12ResourceRef(nint pointer)
{
    public nint Pointer { get; } = pointer;

    private void** T => Com.Table(Pointer);

    /// <summary>Maps subresource 0; <paramref name="writeOnly"/> passes an empty read range (the CPU reads nothing back).</summary>
    public int Map(bool writeOnly, out void* data)
    {
        void* mapped = null;
        var none = default(Range12);
        var hr = ((delegate* unmanaged<nint, uint, Range12*, void**, int>)T[ID3D12ResourceSlot.Map])(Pointer, 0, writeOnly ? &none : null, &mapped);
        data = mapped;
        return hr;
    }

    /// <summary>Unmaps subresource 0 (a null written range: the whole resource may have been written).</summary>
    public void Unmap() => ((delegate* unmanaged<nint, uint, Range12*, void>)T[ID3D12ResourceSlot.Unmap])(Pointer, 0, null);

    public ResourceDesc GetDesc()
    {
        ResourceDesc desc;
        ((delegate* unmanaged<nint, ResourceDesc*, ResourceDesc*>)T[ID3D12ResourceSlot.GetDesc])(Pointer, &desc);
        return desc;
    }

    public ulong GpuAddress => ((delegate* unmanaged<nint, ulong>)T[ID3D12ResourceSlot.GetGPUVirtualAddress])(Pointer);
}

/// <summary>ID3D12Fence.</summary>
internal readonly unsafe struct D3D12FenceRef(nint pointer)
{
    public nint Pointer { get; } = pointer;

    private void** T => Com.Table(Pointer);

    public ulong CompletedValue => ((delegate* unmanaged<nint, ulong>)T[ID3D12FenceSlot.GetCompletedValue])(Pointer);

    public int SetEventOnCompletion(ulong value, nint waitHandle) => ((delegate* unmanaged<nint, ulong, nint, int>)T[ID3D12FenceSlot.SetEventOnCompletion])(Pointer, value, waitHandle);

    /// <summary>A CPU-side signal.</summary>
    public int Signal(ulong value) => ((delegate* unmanaged<nint, ulong, int>)T[ID3D12FenceSlot.Signal])(Pointer, value);
}

/// <summary>ID3D12DescriptorHeap.</summary>
internal readonly unsafe struct D3D12DescriptorHeapRef(nint pointer)
{
    public nint Pointer { get; } = pointer;

    private void** T => Com.Table(Pointer);

    public CpuDescriptor CpuStart
    {
        get
        {
            CpuDescriptor handle;
            ((delegate* unmanaged<nint, CpuDescriptor*, CpuDescriptor*>)T[ID3D12DescriptorHeapSlot.GetCPUDescriptorHandleForHeapStart])(Pointer, &handle);
            return handle;
        }
    }

    /// <summary>The heap's first GPU handle (shader-visible heaps only; 0 otherwise).</summary>
    public GpuDescriptor GpuStart
    {
        get
        {
            GpuDescriptor handle;
            ((delegate* unmanaged<nint, GpuDescriptor*, GpuDescriptor*>)T[ID3D12DescriptorHeapSlot.GetGPUDescriptorHandleForHeapStart])(Pointer, &handle);
            return handle;
        }
    }
}

// ----- DXGI for the D3D12 device (dxgi1_4.h, dxgi1_6.h): independent of D3D11.cs, so retiring D3D11 leaves adapter choice intact -----

/// <summary>DXGI_ADAPTER_DESC1 (Description is 128 UTF-16 characters).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DxgiAdapterDesc1
{
    public fixed char Description[128];
    public uint VendorId;
    public uint DeviceId;
    public uint SubSysId;
    public uint Revision;
    public nuint DedicatedVideoMemory;
    public nuint DedicatedSystemMemory;
    public nuint SharedSystemMemory;
    public long Luid;
    public uint Flags;

    /// <summary>DXGI_ADAPTER_FLAG_SOFTWARE (WARP).</summary>
    public const uint FlagSoftware = 2;

    public readonly string Name
    {
        get
        {
            fixed (char* text = Description)
                return new string(text, 0, Math.Max(0, new ReadOnlySpan<char>(text, 128).IndexOf('\0') is var end and >= 0 ? end : 128)).Trim();
        }
    }
}

/// <summary>Adapter enumeration for D3D12 devices: an IDXGIFactory4 (CreateDXGIFactory2), by LUID, index, preference or WARP.</summary>
internal static unsafe class Dxgi12
{
    public const uint GpuPreferenceHighPerformance = 2;

    // IDXGIFactory6 and IDXGIAdapter1 interface ids (dxgi1_6.h, dxgi.h).
    private static readonly Guid Factory6 = new("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
    private static readonly Guid Adapter1 = new("29038f61-3839-4626-91fd-086879011a05");

    /// <summary>An IDXGIFactory4 (the caller releases it); 0 when DXGI cannot make one.</summary>
    public static nint CreateFactory()
    {
        nint factory = 0;
        var id = Iid.DxgiFactory4;
        return D3D12.CreateDXGIFactory2(0, &id, &factory) < 0 ? 0 : factory;
    }

    /// <summary>IDXGIFactory4::EnumAdapterByLuid (an IDXGIAdapter1; 0 when no adapter has it).</summary>
    public static nint AdapterByLuid(nint factory, long luid)
    {
        nint adapter = 0;
        var id = Adapter1;
        return ((delegate* unmanaged<nint, long, Guid*, nint*, int>)Com.Table(factory)[IDXGIFactory4Slot.EnumAdapterByLuid])(factory, luid, &id, &adapter) < 0 ? 0 : adapter;
    }

    /// <summary>IDXGIFactory1::EnumAdapters1, in DXGI order (the numbers GPU roles and FFmpeg's -hwaccel_device use).</summary>
    public static nint AdapterAt(nint factory, uint index)
    {
        nint adapter = 0;
        return ((delegate* unmanaged<nint, uint, nint*, int>)Com.Table(factory)[IDXGIFactory1Slot.EnumAdapters1])(factory, index, &adapter) < 0 ? 0 : adapter;
    }

    /// <summary>Windows' high-performance adapter (IDXGIFactory6::EnumAdapterByGpuPreference); 0 without IDXGIFactory6.</summary>
    public static nint HighPerformance(nint factory)
    {
        var factory6 = Com.Query(factory, Factory6);
        if (factory6 == 0)
            return 0;
        try
        {
            nint adapter = 0;
            var id = Adapter1;
            return ((delegate* unmanaged<nint, uint, uint, Guid*, nint*, int>)Com.Table(factory6)[IDXGIFactory6Slot.EnumAdapterByGpuPreference])(factory6, 0, GpuPreferenceHighPerformance, &id, &adapter) < 0 ? 0 : adapter;
        }
        finally
        {
            Com.Release(ref factory6);
        }
    }

    /// <summary>IDXGIFactory4::EnumWarpAdapter: the software rasterizer, as an adapter D3D12CreateDevice takes.</summary>
    public static nint Warp(nint factory)
    {
        nint adapter = 0;
        var id = Adapter1;
        return ((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Table(factory)[IDXGIFactory4Slot.EnumWarpAdapter])(factory, &id, &adapter) < 0 ? 0 : adapter;
    }

    public static DxgiAdapterDesc1 Describe(nint adapter)
    {
        DxgiAdapterDesc1 desc = default;
        ((delegate* unmanaged<nint, DxgiAdapterDesc1*, int>)Com.Table(adapter)[IDXGIAdapter1Slot.GetDesc1])(adapter, &desc);
        return desc;
    }

    /// <summary>The DXGI index of the adapter with <paramref name="luid"/>; -1 when none (WARP is listed last, after the hardware).</summary>
    public static int IndexOf(nint factory, long luid)
    {
        for (uint i = 0; i < 16; i++)
        {
            var adapter = AdapterAt(factory, i);
            if (adapter == 0)
                break;
            var match = Describe(adapter).Luid == luid;
            Com.Release(ref adapter);
            if (match)
                return (int)i;
        }

        return -1;
    }

    /// <summary>The user-mode driver version DXGI reports (CheckInterfaceSupport of IDXGIDevice); 0 when unreadable.</summary>
    public static long DriverVersion(nint adapter)
    {
        long version = 0;
        var id = Iid.DxgiDevice;
        return ((delegate* unmanaged<nint, Guid*, long*, int>)Com.Table(adapter)[IDXGIAdapterSlot.CheckInterfaceSupport])(adapter, &id, &version) < 0 ? 0 : version;
    }
}
