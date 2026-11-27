namespace HandPegApp.Compositor.Native;

// ----- DXGI structures, constants and the editor's flip-model swap chains on a Direct3D 12 queue -----
//
// Pass 6.0A3: the DXGI half of the retired legacy interop file. Adapters are found through Dxgi12 (CreateDXGIFactory2, by LUID or GPU
// preference); the output ring is synchronized by its shared fence (OutputSlotGate), never by a keyed mutex.

internal static class DxgiFormat
{
    public const uint R32G32B32A32Float = 2, R16G16B16A16Float = 10, R16G16Unorm = 35, R8G8B8A8Unorm = 28, R8G8Unorm = 49,
        R16Unorm = 56, R8Unorm = 61, B8G8R8A8Unorm = 87, Nv12 = 103, P010 = 104;
}

/// <summary>D3D12_BOX: a region of a subresource (right, bottom and back exclusive).</summary>
internal struct Box
{
    public uint Left, Top, Front, Right, Bottom, Back;
}

/// <summary>DXGI_SWAP_CHAIN_DESC1 (44 bytes).</summary>
internal struct SwapChainDesc1
{
    public uint Width, Height, Format;
    public int Stereo;
    public uint SampleCount, SampleQuality, BufferUsage, BufferCount, Scaling, SwapEffect, AlphaMode, Flags;
}

internal static unsafe class Dxgi
{
    // ----- Swap chains (GPU viewport in the editor process, on GpuPresenter's DIRECT queue) -----

    public const uint SwapEffectFlipDiscard = 4, ScalingStretch = 0, ScalingNone = 1, AlphaIgnore = 3, UsageRenderTargetOutput = 0x20;
    public const uint SwapChainFlagFrameLatencyWaitable = 64;
    public const int StatusOccluded = 0x087A0001;

    /// <summary>Back buffers of every swap chain made here (flip model: the presenter copies into the current one, then presents).</summary>
    public const int BufferCount = 2;

    /// <summary>
    /// Flip-model swap chain on a window, made on <paramref name="queue"/> (the DIRECT ID3D12CommandQueue that copies into its buffers:
    /// Direct3D 12 swap chains take the queue, not the device) through IDXGIFactory2::CreateSwapChainForHwnd of a CreateDXGIFactory2 factory:
    /// <see cref="BufferCount"/> BGRA8 buffers, a frame-latency waitable object, Alt+Enter left to the app. <paramref name="scaling"/> sets how
    /// DWM maps a buffer of another size than the window: <see cref="ScalingNone"/> for the player (the viewport centres its frame, never
    /// stretched across a resized window); <see cref="ScalingStretch"/> for a side-window mirror (canvas-region buffer fitted to an
    /// aspect-locked window). DXGI_SCALING_ASPECT_RATIO_STRETCH is rejected for HWND swap chains.
    /// </summary>
    public static nint CreateSwapChain(nint queue, nint window, int width, int height, uint scaling)
    {
        if (queue == 0)
            throw new GpuException(Com.Unsupported, "The presentation queue");
        var factory = Dxgi12.CreateFactory();
        if (factory == 0)
            throw new GpuException(Com.Unsupported, "CreateDXGIFactory2");
        try
        {
            var desc = new SwapChainDesc1
            {
                Width = (uint)Math.Max(width, 8),
                Height = (uint)Math.Max(height, 8),
                Format = DxgiFormat.B8G8R8A8Unorm,
                SampleCount = 1,
                BufferUsage = UsageRenderTargetOutput,
                BufferCount = BufferCount,
                Scaling = scaling,
                SwapEffect = SwapEffectFlipDiscard,
                AlphaMode = AlphaIgnore,
                Flags = SwapChainFlagFrameLatencyWaitable,
            };
            nint swapChain;
            Com.Check(((delegate* unmanaged<nint, nint, nint, SwapChainDesc1*, nint, nint, nint*, int>)Com.Table(factory)[IDXGIFactory2Slot.CreateSwapChainForHwnd])(factory, queue, window, &desc, 0, 0, &swapChain),
                "CreateSwapChainForHwnd");

            // Disable DXGI's Alt+Enter full screen (Alt orbits the 3D view) and its Print Screen handling.
            _ = ((delegate* unmanaged<nint, nint, uint, int>)Com.Table(factory)[IDXGIFactorySlot.MakeWindowAssociation])(factory, window, 0x2 | 0x4);
            return swapChain;
        }
        finally
        {
            Com.Release(ref factory);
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

    /// <summary>IDXGISwapChain3::GetCurrentBackBufferIndex: the buffer the next Present shows (the one to copy into); 0 without it.</summary>
    public static int CurrentBackBuffer(nint swapChain)
    {
        var swapChain3 = Com.Query(swapChain, Iid.DxgiSwapChain3);
        if (swapChain3 == 0)
            return 0;
        try
        {
            return (int)((delegate* unmanaged<nint, uint>)Com.Table(swapChain3)[IDXGISwapChain3Slot.GetCurrentBackBufferIndex])(swapChain3);
        }
        finally
        {
            Com.Release(ref swapChain3);
        }
    }

    /// <summary>IDXGISwapChain::GetBuffer(<paramref name="index"/>) as an ID3D12Resource (the caller releases every one before a resize).</summary>
    public static nint BackBuffer(nint swapChain, int index)
    {
        var iid = Iid.D3D12Resource;
        nint texture;
        Com.Check(((delegate* unmanaged<nint, uint, Guid*, nint*, int>)Com.Table(swapChain)[IDXGISwapChainSlot.GetBuffer])(swapChain, (uint)index, &iid, &texture), "GetBuffer");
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

    /// <summary>
    /// IDXGISwapChain::ResizeBuffers keeping count and format. Direct3D 12: the queue must be idle (no submitted copy into a buffer) and
    /// every back-buffer reference released first.
    /// </summary>
    public static int ResizeBuffers(nint swapChain, int width, int height)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter("ResizeBuffers", $"{width}x{height}");
        var hr = ((delegate* unmanaged<nint, uint, uint, uint, uint, uint, int>)Com.Table(swapChain)[IDXGISwapChainSlot.ResizeBuffers])(swapChain, 0, (uint)Math.Max(width, 8), (uint)Math.Max(height, 8), 0, SwapChainFlagFrameLatencyWaitable);
        crumb.Leave(hr);
        return hr;
    }
}
