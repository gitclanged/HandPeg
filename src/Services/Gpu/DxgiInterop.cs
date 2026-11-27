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

    // ----- Pass 6.0A5 C: composition swap chains, tearing, HDR colour spaces and the viewport monitor's colour state -----

    /// <summary>IID_IDXGIFactoryMedia (CreateSwapChainForCompositionSurfaceHandle, its first method), IID_IDXGIFactory5, IID_IDXGIOutput6.</summary>
    public static readonly Guid IidFactoryMedia = new("41e7d1f2-a591-4f7b-a2e5-fa9c843e1c12"), IidFactory5 = new("7632e1f5-ee65-4dca-87fd-84cd75f8838d"),
        IidOutput6 = new("068346e8-aaec-4b84-add7-137f513f77a1");

    private const int FactoryMediaCreateSwapChainForCompositionSurfaceHandle = 3, Output6GetDesc1 = 27;

    /// <summary>DXGI_FEATURE_PRESENT_ALLOW_TEARING and DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT.</summary>
    private const uint FeaturePresentAllowTearing = 0, ColorSpaceSupportPresent = 1;

    /// <summary>
    /// IDXGIFactoryMedia::CreateSwapChainForCompositionSurfaceHandle: a flip-model swap chain on <paramref name="queue"/> (the DIRECT queue
    /// that draws into it) for the DirectComposition surface <paramref name="surface"/> (a handle another process made and duplicated into
    /// this one): <paramref name="buffers"/> buffers of <paramref name="format"/>, <paramref name="scaling"/> (ScalingStretch: the only one
    /// composition takes; the visual shows the buffer 1:1),
    /// <paramref name="flags"/> (PresentPolicy.SwapChainFlags, the frame-latency waitable). Throws <see cref="GpuException"/> on failure.
    /// </summary>
    public static nint CreateSwapChainForCompositionSurfaceHandle(nint queue, nint surface, int width, int height, uint format, uint flags, int buffers, uint scaling)
    {
        if (queue == 0 || surface == 0)
            throw new GpuException(Com.Unsupported, "The composition swap chain's queue or surface");
        var factory = Dxgi12.CreateFactory();
        var media = factory == 0 ? 0 : Com.Query(factory, IidFactoryMedia);
        try
        {
            if (media == 0)
                throw new GpuException(Com.Unsupported, "IDXGIFactoryMedia");
            var desc = new SwapChainDesc1
            {
                Width = (uint)Math.Max(width, 8),
                Height = (uint)Math.Max(height, 8),
                Format = format,
                SampleCount = 1,
                BufferUsage = UsageRenderTargetOutput,
                BufferCount = (uint)Math.Max(buffers, 2),
                Scaling = scaling,
                SwapEffect = SwapEffectFlipDiscard,
                AlphaMode = AlphaIgnore,
                Flags = flags,
            };
            nint swapChain = 0;
            var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter(NativeCallNames.CreateSwapChainForCompositionSurfaceHandle, $"{desc.Width}x{desc.Height}");
            var hr = ((delegate* unmanaged<nint, nint, nint, SwapChainDesc1*, nint, nint*, int>)Com.Table(media)[FactoryMediaCreateSwapChainForCompositionSurfaceHandle])(
                media, queue, surface, &desc, 0, &swapChain);
            crumb.Leave(hr);
            Com.Check(hr, "IDXGIFactoryMedia::CreateSwapChainForCompositionSurfaceHandle");
            return swapChain;
        }
        finally
        {
            Com.Release(ref media);
            Com.Release(ref factory);
        }
    }

    /// <summary>IDXGIFactory5::CheckFeatureSupport(DXGI_FEATURE_PRESENT_ALLOW_TEARING): presents may tear (variable refresh); false without it.</summary>
    public static bool TearingSupported()
    {
        var factory = Dxgi12.CreateFactory();
        var factory5 = factory == 0 ? 0 : Com.Query(factory, IidFactory5);
        try
        {
            if (factory5 == 0)
                return false;
            var allow = 0;
            return ((delegate* unmanaged<nint, uint, void*, uint, int>)Com.Table(factory5)[IDXGIFactory5Slot.CheckFeatureSupport])(factory5, FeaturePresentAllowTearing, &allow, sizeof(int)) >= 0
                   && allow != 0;
        }
        finally
        {
            Com.Release(ref factory5);
            Com.Release(ref factory);
        }
    }

    /// <summary>True when the swap chain presents <paramref name="colorSpace"/> (IDXGISwapChain3::CheckColorSpaceSupport, PRESENT bit).</summary>
    public static bool ColorSpaceSupported(nint swapChain, int colorSpace)
    {
        var swapChain3 = Com.Query(swapChain, Iid.DxgiSwapChain3);
        if (swapChain3 == 0)
            return false;
        try
        {
            uint support = 0;
            return ((delegate* unmanaged<nint, int, uint*, int>)Com.Table(swapChain3)[IDXGISwapChain3Slot.CheckColorSpaceSupport])(swapChain3, colorSpace, &support) >= 0
                   && (support & ColorSpaceSupportPresent) != 0;
        }
        finally
        {
            Com.Release(ref swapChain3);
        }
    }

    /// <summary>IDXGISwapChain3::SetColorSpace1 (scRGB, HDR10 or sRGB) after checking the swap chain presents it; false otherwise.</summary>
    public static bool SetColorSpace(nint swapChain, int colorSpace)
    {
        if (!ColorSpaceSupported(swapChain, colorSpace))
            return false;
        var swapChain3 = Com.Query(swapChain, Iid.DxgiSwapChain3);
        if (swapChain3 == 0)
            return false;
        try
        {
            var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter(NativeCallNames.SetColorSpace1, colorSpace);
            var hr = ((delegate* unmanaged<nint, int, int>)Com.Table(swapChain3)[IDXGISwapChain3Slot.SetColorSpace1])(swapChain3, colorSpace);
            crumb.Leave(hr);
            return hr >= 0;
        }
        finally
        {
            Com.Release(ref swapChain3);
        }
    }

    /// <summary>
    /// IDXGISwapChain::ResizeBuffers keeping the count, with <paramref name="format"/> and the creation <paramref name="flags"/> (a tearing
    /// swap chain must keep DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING on every resize). Every back-buffer reference released, the queue idle.
    /// </summary>
    public static int ResizeBuffers(nint swapChain, int width, int height, uint format, uint flags)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter("ResizeBuffers", $"{width}x{height}");
        var hr = ((delegate* unmanaged<nint, uint, uint, uint, uint, uint, int>)Com.Table(swapChain)[IDXGISwapChainSlot.ResizeBuffers])(swapChain, 0, (uint)Math.Max(width, 8), (uint)Math.Max(height, 8), format, flags);
        crumb.Leave(hr);
        return hr;
    }

    // DXGI_OUTPUT_DESC1 (152 bytes): the fields read here.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 152)]
    private struct OutputDesc1
    {
        [System.Runtime.InteropServices.FieldOffset(88)] public nint Monitor;
        [System.Runtime.InteropServices.FieldOffset(100)] public int ColorSpace;
        [System.Runtime.InteropServices.FieldOffset(140)] public float MaxLuminance;
    }

    /// <summary>
    /// The colour state of the output showing <paramref name="monitor"/> (IDXGIOutput6::GetDesc1 on every adapter's outputs): advanced colour
    /// (HDR10 output colour space) and its peak luminance; SDR (80 nits white) where no output matches or DXGI 1.6 is missing. SDR white is
    /// not read (DisplayConfig): 80 nits, scRGB 1.0.
    /// </summary>
    public static DisplayState DisplayOf(nint monitor)
    {
        var sdr = new DisplayState(false, 0, 80);
        var factory = Dxgi12.CreateFactory();
        if (factory == 0 || monitor == 0)
        {
            Com.Release(ref factory);
            return sdr;
        }

        try
        {
            for (uint a = 0; a < 16; a++)
            {
                nint adapter;
                if (((delegate* unmanaged<nint, uint, nint*, int>)Com.Table(factory)[IDXGIFactory1Slot.EnumAdapters1])(factory, a, &adapter) < 0)
                    break;
                try
                {
                    for (uint o = 0; o < 16; o++)
                    {
                        nint output;
                        if (((delegate* unmanaged<nint, uint, nint*, int>)Com.Table(adapter)[IDXGIObjectSlot.End])(adapter, o, &output) < 0)
                            break;
                        var output6 = Com.Query(output, IidOutput6);
                        Com.Release(ref output);
                        if (output6 == 0)
                            continue;
                        try
                        {
                            OutputDesc1 desc;
                            if (((delegate* unmanaged<nint, OutputDesc1*, int>)Com.Table(output6)[Output6GetDesc1])(output6, &desc) >= 0 && desc.Monitor == monitor)
                                return new DisplayState(desc.ColorSpace == PresentPolicy.ColorSpaceHdr10, desc.MaxLuminance, 80);
                        }
                        finally
                        {
                            Com.Release(ref output6);
                        }
                    }
                }
                finally
                {
                    Com.Release(ref adapter);
                }
            }

            return sdr;
        }
        finally
        {
            Com.Release(ref factory);
        }
    }
}

