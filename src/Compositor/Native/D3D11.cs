using System.Runtime.InteropServices;
using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Native
{

// ----- DXGI and D3D11 structures, constants and method wrappers used by the compositor -----

internal static class DxgiFormat
{
    public const uint R32G32B32A32Float = 2, R16G16B16A16Float = 10, R16G16Unorm = 35, R8G8B8A8Unorm = 28, R8G8Unorm = 49,
        R16Unorm = 56, R8Unorm = 61, B8G8R8A8Unorm = 87, Nv12 = 103, P010 = 104;
}

internal static class D3D11
{
    public const uint UsageDefault = 0, UsageImmutable = 1, UsageDynamic = 2, UsageStaging = 3;
    public const uint BindConstantBuffer = 0x4, BindShaderResource = 0x8, BindRenderTarget = 0x20, BindDecoder = 0x200;
    public const uint CpuWrite = 0x10000, CpuRead = 0x20000;
    public const uint MiscShared = 0x2, MiscSharedKeyedMutex = 0x100, MiscSharedNtHandle = 0x800;
    public const uint MapRead = 1, MapWrite = 2, MapWriteDiscard = 4;

    /// <summary>D3D11_MAP_FLAG_DO_NOT_WAIT: Map returns DXGI_ERROR_WAS_STILL_DRAWING instead of waiting for the GPU.</summary>
    public const uint MapFlagDoNotWait = 0x100000;
    public const uint FilterPoint = 0, FilterLinear = 0x15;
    public const uint AddressWrap = 1, AddressClamp = 3, AddressBorder = 4;
    public const uint ComparisonNever = 1;
    public const uint BlendZero = 1, BlendOne = 2, BlendSrcAlpha = 5, BlendInvSrcAlpha = 6, BlendOpAdd = 1;
    public const uint FillSolid = 3, CullNone = 1;
    public const uint TopologyTriangleList = 4, TopologyTriangleStrip = 5;
    public const uint SrvTexture2D = 4, SrvTexture2DArray = 5, SrvTexture3D = 8;
    public const uint RtvTexture2D = 4;
    public const uint QueryEvent = 0, QueryTimestamp = 2, QueryTimestampDisjoint = 3;
    public const uint CreateBgraSupport = 0x20, CreateVideoSupport = 0x800, CreateDebug = 0x2;
    public const uint DriverUnknown = 0, DriverHardware = 1, DriverWarp = 5;
    public const uint FeatureLevel11_0 = 0xb000, FeatureLevel11_1 = 0xb100;
    public const uint SdkVersion = 7;
    public const uint AsyncGetDataDoNotFlush = 1;
    public const uint SharedRead = 0x80000000, SharedWrite = 1;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Texture2DDesc
{
    public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Texture3DDesc
{
    public uint Width, Height, Depth, MipLevels, Format, Usage, BindFlags, CpuAccessFlags, MiscFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BufferDesc
{
    public uint ByteWidth, Usage, BindFlags, CpuAccessFlags, MiscFlags, StructureByteStride;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SubresourceData
{
    public void* SysMem;
    public uint SysMemPitch, SysMemSlicePitch;
}

/// <summary>D3D11_SHADER_RESOURCE_VIEW_DESC: format, dimension and its union (at most four values for the view kinds used).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ShaderResourceViewDesc
{
    public uint Format, ViewDimension, U0, U1, U2, U3;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RenderTargetViewDesc
{
    public uint Format, ViewDimension, U0, U1, U2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SamplerDesc
{
    public uint Filter, AddressU, AddressV, AddressW;
    public float MipLodBias;
    public uint MaxAnisotropy, ComparisonFunc;
    public float Border0, Border1, Border2, Border3, MinLod, MaxLod;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RenderTargetBlendDesc
{
    public int BlendEnable;
    public uint SrcBlend, DestBlend, BlendOp, SrcBlendAlpha, DestBlendAlpha, BlendOpAlpha;
    public byte WriteMask;
    private readonly byte _pad0, _pad1, _pad2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BlendDesc
{
    public int AlphaToCoverage, IndependentBlend;
    public RenderTargets Targets;

    [System.Runtime.CompilerServices.InlineArray(8)]
    public struct RenderTargets
    {
        private RenderTargetBlendDesc _first;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct RasterizerDesc
{
    public uint FillMode, CullMode;
    public int FrontCounterClockwise, DepthBias;
    public float DepthBiasClamp, SlopeScaledDepthBias;
    public int DepthClipEnable, ScissorEnable, MultisampleEnable, AntialiasedLineEnable;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Viewport
{
    public float X, Y, Width, Height, MinDepth, MaxDepth;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MappedSubresource
{
    public byte* Data;
    public uint RowPitch, DepthPitch;
}

[StructLayout(LayoutKind.Sequential)]
internal struct QueryDesc
{
    public uint Query, MiscFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct TimestampDisjoint
{
    public ulong Frequency;
    public int Disjoint;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Box
{
    public uint Left, Top, Front, Right, Bottom, Back;
}

/// <summary>DXGI_QUERY_VIDEO_MEMORY_INFO.</summary>
internal struct VideoMemoryInfo
{
    public ulong Budget, CurrentUsage, AvailableForReservation, CurrentReservation;
}

/// <summary>DXGI_SWAP_CHAIN_DESC1 (44 bytes).</summary>
internal struct SwapChainDesc1
{
    public uint Width, Height, Format;
    public int Stereo;
    public uint SampleCount, SampleQuality, BufferUsage, BufferCount, Scaling, SwapEffect, AlphaMode, Flags;
}

/// <summary>DXGI_ADAPTER_DESC1 (312 bytes).</summary>
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal unsafe struct AdapterDesc1
{
    public fixed char Description[128];
    public uint VendorId, DeviceId, SubSysId, Revision;
    public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
    public long Luid;
    public uint Flags;

    public const uint FlagSoftware = 2;
}

/// <summary>ID3D11Device (or ID3D11Device1 for <see cref="OpenSharedResourceByName"/>) called through its vtable.</summary>
internal readonly unsafe struct D3D11Device(nint pointer)
{
    public readonly nint Pointer = pointer;
    private void** T => Com.Table(Pointer);

    public nint CreateBuffer(in BufferDesc desc, SubresourceData* initial = null)
    {
        nint result;
        fixed (BufferDesc* d = &desc)
            Com.Check(((delegate* unmanaged<nint, BufferDesc*, SubresourceData*, nint*, int>)T[ID3D11DeviceSlot.CreateBuffer])(Pointer, d, initial, &result), "CreateBuffer");
        return result;
    }

    public nint CreateTexture2D(in Texture2DDesc desc, SubresourceData* initial = null)
    {
        nint result;
        fixed (Texture2DDesc* d = &desc)
            Com.Check(((delegate* unmanaged<nint, Texture2DDesc*, SubresourceData*, nint*, int>)T[ID3D11DeviceSlot.CreateTexture2D])(Pointer, d, initial, &result), "CreateTexture2D");
        return result;
    }

    public nint CreateTexture3D(in Texture3DDesc desc, SubresourceData* initial = null)
    {
        nint result;
        fixed (Texture3DDesc* d = &desc)
            Com.Check(((delegate* unmanaged<nint, Texture3DDesc*, SubresourceData*, nint*, int>)T[ID3D11DeviceSlot.CreateTexture3D])(Pointer, d, initial, &result), "CreateTexture3D");
        return result;
    }

    public nint CreateShaderResourceView(nint resource, ShaderResourceViewDesc* desc = null)
    {
        nint result;
        Com.Check(((delegate* unmanaged<nint, nint, ShaderResourceViewDesc*, nint*, int>)T[ID3D11DeviceSlot.CreateShaderResourceView])(Pointer, resource, desc, &result), "CreateShaderResourceView");
        return result;
    }

    public nint CreateRenderTargetView(nint resource, RenderTargetViewDesc* desc = null)
    {
        nint result;
        Com.Check(((delegate* unmanaged<nint, nint, RenderTargetViewDesc*, nint*, int>)T[ID3D11DeviceSlot.CreateRenderTargetView])(Pointer, resource, desc, &result), "CreateRenderTargetView");
        return result;
    }

    public nint CreateVertexShader(ReadOnlySpan<byte> code)
    {
        nint result;
        fixed (byte* c = code)
            Com.Check(((delegate* unmanaged<nint, byte*, nuint, nint, nint*, int>)T[ID3D11DeviceSlot.CreateVertexShader])(Pointer, c, (nuint)code.Length, 0, &result), "CreateVertexShader");
        return result;
    }

    public nint CreatePixelShader(ReadOnlySpan<byte> code)
    {
        nint result;
        fixed (byte* c = code)
            Com.Check(((delegate* unmanaged<nint, byte*, nuint, nint, nint*, int>)T[ID3D11DeviceSlot.CreatePixelShader])(Pointer, c, (nuint)code.Length, 0, &result), "CreatePixelShader");
        return result;
    }

    public nint CreateBlendState(in BlendDesc desc)
    {
        nint result;
        fixed (BlendDesc* d = &desc)
            Com.Check(((delegate* unmanaged<nint, BlendDesc*, nint*, int>)T[ID3D11DeviceSlot.CreateBlendState])(Pointer, d, &result), "CreateBlendState");
        return result;
    }

    public nint CreateRasterizerState(in RasterizerDesc desc)
    {
        nint result;
        fixed (RasterizerDesc* d = &desc)
            Com.Check(((delegate* unmanaged<nint, RasterizerDesc*, nint*, int>)T[ID3D11DeviceSlot.CreateRasterizerState])(Pointer, d, &result), "CreateRasterizerState");
        return result;
    }

    public nint CreateSamplerState(in SamplerDesc desc)
    {
        nint result;
        fixed (SamplerDesc* d = &desc)
            Com.Check(((delegate* unmanaged<nint, SamplerDesc*, nint*, int>)T[ID3D11DeviceSlot.CreateSamplerState])(Pointer, d, &result), "CreateSamplerState");
        return result;
    }

    public nint CreateQuery(uint query)
    {
        var desc = new QueryDesc { Query = query };
        nint result;
        Com.Check(((delegate* unmanaged<nint, QueryDesc*, nint*, int>)T[ID3D11DeviceSlot.CreateQuery])(Pointer, &desc, &result), "CreateQuery");
        return result;
    }

    public int GetDeviceRemovedReason() => ((delegate* unmanaged<nint, int>)T[ID3D11DeviceSlot.GetDeviceRemovedReason])(Pointer);

    public nint GetImmediateContext()
    {
        nint result;
        ((delegate* unmanaged<nint, nint*, void>)T[ID3D11DeviceSlot.GetImmediateContext])(Pointer, &result);
        return result;
    }

    /// <summary>ID3D11Device1::OpenSharedResourceByName (the pointer must be an ID3D11Device1).</summary>
    public int OpenSharedResourceByName(string name, uint access, in Guid interfaceId, out nint resource)
    {
        nint result = 0;
        int hr;
        fixed (char* n = name)
        fixed (Guid* id = &interfaceId)
            hr = ((delegate* unmanaged<nint, char*, uint, Guid*, nint*, int>)T[ID3D11Device1Slot.OpenSharedResourceByName])(Pointer, n, access, id, &result);
        resource = result;
        return hr;
    }
}

/// <summary>ID3D11DeviceContext (the immediate context) called through its vtable.</summary>
internal readonly unsafe struct D3D11Context(nint pointer)
{
    public readonly nint Pointer = pointer;
    private void** T => Com.Table(Pointer);

    public void VSSetConstantBuffers(uint slot, nint buffer) => ((delegate* unmanaged<nint, uint, uint, nint*, void>)T[ID3D11DeviceContextSlot.VSSetConstantBuffers])(Pointer, slot, 1, &buffer);

    public void PSSetShaderResources(uint slot, uint count, nint* views) => ((delegate* unmanaged<nint, uint, uint, nint*, void>)T[ID3D11DeviceContextSlot.PSSetShaderResources])(Pointer, slot, count, views);

    public void PSSetShader(nint shader) => ((delegate* unmanaged<nint, nint, nint*, uint, void>)T[ID3D11DeviceContextSlot.PSSetShader])(Pointer, shader, null, 0);

    public void PSSetSamplers(uint slot, uint count, nint* samplers) => ((delegate* unmanaged<nint, uint, uint, nint*, void>)T[ID3D11DeviceContextSlot.PSSetSamplers])(Pointer, slot, count, samplers);

    public void VSSetShader(nint shader) => ((delegate* unmanaged<nint, nint, nint*, uint, void>)T[ID3D11DeviceContextSlot.VSSetShader])(Pointer, shader, null, 0);

    public void Draw(uint vertexCount, uint startVertex) => ((delegate* unmanaged<nint, uint, uint, void>)T[ID3D11DeviceContextSlot.Draw])(Pointer, vertexCount, startVertex);

    public int Map(nint resource, uint subresource, uint mapType, uint flags, out MappedSubresource mapped)
    {
        MappedSubresource result;
        var hr = ((delegate* unmanaged<nint, nint, uint, uint, uint, MappedSubresource*, int>)T[ID3D11DeviceContextSlot.Map])(Pointer, resource, subresource, mapType, flags, &result);
        mapped = result;
        return hr;
    }

    public void Unmap(nint resource, uint subresource) => ((delegate* unmanaged<nint, nint, uint, void>)T[ID3D11DeviceContextSlot.Unmap])(Pointer, resource, subresource);

    public void PSSetConstantBuffers(uint slot, nint buffer) => ((delegate* unmanaged<nint, uint, uint, nint*, void>)T[ID3D11DeviceContextSlot.PSSetConstantBuffers])(Pointer, slot, 1, &buffer);

    public void IASetInputLayout(nint layout) => ((delegate* unmanaged<nint, nint, void>)T[ID3D11DeviceContextSlot.IASetInputLayout])(Pointer, layout);

    public void IASetPrimitiveTopology(uint topology) => ((delegate* unmanaged<nint, uint, void>)T[ID3D11DeviceContextSlot.IASetPrimitiveTopology])(Pointer, topology);

    public void Begin(nint query) => ((delegate* unmanaged<nint, nint, void>)T[ID3D11DeviceContextSlot.Begin])(Pointer, query);

    public void End(nint query) => ((delegate* unmanaged<nint, nint, void>)T[ID3D11DeviceContextSlot.EndQuery])(Pointer, query);

    public int GetData(nint query, void* data, uint size, uint flags) => ((delegate* unmanaged<nint, nint, void*, uint, uint, int>)T[ID3D11DeviceContextSlot.GetData])(Pointer, query, data, size, flags);

    public void OMSetRenderTargets(nint renderTarget)
    {
        if (renderTarget == 0)
            ((delegate* unmanaged<nint, uint, nint*, nint, void>)T[ID3D11DeviceContextSlot.OMSetRenderTargets])(Pointer, 0, null, 0);
        else
            ((delegate* unmanaged<nint, uint, nint*, nint, void>)T[ID3D11DeviceContextSlot.OMSetRenderTargets])(Pointer, 1, &renderTarget, 0);
    }

    public void OMSetBlendState(nint state)
    {
        var factor = stackalloc float[4] { 0, 0, 0, 0 };
        ((delegate* unmanaged<nint, nint, float*, uint, void>)T[ID3D11DeviceContextSlot.OMSetBlendState])(Pointer, state, factor, 0xFFFFFFFF);
    }

    public void RSSetState(nint state) => ((delegate* unmanaged<nint, nint, void>)T[ID3D11DeviceContextSlot.RSSetState])(Pointer, state);

    /// <summary>RSSetScissorRects with one rectangle (left, top, right, bottom in target pixels).</summary>
    public void RSSetScissor(int left, int top, int right, int bottom)
    {
        var rect = stackalloc int[4] { left, top, right, bottom };
        ((delegate* unmanaged<nint, uint, int*, void>)T[ID3D11DeviceContextSlot.RSSetScissorRects])(Pointer, 1, rect);
    }

    public void RSSetViewport(in Viewport viewport)
    {
        fixed (Viewport* v = &viewport)
            ((delegate* unmanaged<nint, uint, Viewport*, void>)T[ID3D11DeviceContextSlot.RSSetViewports])(Pointer, 1, v);
    }

    public void CopySubresourceRegion(nint destination, uint destinationSubresource, uint x, uint y, nint source, uint sourceSubresource, Box* box) =>
        ((delegate* unmanaged<nint, nint, uint, uint, uint, uint, nint, uint, Box*, void>)T[ID3D11DeviceContextSlot.CopySubresourceRegion])(Pointer, destination, destinationSubresource, x, y, 0, source, sourceSubresource, box);

    public void CopyResource(nint destination, nint source) => ((delegate* unmanaged<nint, nint, nint, void>)T[ID3D11DeviceContextSlot.CopyResource])(Pointer, destination, source);

    public void UpdateSubresource(nint resource, uint subresource, Box* box, void* data, uint rowPitch, uint depthPitch) =>
        ((delegate* unmanaged<nint, nint, uint, Box*, void*, uint, uint, void>)T[ID3D11DeviceContextSlot.UpdateSubresource])(Pointer, resource, subresource, box, data, rowPitch, depthPitch);

    public void ClearRenderTargetView(nint view, float r, float g, float b, float a)
    {
        var color = stackalloc float[4] { r, g, b, a };
        ((delegate* unmanaged<nint, nint, float*, void>)T[ID3D11DeviceContextSlot.ClearRenderTargetView])(Pointer, view, color);
    }

    public void ClearState() => ((delegate* unmanaged<nint, void>)T[ID3D11DeviceContextSlot.ClearState])(Pointer);

    public void Flush() => ((delegate* unmanaged<nint, void>)T[ID3D11DeviceContextSlot.Flush])(Pointer);
}

/// <summary>DXGI: factory, adapters, shared handles, keyed mutexes and swap chains.</summary>
internal static unsafe partial class Dxgi
{
    public const uint GpuPreferenceHighPerformance = 2;
    public const int NotFound = unchecked((int)0x887A0002);

    [LibraryImport("dxgi.dll")]
    public static partial int CreateDXGIFactory1(Guid* interfaceId, nint* factory);

    [LibraryImport("d3d11.dll")]
    public static partial int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags, uint* featureLevels, uint featureLevelCount,
        uint sdkVersion, nint* device, uint* featureLevel, nint* context);

    public static nint CreateFactory()
    {
        nint factory;
        var id = Iid.DxgiFactory1;
        Com.Check(CreateDXGIFactory1(&id, &factory), "CreateDXGIFactory1");
        return factory;
    }

    /// <summary>IDXGIFactory1::EnumAdapters1: adapter at an index (DXGI order), or 0 past the last.</summary>
    public static nint EnumAdapter(nint factory, uint index)
    {
        nint adapter;
        var hr = ((delegate* unmanaged<nint, uint, nint*, int>)Com.Table(factory)[IDXGIFactory1Slot.EnumAdapters1])(factory, index, &adapter);
        return hr < 0 ? 0 : adapter;
    }

    /// <summary>IDXGIFactory6::EnumAdapterByGpuPreference(0, high performance): Windows' preferred high-performance adapter, or 0.</summary>
    public static nint HighPerformanceAdapter(nint factory)
    {
        var factory6 = Com.Query(factory, Iid.DxgiFactory6);
        if (factory6 == 0)
            return 0;
        try
        {
            nint adapter;
            var id = Iid.DxgiAdapter1;
            var hr = ((delegate* unmanaged<nint, uint, uint, Guid*, nint*, int>)Com.Table(factory6)[IDXGIFactory6Slot.EnumAdapterByGpuPreference])(factory6, 0, GpuPreferenceHighPerformance, &id, &adapter);
            return hr < 0 ? 0 : adapter;
        }
        finally
        {
            Com.Release(ref factory6);
        }
    }

    /// <summary>IDXGIAdapter1::GetDesc1.</summary>
    public static AdapterDesc1 Describe(nint adapter)
    {
        AdapterDesc1 desc;
        Com.Check(((delegate* unmanaged<nint, AdapterDesc1*, int>)Com.Table(adapter)[IDXGIAdapter1Slot.GetDesc1])(adapter, &desc), "GetDesc1");
        return desc;
    }

    public static string Name(in AdapterDesc1 desc)
    {
        fixed (char* chars = desc.Description)
            return new string(chars).Trim();
    }

    /// <summary>IDXGIResource1::CreateSharedHandle, named, for reading and writing.</summary>
    public static nint CreateSharedHandle(nint resource, string name)
    {
        var resource1 = Com.Query(resource, Iid.DxgiResource1);
        if (resource1 == 0)
            throw new GpuException(unchecked((int)0x80004002), "IDXGIResource1");
        try
        {
            nint handle;
            fixed (char* n = name)
                Com.Check(((delegate* unmanaged<nint, nint, uint, char*, nint*, int>)Com.Table(resource1)[IDXGIResource1Slot.CreateSharedHandle])(resource1, 0, D3D11.SharedRead | D3D11.SharedWrite, n, &handle), "CreateSharedHandle");
            return handle;
        }
        finally
        {
            Com.Release(ref resource1);
        }
    }

    /// <summary>IDXGIKeyedMutex::AcquireSync: S_OK, or <see cref="Com.WaitTimeout"/>.</summary>
    public static int AcquireSync(nint keyedMutex, ulong key, uint milliseconds)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.EnterHot("AcquireSync", milliseconds);
        var hr = ((delegate* unmanaged<nint, ulong, uint, int>)Com.Table(keyedMutex)[IDXGIKeyedMutexSlot.AcquireSync])(keyedMutex, key, milliseconds);
        crumb.Leave(hr);
        return hr;
    }

    public static int ReleaseSync(nint keyedMutex, ulong key)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.EnterHot("ReleaseSync");
        var hr = ((delegate* unmanaged<nint, ulong, int>)Com.Table(keyedMutex)[IDXGIKeyedMutexSlot.ReleaseSync])(keyedMutex, key);
        crumb.Leave(hr);
        return hr;
    }

    // ----- Swap chains (GPU viewport in the editor process) -----

    public const uint SwapEffectFlipDiscard = 4, ScalingStretch = 0, ScalingNone = 1, AlphaIgnore = 3, UsageRenderTargetOutput = 0x20;
    public const uint SwapChainFlagFrameLatencyWaitable = 64;
    public const int StatusOccluded = 0x087A0001;

    /// <summary>
    /// Flip-model swap chain on a window (IDXGIFactory2::CreateSwapChainForHwnd via the device adapter's factory): two BGRA8 buffers, a
    /// frame-latency waitable object, Alt+Enter left to the app. <paramref name="scaling"/> sets how DWM maps a buffer of another size than the
    /// window: <see cref="ScalingNone"/> for the player (the viewport centres its frame, never stretched across a resized window);
    /// <see cref="ScalingStretch"/> for a side-window mirror (canvas-region buffer fitted to an aspect-locked window).
    /// DXGI_SCALING_ASPECT_RATIO_STRETCH is rejected for HWND swap chains.
    /// </summary>
    public static nint CreateSwapChain(nint device, nint window, int width, int height, uint scaling)
    {
        var adapter = AdapterOf(device);
        if (adapter == 0)
            throw new GpuException(unchecked((int)0x80004005), "The device's adapter");
        nint factory = 0;
        try
        {
            var iid = Iid.DxgiFactory2;
            Com.Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Table(adapter)[IDXGIObjectSlot.GetParent])(adapter, &iid, &factory), "IDXGIObject::GetParent");
            var desc = new SwapChainDesc1
            {
                Width = (uint)Math.Max(width, 8),
                Height = (uint)Math.Max(height, 8),
                Format = DxgiFormat.B8G8R8A8Unorm,
                SampleCount = 1,
                BufferUsage = UsageRenderTargetOutput,
                BufferCount = 2,
                Scaling = scaling,
                SwapEffect = SwapEffectFlipDiscard,
                AlphaMode = AlphaIgnore,
                Flags = SwapChainFlagFrameLatencyWaitable,
            };
            nint swapChain;
            Com.Check(((delegate* unmanaged<nint, nint, nint, SwapChainDesc1*, nint, nint, nint*, int>)Com.Table(factory)[IDXGIFactory2Slot.CreateSwapChainForHwnd])(factory, device, window, &desc, 0, 0, &swapChain),
                "CreateSwapChainForHwnd");

            // Disable DXGI's Alt+Enter full screen (Alt orbits the 3D view) and its Print Screen handling.
            _ = ((delegate* unmanaged<nint, nint, uint, int>)Com.Table(factory)[IDXGIFactorySlot.MakeWindowAssociation])(factory, window, 0x2 | 0x4);
            return swapChain;
        }
        finally
        {
            Com.Release(ref factory);
            Com.Release(ref adapter);
        }
    }

    /// <summary>IDXGISwapChain2: caps queued frames at one; returns the event signalled when the next may be drawn (0 if unsupported).</summary>
    public static nint FrameLatencyWaitable(nint swapChain)
    {
        var swapChain2 = Com.Query(swapChain, Iid.DxgiSwapChain2);
        if (swapChain2 == 0)
            return 0;
        try
        {
            _ = ((delegate* unmanaged<nint, uint, int>)Com.Table(swapChain2)[IDXGISwapChain2Slot.SetMaximumFrameLatency])(swapChain2, 1);
            return ((delegate* unmanaged<nint, nint>)Com.Table(swapChain2)[IDXGISwapChain2Slot.GetFrameLatencyWaitableObject])(swapChain2);
        }
        finally
        {
            Com.Release(ref swapChain2);
        }
    }

    /// <summary>IDXGISwapChain::GetBuffer(0) as an ID3D11Texture2D (the caller releases it before any resize).</summary>
    public static nint BackBuffer(nint swapChain)
    {
        var iid = Iid.D3D11Texture2D;
        nint texture;
        Com.Check(((delegate* unmanaged<nint, uint, Guid*, nint*, int>)Com.Table(swapChain)[IDXGISwapChainSlot.GetBuffer])(swapChain, 0, &iid, &texture), "GetBuffer");
        return texture;
    }

    /// <summary>IDXGISwapChain::Present: S_OK, DXGI_STATUS_OCCLUDED, or a device-lost code.</summary>
    public static int Present(nint swapChain, uint syncInterval, uint flags)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.EnterHot("Present", syncInterval);
        var hr = ((delegate* unmanaged<nint, uint, uint, int>)Com.Table(swapChain)[IDXGISwapChainSlot.Present])(swapChain, syncInterval, flags);
        crumb.Leave(hr);
        return hr;
    }

    // DXGI_FRAME_STATISTICS: present count shown at the last vblank, refresh counts, and that vblank's QPC and GPU times.
    private struct FrameStatisticsData
    {
        public uint PresentCount, PresentRefreshCount, SyncRefreshCount;
        public long SyncQpcTime, SyncGpuTime;
    }

    /// <summary>IDXGISwapChain::GetLastPresentCount: count of the swap chain's last Present; 0 on failure.</summary>
    public static uint LastPresentCount(nint swapChain)
    {
        if (swapChain == 0)
            return 0;
        uint count = 0;
        var hr = ((delegate* unmanaged<nint, uint*, int>)Com.Table(swapChain)[IDXGISwapChainSlot.GetLastPresentCount])(swapChain, &count);
        return hr >= 0 ? count : 0;
    }

    /// <summary>
    /// IDXGISwapChain::GetFrameStatistics: the present shown at the last vblank and that vblank's QPC; false when unavailable (windowed swap
    /// chains report only while DWM composes the window; DISJOINT after a mode change).
    /// </summary>
    public static bool FrameStatistics(nint swapChain, out uint presentCount, out long syncQpc)
    {
        (presentCount, syncQpc) = (0, 0);
        if (swapChain == 0)
            return false;
        FrameStatisticsData data;
        var hr = ((delegate* unmanaged<nint, FrameStatisticsData*, int>)Com.Table(swapChain)[IDXGISwapChainSlot.GetFrameStatistics])(swapChain, &data);
        if (hr < 0 || data.PresentCount == 0 || data.SyncQpcTime == 0)
            return false;
        (presentCount, syncQpc) = (data.PresentCount, data.SyncQpcTime);
        return true;
    }

    /// <summary>IDXGISwapChain::ResizeBuffers keeping count and format (all buffer references must be released first).</summary>
    public static int ResizeBuffers(nint swapChain, int width, int height)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter("ResizeBuffers", $"{width}x{height}");
        var hr = ((delegate* unmanaged<nint, uint, uint, uint, uint, uint, int>)Com.Table(swapChain)[IDXGISwapChainSlot.ResizeBuffers])(swapChain, 0, (uint)Math.Max(width, 8), (uint)Math.Max(height, 8), 0, SwapChainFlagFrameLatencyWaitable);
        crumb.Leave(hr);
        return hr;
    }

    /// <summary>
    /// IDXGIAdapter3::QueryVideoMemoryInfo for dedicated memory (node 0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL): the process's budget and current
    /// usage. False on failure.
    /// </summary>
    public static bool QueryVideoMemory(nint adapter3, out VideoMemoryInfo info)
    {
        VideoMemoryInfo result;
        var hr = ((delegate* unmanaged<nint, uint, uint, VideoMemoryInfo*, int>)Com.Table(adapter3)[IDXGIAdapter3Slot.QueryVideoMemoryInfo])(adapter3, 0, 0, &result);
        info = result;
        return hr >= 0;
    }

    /// <summary>The DXGI adapter behind a Direct3D 11 device (IDXGIDevice::GetAdapter).</summary>
    public static nint AdapterOf(nint device)
    {
        var dxgiDevice = Com.Query(device, Iid.DxgiDevice);
        if (dxgiDevice == 0)
            return 0;
        try
        {
            nint adapter;
            var hr = ((delegate* unmanaged<nint, nint*, int>)Com.Table(dxgiDevice)[IDXGIDeviceSlot.GetAdapter])(dxgiDevice, &adapter);
            return hr < 0 ? 0 : adapter;
        }
        finally
        {
            Com.Release(ref dxgiDevice);
        }
    }

}

// ----- Legacy D3D11 vtable slots (moved out of ComSlots.cs by Pass 6.0A3 W0: they go with this file) -----

/// <summary>IDXGIKeyedMutex: AcquireSync, ReleaseSync.</summary>
internal static class IDXGIKeyedMutexSlot
{
    public const int AcquireSync = IDXGIDeviceSubObjectSlot.End, ReleaseSync = IDXGIDeviceSubObjectSlot.End + 1;
}

// ----- Direct3D 11 (d3d11.h, d3d11_1.h) -----

/// <summary>ID3D11Device, in its declaration order (CreateBuffer first, GetExceptionMode last).</summary>
internal static class ID3D11DeviceSlot
{
    public const int CreateBuffer = IUnknownSlot.End, CreateTexture2D = IUnknownSlot.End + 2, CreateTexture3D = IUnknownSlot.End + 3,
        CreateShaderResourceView = IUnknownSlot.End + 4, CreateRenderTargetView = IUnknownSlot.End + 6, CreateVertexShader = IUnknownSlot.End + 9,
        CreatePixelShader = IUnknownSlot.End + 12, CreateBlendState = IUnknownSlot.End + 17, CreateRasterizerState = IUnknownSlot.End + 19,
        CreateSamplerState = IUnknownSlot.End + 20, CreateQuery = IUnknownSlot.End + 21, GetDeviceRemovedReason = IUnknownSlot.End + 36,
        GetImmediateContext = IUnknownSlot.End + 37, End = IUnknownSlot.End + 40;
}

/// <summary>ID3D11Device1: OpenSharedResourceByName (its seventh method).</summary>
internal static class ID3D11Device1Slot
{
    public const int OpenSharedResourceByName = ID3D11DeviceSlot.End + 6;
}

/// <summary>ID3D11DeviceChild: GetDevice, GetPrivateData, SetPrivateData, SetPrivateDataInterface.</summary>
internal static class ID3D11DeviceChildSlot
{
    public const int End = IUnknownSlot.End + 4;
}

/// <summary>ID3D11Resource: GetType, SetEvictionPriority, GetEvictionPriority.</summary>
internal static class ID3D11ResourceSlot
{
    public const int End = ID3D11DeviceChildSlot.End + 3;
}

/// <summary>ID3D11Texture2D: GetDesc.</summary>
internal static class ID3D11Texture2DSlot
{
    public const int GetDesc = ID3D11ResourceSlot.End;
}

/// <summary>ID3D11DeviceContext, in its declaration order (VSSetConstantBuffers first). <see cref="EndQuery"/> is the method named End.</summary>
internal static class ID3D11DeviceContextSlot
{
    private const int First = ID3D11DeviceChildSlot.End;

    public const int VSSetConstantBuffers = First, PSSetShaderResources = First + 1, PSSetShader = First + 2, PSSetSamplers = First + 3,
        VSSetShader = First + 4, Draw = First + 6, Map = First + 7, Unmap = First + 8, PSSetConstantBuffers = First + 9, IASetInputLayout = First + 10,
        IASetPrimitiveTopology = First + 17, Begin = First + 20, EndQuery = First + 21, GetData = First + 22, OMSetRenderTargets = First + 26,
        OMSetBlendState = First + 28, RSSetState = First + 36, RSSetViewports = First + 37, RSSetScissorRects = First + 38,
        CopySubresourceRegion = First + 39, CopyResource = First + 40, UpdateSubresource = First + 41, ClearRenderTargetView = First + 43,
        ClearState = First + 103, Flush = First + 104;
}

/// <summary>ID3D11VideoDevice: ... GetVideoDecoderProfileCount, GetVideoDecoderProfile (its ninth and tenth methods).</summary>
internal static class ID3D11VideoDeviceSlot
{
    public const int GetVideoDecoderProfileCount = IUnknownSlot.End + 8, GetVideoDecoderProfile = IUnknownSlot.End + 9;
}

/// <summary>ID3D11Multithread: Enter, Leave, SetMultithreadProtected, GetMultithreadProtected.</summary>
internal static class ID3D11MultithreadSlot
{
    public const int SetMultithreadProtected = IUnknownSlot.End + 2;
}

// ----- Direct3D 11.3/11.4 shared-fence interop (the editor opens the D3D12 worker's shared fence) -----

/// <summary>ID3D11Device5 (d3d11_4.h), after ID3D11Device4: 2 methods, slots 67..68.</summary>
internal static class ID3D11Device5Slot
{
    private const int First = ID3D11DeviceSlot.End + 24; // ID3D11Device1 (7), Device2 (4), Device3 (11), Device4 (2)

    public const int OpenSharedFence = First, CreateFence = First + 1;

    public const int End = First + 2;
}

/// <summary>ID3D11DeviceContext4 (d3d11_4.h), after ID3D11DeviceContext3: 2 methods, slots 147..148.</summary>
internal static class ID3D11DeviceContext4Slot
{
    private const int First = ID3D11DeviceChildSlot.End + 140; // ID3D11DeviceContext (108), Context1 (19), Context2 (10), Context3 (3)

    public const int Signal = First, Wait = First + 1;

    public const int End = First + 2;
}

/// <summary>ID3D11Fence (d3d11_3.h), after ID3D11DeviceChild: 3 methods, slots 7..9.</summary>
internal static class ID3D11FenceSlot
{
    private const int First = ID3D11DeviceChildSlot.End;

    public const int CreateSharedHandle = First, GetCompletedValue = First + 1, SetEventOnCompletion = First + 2;

    public const int End = First + 3;
}

/// <summary>The legacy D3D11 tables against d3d11.h, d3d11_3.h and d3d11_4.h (as <see cref="ComSlotChecks"/> does for the rest).</summary>
internal static class ComSlotChecks11
{
    public const bool TablesMatchHeaders =
        ID3D11Device5Slot.End == 69 &&
        ID3D11DeviceContext4Slot.End == 149 &&
        ID3D11FenceSlot.End == 10 &&
        ID3D11DeviceSlot.End == 43 &&
        ID3D11DeviceContext4Slot.Wait == 148 &&
        ID3D11Device5Slot.OpenSharedFence == 67;

    public const int Verified = 1 / (TablesMatchHeaders ? 1 : 0);
}
}

namespace HandPegApp.Compositor
{
// ----- The retiring D3D11 backend's halves of GpuDevice, GpuTexture and ShaderLibrary (Pass 6.0A3 W0) -----
//
// GpuDevice.cs and ShaderLibrary.cs are pure Direct3D 12: their bodiless "partial void Legacy..." hooks are implemented here. Deleting this
// file removes the D3D11 device (multithread-protected for Media Foundation), its fixed states, its textures' COM views and its SM 5.0
// shader objects at once: GpuDevice.Create then makes the D3D12 device, and every caller still naming a member below stops compiling
// until it is ported to the D3D12 contract (GpuDevice.D3D12, GpuTexture.Dx12 / SrvIndex / RtvHandle, ShaderLibrary.Bytecode).

internal sealed unsafe partial class GpuDevice
{
    private nint _device;
    private nint _device1;
    private nint _context;
    private nint _constants;
    private nint _linearClamp, _pointClamp, _linearBorder, _linearWrap;
    private nint _premultipliedOver, _additive, _rasterizer;

    /// <summary>The D3D11 device (legacy backend; throws on a D3D12 device, whose work goes through <see cref="D3D12"/>).</summary>
    public D3D11Device Device => _device != 0 || D3D12 is null ? new(_device) : throw Not11();

    /// <summary>The same device as an ID3D11Device1 (shared resources by name).</summary>
    public D3D11Device Device1 => _device1 != 0 || D3D12 is null ? new(_device1) : throw Not11();

    public D3D11Context Context => _context != 0 || D3D12 is null ? new(_context) : throw Not11();

    private static InvalidOperationException Not11() => new("This is a Direct3D 12 device: its work goes through GpuDevice.D3D12, not the D3D11 device and context.");

    static partial void CreateLegacy(int adapterIndex, long luid, bool allowWarp, ref GpuDevice? made)
    {
        var gpu = new GpuDevice();
        try
        {
            gpu.CreateOn(adapterIndex, luid, allowWarp);
            gpu.CreateStates();
            made = gpu;
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
    }

    partial void LegacyBackend(ref Services.GpuRenderBackend backend)
    {
        if (_device != 0)
            backend = Services.GpuRenderBackend.D3D11;
    }

    partial void LegacyDevicePointer(ref nint pointer)
    {
        pointer = _device;
    }

    partial void LegacyRemovedReason(ref int reason)
    {
        if (_device != 0)
            reason = Device.GetDeviceRemovedReason();
    }

    partial void LegacyTexture(int width, int height, uint format, bool renderTarget, ref GpuTexture? made)
    {
        if (_device != 0)
            made = CreateTexture(width, height, format, renderTarget, 0u, null);
    }

    private void CreateOn(int adapterIndex, long luid, bool allowWarp)
    {
        var factory = Dxgi.CreateFactory();
        nint adapter = 0;
        try
        {
            if (luid != 0)
            {
                for (uint i = 0; i < 16 && adapter == 0; i++)
                {
                    var candidate = Dxgi.EnumAdapter(factory, i);
                    if (candidate == 0)
                        break;
                    if (Dxgi.Describe(candidate).Luid == luid)
                        (adapter, AdapterIndex) = (candidate, (int)i);
                    else
                        Com.Release(ref candidate);
                }
            }
            else if (adapterIndex >= 0)
            {
                adapter = Dxgi.EnumAdapter(factory, (uint)adapterIndex);
                AdapterIndex = adapter != 0 ? adapterIndex : -1;
            }

            if (adapter == 0 && luid == 0)
                adapter = Dxgi.HighPerformanceAdapter(factory);

            var levels = stackalloc uint[2] { D3D11.FeatureLevel11_1, D3D11.FeatureLevel11_0 };
            uint level;
            nint device = 0, context = 0;
            var flags = D3D11.CreateBgraSupport | D3D11.CreateVideoSupport;
            var hr = adapter != 0
                ? Dxgi.D3D11CreateDevice(adapter, D3D11.DriverUnknown, 0, flags, levels, 2, D3D11.SdkVersion, &device, &level, &context)
                : -1;
            if (hr < 0 && adapter != 0)
            {
                // Adapters without video support (or drivers rejecting the flag) can still composite.
                hr = Dxgi.D3D11CreateDevice(adapter, D3D11.DriverUnknown, 0, D3D11.CreateBgraSupport, levels, 2, D3D11.SdkVersion, &device, &level, &context);
            }

            if (hr < 0)
            {
                if (!allowWarp)
                    Com.Check(hr, "D3D11CreateDevice");
                Com.Release(ref adapter);
                Com.Check(Dxgi.D3D11CreateDevice(0, D3D11.DriverWarp, 0, D3D11.CreateBgraSupport, levels, 2, D3D11.SdkVersion, &device, &level, &context), "D3D11CreateDevice (WARP)");
                IsWarp = true;
                AdapterIndex = -1;
            }

            (_device, _context) = (device, context);
            _device1 = Com.Query(_device, Iid.D3D11Device1);

            // Describe the adapter actually used (also when chosen by preference or after the WARP fallback).
            var used = Dxgi.AdapterOf(_device);
            if (used != 0)
            {
                var desc = Dxgi.Describe(used);
                AdapterLuid = desc.Luid;
                AdapterName = Dxgi.Name(desc);
                HandPegApp.Services.GpuNativeBreadcrumbs.Adapter = desc.Luid; // adapter tagged on this process's GPU breadcrumbs
                VendorId = desc.VendorId;
                IsWarp |= (desc.Flags & AdapterDesc1.FlagSoftware) != 0;
                DedicatedVideoMemory = IsWarp ? 0 : (long)desc.DedicatedVideoMemory;
                SharedSystemMemory = IsWarp ? 0 : (long)desc.SharedSystemMemory;
                if (AdapterIndex < 0 && !IsWarp)
                    AdapterIndex = IndexOf(factory, desc.Luid);
                Com.Release(ref used);
            }

            // Media Foundation's decoder calls the device from its own threads.
            var multithread = Com.Query(_device, Iid.D3D11Multithread);
            if (multithread != 0)
            {
                ((delegate* unmanaged<nint, int, int>)Com.Table(multithread)[ID3D11MultithreadSlot.SetMultithreadProtected])(multithread, 1);
                Com.Release(ref multithread);
            }
        }
        finally
        {
            Com.Release(ref adapter);
            Com.Release(ref factory);
        }
    }

    private static int IndexOf(nint factory, long luid)
    {
        for (uint i = 0; i < 16; i++)
        {
            var adapter = Dxgi.EnumAdapter(factory, i);
            if (adapter == 0)
                break;
            var match = Dxgi.Describe(adapter).Luid == luid;
            Com.Release(ref adapter);
            if (match)
                return (int)i;
        }

        return -1;
    }

    private void CreateStates()
    {
        var device = Device;
        _constants = device.CreateBuffer(new BufferDesc
        {
            ByteWidth = (uint)PassConstants.SizeInBytes,
            Usage = D3D11.UsageDynamic,
            BindFlags = D3D11.BindConstantBuffer,
            CpuAccessFlags = D3D11.CpuWrite,
        });

        _linearClamp = device.CreateSamplerState(Sampler(D3D11.FilterLinear, D3D11.AddressClamp));
        _pointClamp = device.CreateSamplerState(Sampler(D3D11.FilterPoint, D3D11.AddressClamp));
        _linearBorder = device.CreateSamplerState(Sampler(D3D11.FilterLinear, D3D11.AddressBorder));
        _linearWrap = device.CreateSamplerState(Sampler(D3D11.FilterLinear, D3D11.AddressWrap));

        // Premultiplied over: src + dst * (1 - src alpha), for colour and alpha.
        var blend = default(BlendDesc);
        blend.Targets[0] = new RenderTargetBlendDesc
        {
            BlendEnable = 1,
            SrcBlend = D3D11.BlendOne,
            DestBlend = D3D11.BlendInvSrcAlpha,
            BlendOp = D3D11.BlendOpAdd,
            SrcBlendAlpha = D3D11.BlendOne,
            DestBlendAlpha = D3D11.BlendInvSrcAlpha,
            BlendOpAlpha = D3D11.BlendOpAdd,
            WriteMask = 0xF,
        };
        _premultipliedOver = device.CreateBlendState(blend);

        // Additive (shutter sub-frame sums, light particles): src + dst, for colour and alpha.
        var added = blend;
        added.Targets[0].DestBlend = D3D11.BlendOne;
        added.Targets[0].DestBlendAlpha = D3D11.BlendOne;
        _additive = device.CreateBlendState(added);

        // Scissor enabled: every pass sets it to its full target or, for layers on the letterboxed player canvas, the picture rect.
        _rasterizer = device.CreateRasterizerState(new RasterizerDesc { FillMode = D3D11.FillSolid, CullMode = D3D11.CullNone, DepthClipEnable = 1, ScissorEnable = 1 });
    }

    private static SamplerDesc Sampler(uint filter, uint address) => new()
    {
        Filter = filter,
        AddressU = address,
        AddressV = address,
        AddressW = address,
        MaxAnisotropy = 1,
        ComparisonFunc = D3D11.ComparisonNever,
        MaxLod = float.MaxValue,
    };

    /// <summary>Binds the shared baseline state: samplers, constants, rasterizer, no input layout.</summary>
    public void BindCommon()
    {
        var context = Context;
        var samplers = stackalloc nint[4] { _linearClamp, _pointClamp, _linearBorder, _linearWrap };
        context.PSSetSamplers(0, 4, samplers);
        context.PSSetConstantBuffers(0, _constants);
        context.VSSetConstantBuffers(0, _constants);
        context.RSSetState(_rasterizer);
        context.IASetInputLayout(0);
    }

    /// <summary>Premultiplied over (true) or straight overwrite (false).</summary>
    public void SetBlend(bool over) => Context.OMSetBlendState(over ? _premultipliedOver : 0);

    /// <summary>The next draw blends additively.</summary>
    public void SetAdditive() => Context.OMSetBlendState(_additive);

    /// <summary>Uploads the pass constants (dynamic buffer mapped WRITE_DISCARD: the driver renames it, no stall).</summary>
    public void SetConstants(in PassConstants constants)
    {
        var context = Context;
        Com.Check(context.Map(_constants, 0, D3D11.MapWriteDiscard, 0, out var mapped), "Map constants");
        *(PassConstants*)mapped.Data = constants;
        context.Unmap(_constants, 0);
    }

    /// <summary>A texture of the legacy backend with D3D11 misc flags or initial data (throws on a D3D12 device).</summary>
    public GpuTexture CreateTexture(int width, int height, uint format, bool renderTarget, uint miscFlags = 0, SubresourceData* initial = null)
    {
        Interlocked.Increment(ref _texturesMade);
        var desc = new Texture2DDesc
        {
            Width = (uint)Math.Max(width, 1),
            Height = (uint)Math.Max(height, 1),
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleCount = 1,
            Usage = D3D11.UsageDefault,
            BindFlags = D3D11.BindShaderResource | (renderTarget ? D3D11.BindRenderTarget : 0),
            MiscFlags = miscFlags,
        };
        var texture = Device.CreateTexture2D(desc, initial);
        nint srv = 0, rtv = 0;
        try
        {
            srv = format is DxgiFormat.Nv12 or DxgiFormat.P010 ? 0 : Device.CreateShaderResourceView(texture);
            rtv = renderTarget ? Device.CreateRenderTargetView(texture) : 0;
        }
        catch
        {
            // View creation failed (memory pressure, unsupported format): release what was created, then rethrow.
            Com.Release(ref srv);
            Com.Release(ref texture);
            throw;
        }

        return new GpuTexture(texture, srv, rtv, width, height, format);
    }

    // IDXGIDevice3 (dxgi1_3.h) interface id; Trim is its first own method (IDXGIDevice3Slot.Trim).
    private static readonly Guid DxgiDevice3 = new("6007896c-3244-4afd-bf18-a6d3beda5023");

    // Clears context state (every render rebinds via BindCommon and its passes), flushes queued work and calls IDXGIDevice3::Trim to
    // release allocations the driver kept for reuse; between frames on the drawing thread.
    partial void LegacyTrim(ref bool trimmed)
    {
        if (_context == 0)
            return;
        var context = Context;
        context.ClearState();
        context.Flush();
        var device3 = Com.Query(_device, DxgiDevice3);
        if (device3 == 0)
            return;
        try
        {
            ((delegate* unmanaged<nint, void>)Com.Table(device3)[IDXGIDevice3Slot.Trim])(device3);
            trimmed = true;
        }
        finally
        {
            Com.Release(ref device3);
        }
    }

    /// <summary>Staging texture for CPU readback or upload (tests, benchmark); never on the preview path.</summary>
    public nint CreateStaging(int width, int height, uint format, bool read = true)
    {
        return Device.CreateTexture2D(new Texture2DDesc
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleCount = 1,
            Usage = D3D11.UsageStaging,
            CpuAccessFlags = read ? D3D11.CpuRead : D3D11.CpuWrite,
        });
    }

    partial void DisposeLegacy()
    {
        if (_context != 0)
            Context.ClearState();
        Com.Release(ref _rasterizer);
        Com.Release(ref _additive);
        Com.Release(ref _premultipliedOver);
        Com.Release(ref _linearWrap);
        Com.Release(ref _linearBorder);
        Com.Release(ref _pointClamp);
        Com.Release(ref _linearClamp);
        Com.Release(ref _constants);
        Com.Release(ref _context);
        Com.Release(ref _device1);
        Com.Release(ref _device);
    }
}

internal sealed partial class GpuTexture
{
    private nint _texture, _srv, _rtv;

    /// <summary>A texture of the legacy backend with its SRV and RTV (either may be 0).</summary>
    internal GpuTexture(nint texture, nint srv, nint rtv, int width, int height, uint format)
    {
        (_texture, _srv, _rtv) = (texture, srv, rtv);
        Width = width;
        Height = height;
        Format = format;
        Views = rtv != 0 ? GpuTextureUse.RenderTarget : GpuTextureUse.Sampled;
    }

    /// <summary>The legacy backend's texture (ID3D11Texture2D*); on a D3D12 texture its resource.</summary>
    public nint Texture => _texture != 0 ? _texture : Resource;

    /// <summary>The legacy backend's shader resource view; 0 on a D3D12 texture (<see cref="SrvIndex"/>).</summary>
    public nint Srv => _srv;

    /// <summary>The legacy backend's render target view; 0 on a D3D12 texture (<see cref="RtvHandle"/>).</summary>
    public nint Rtv => _rtv;

    partial void LegacyResource(ref nint resource)
    {
        resource = _texture;
    }

    partial void DisposeLegacy()
    {
        Com.Release(ref _rtv);
        Com.Release(ref _srv);
        Com.Release(ref _texture);
    }
}

internal sealed partial class ShaderLibrary
{
    // The SM 5.0 DXBC blobs HandPegApp.csproj embeds while this file exists (HlslLegacySource), made into D3D11 shader objects on a
    // legacy device; a D3D12 device has none (its passes bind ShaderLibrary.Bytecode into pipeline states).
    partial void LoadLegacy(GpuDevice gpu, ref Dictionary<string, nint>? objects)
    {
        if (gpu.D3D12 is not null || gpu.DevicePointer == 0)
            return;
        var made = new Dictionary<string, nint>(StringComparer.Ordinal);
        var assembly = typeof(ShaderLibrary).Assembly;
        const string prefix = "HandPegApp.Shaders.";
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".cso", StringComparison.Ordinal))
                continue;

            using var stream = assembly.GetManifestResourceStream(name)!;
            var code = new byte[stream.Length];
            stream.ReadExactly(code);
            var entry = name[prefix.Length..^4];
            made[entry] = entry.StartsWith("VS", StringComparison.Ordinal) ? gpu.Device.CreateVertexShader(code) : gpu.Device.CreatePixelShader(code);
        }

        objects = made;
    }
}
}
