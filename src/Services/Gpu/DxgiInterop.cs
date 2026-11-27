using System.Runtime.InteropServices;

namespace HandPegApp.Compositor.Native;

// ----- DXGI structures, constants and method wrappers (formats, adapters, shared handles, flip-model swap chains, video memory) -----
//
// Pass 6.0A3: what src\Compositor\Native\D3D11.cs held besides Direct3D 11 itself, kept when that file was deleted. No D3D11 type here.

internal static class DxgiFormat
{
    public const uint R32G32B32A32Float = 2, R16G16B16A16Float = 10, R16G16Unorm = 35, R8G8B8A8Unorm = 28, R8G8Unorm = 49,
        R16Unorm = 56, R8Unorm = 61, B8G8R8A8Unorm = 87, Nv12 = 103, P010 = 104;
}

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


internal static unsafe partial class Dxgi
{
    public const uint GpuPreferenceHighPerformance = 2;
    public const int NotFound = unchecked((int)0x887A0002);

    // DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE.
    private const uint SharedReadWrite = 0x80000001;

    [LibraryImport("dxgi.dll")]
    public static partial int CreateDXGIFactory1(Guid* interfaceId, nint* factory);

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
                Com.Check(((delegate* unmanaged<nint, nint, uint, char*, nint*, int>)Com.Table(resource1)[IDXGIResource1Slot.CreateSharedHandle])(resource1, 0, SharedReadWrite, n, &handle), "CreateSharedHandle");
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

    /// <summary>IDXGISwapChain::GetBuffer(0) as an ID3D12Resource (the caller releases it before any resize).</summary>
    public static nint BackBuffer(nint swapChain)
    {
        var iid = Iid.D3D12Resource;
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

    /// <summary>The DXGI adapter behind a device that implements IDXGIDevice (IDXGIDevice::GetAdapter).</summary>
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

/// <summary>IDXGIKeyedMutex: AcquireSync, ReleaseSync.</summary>
internal static class IDXGIKeyedMutexSlot
{
    public const int AcquireSync = IDXGIDeviceSubObjectSlot.End, ReleaseSync = IDXGIDeviceSubObjectSlot.End + 1;
}