/// <summary>
/// Pass 6.0A5 C: the DirectComposition calls that host a worker's composition swap chain in an editor window: a surface handle
/// (DCompositionCreateSurfaceHandle, duplicated into the worker), and an IDCompositionDevice target, visual and surface over the HWND.
/// IDCompositionDevice slots: Commit 3, CreateTargetForHwnd 6, CreateVisual 7, CreateSurfaceFromHandle 10; IDCompositionTarget SetRoot 3;
/// IDCompositionVisual SetContent 15.
/// </summary>
internal static unsafe partial class DComp
{
    /// <summary>COMPOSITIONOBJECT_ALL_ACCESS.</summary>
    public const uint AllAccess = 0x0003;

    /// <summary>IID_IDCompositionDevice.</summary>
    public static readonly Guid IidDevice = new("c37ea93a-e7aa-450d-b16f-9746cb0407f3");

    private const int DeviceCommit = 3, DeviceCreateTargetForHwnd = 6, DeviceCreateVisual = 7, DeviceCreateSurfaceFromHandle = 10, TargetSetRoot = 3, VisualSetContent = 15;

    [System.Runtime.InteropServices.LibraryImport("dcomp.dll")]
    private static partial int DCompositionCreateSurfaceHandle(uint desiredAccess, nint securityAttributes, out nint surfaceHandle);

    [System.Runtime.InteropServices.LibraryImport("dcomp.dll")]
    private static partial int DCompositionCreateDevice(nint dxgiDevice, in Guid iid, out nint device);

    /// <summary>A new composition surface handle (0 on failure); the caller closes it.</summary>
    public static nint CreateSurfaceHandle() => DCompositionCreateSurfaceHandle(AllAccess, 0, out var handle) >= 0 ? handle : 0;

    /// <summary>An IDCompositionDevice without a rendering device (it only hosts surfaces made from handles); 0 on failure.</summary>
    public static nint CreateDevice() => DCompositionCreateDevice(0, IidDevice, out var device) >= 0 ? device : 0;

    public static int CreateTargetForHwnd(nint device, nint window, out nint target)
    {
        nint made = 0;
        var hr = ((delegate* unmanaged<nint, nint, int, nint*, int>)Com.Table(device)[DeviceCreateTargetForHwnd])(device, window, 1, &made);
        target = hr >= 0 ? made : 0;
        return hr;
    }

    public static int CreateVisual(nint device, out nint visual)
    {
        nint made = 0;
        var hr = ((delegate* unmanaged<nint, nint*, int>)Com.Table(device)[DeviceCreateVisual])(device, &made);
        visual = hr >= 0 ? made : 0;
        return hr;
    }

    public static int CreateSurfaceFromHandle(nint device, nint handle, out nint surface)
    {
        nint made = 0;
        var hr = ((delegate* unmanaged<nint, nint, nint*, int>)Com.Table(device)[DeviceCreateSurfaceFromHandle])(device, handle, &made);
        surface = hr >= 0 ? made : 0;
        return hr;
    }

    public static int SetContent(nint visual, nint content) => ((delegate* unmanaged<nint, nint, int>)Com.Table(visual)[VisualSetContent])(visual, content);

    public static int SetRoot(nint target, nint visual) => ((delegate* unmanaged<nint, nint, int>)Com.Table(target)[TargetSetRoot])(target, visual);

    public static int Commit(nint device) => ((delegate* unmanaged<nint, int>)Com.Table(device)[DeviceCommit])(device);
}
