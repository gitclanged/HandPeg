using System.Runtime.InteropServices;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;
using static HandPegApp.Native.Kernel32;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 C: worker-owned DirectComposition presentation, fullscreen VRR and HDR output (PresentContract.cs) -----
// The editor publishes a composition surface handle (NextGenControl.PresentSurface*, duplicated into this process); the worker binds a
// flip-model swap chain to it (IDXGIFactoryMedia::CreateSwapChainForCompositionSurfaceHandle, PresentPolicy.SwapChainFlags), sets its colour
// (PresentPolicy.ColorFor, SetColorSpace1) and presents each player frame (PresentPolicy.PresentArgs: tearing at content rate in fullscreen
// VRR), reporting the generation bound and its PresentMode. No handle, no capability or a failure (PresentFailures, PresentMode.EditorCopy):
// the editor-side present path shows the output slot (kept as the fallback).
// Opt-in for now (HANDPEG_COMPOSITION_PRESENT=1): until the editor paces composed frames (the worker's frame-latency waitable and frame
// statistics; A/V sync measures the editor's own swap chain), ProbePresent leaves CompositionSwapChain unpublished, so the editor never
// offers a surface. Swap chains stay SDR (BGRA8 sRGB) until PSFinal applies the frame's output transform (Core.hlsl): an HDR swap chain
// would show gamma-encoded values as linear light.
public static unsafe partial class CompositorWorker
{
    /// <summary>Set to 1 to publish CompositionSwapChain (the editor then offers its surface and the worker presents).</summary>
    internal const string CompositionVariable = "HANDPEG_COMPOSITION_PRESENT";

    private static readonly bool CompositionAsked = Environment.GetEnvironmentVariable(CompositionVariable) == "1";

    // HDR composition swap chains wait for PSFinal's output transform (OutputTransforms.FinalConstants read by Core.hlsl).
    private static readonly bool HdrSwapChains = false;

    // DXGI_PRESENT_PARAMETERS (no dirty or scroll rectangles: the whole frame).
    [StructLayout(LayoutKind.Sequential)]
    private struct PresentParameters
    {
        public uint DirtyRectsCount;
        public nint DirtyRects, ScrollRect, ScrollOffset;
    }

    // The bound composition swap chain: the surface generation and handle (this process's duplicate, closed when replaced) it was made
    // for, the queue that presents it, its buffer size and colour, and whether it was made able to tear.
    private static nint _composedChain, _composedSurface;
    private static int _composedGeneration;
    private static Dx12Queue? _composedQueue;
    private static (int Width, int Height) _composedSize;
    private static SwapChainColor _composedColor;
    private static bool _composedTearing, _tearingProbed, _tearingSupported;

    /// <summary>
    /// Presents the player frame just published in <paramref name="output"/> on the worker's composition swap chain, binding (or
    /// rebinding) it to the editor's newest surface generation first. False: nothing presented (no surface, unsupported or failed).
    /// </summary>
    private static bool PresentDirect(CompositorSharedMemory shared, GpuDevice gpu, SceneRenderer renderer, GpuTexture output, int width, int height)
    {
        ref var control = ref shared.Control;

        // W1-FIX F4: the offer as one snapshot: the generation (raised last by the editor) read before and after the handle and the request;
        // a change between is an offer being replaced, and this frame stays the editor's. The bound handle is owned by identity: a new handle
        // is bound (the previous one closed once), the owned one under a newer generation is only acknowledged, so a stale generation never
        // pairs with a handle that is then closed and handed to DXGI again.
        var generation = Volatile.Read(ref NextGenControl.Int(ref control, NextGenControl.PresentSurfaceGeneration));
        var surface = (nint)Volatile.Read(ref NextGenControl.Long(ref control, NextGenControl.PresentSurface));
        var request = (PresentRequest)Volatile.Read(ref NextGenControl.Int(ref control, NextGenControl.PresentRequestFlags));
        if (Volatile.Read(ref NextGenControl.Int(ref control, NextGenControl.PresentSurfaceGeneration)) != generation)
            return false;
        if (surface == 0 || (request & PresentRequest.Composition) == 0 || gpu.D3D12 is not { } d3d12)
        {
            // The offer was withdrawn (or never made): drop what was bound, its handle closed once; the editor presents.
            if (_composedChain != 0 || _composedSurface != 0)
            {
                DisposePresent();
                Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.PresentActiveMode), (int)PresentMode.EditorCopy);
            }

            _composedGeneration = generation;
            return false;
        }

        if (surface != _composedSurface)
        {
            if (!BindSurface(ref control, d3d12, surface, generation, width, height, request))
                return false;
        }
        else if (generation != _composedGeneration)
        {
            // The owned handle, read before the editor raised its generation: acknowledged under the new one, not bound or closed again.
            _composedGeneration = generation;
            Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.PresentActiveMode),
                (int)(_composedChain != 0 ? PresentPolicy.ModeFor(request, _composedTearing) : PresentMode.EditorCopy));
            Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.PresentBoundGeneration), generation);
        }

        if (_composedChain == 0)
            return false; // this handle failed to bind (PresentFailures): the editor presents

        try
        {
            if (_composedSize != (width, height) && !ResizeComposed(width, height))
                throw new GpuException(Com.Unsupported, $"ResizeBuffers to {width}x{height}");
            CopyToBackBuffer(gpu, output, width, height);
            var (sync, flags) = PresentPolicy.PresentArgs(request, _composedTearing);
            var parameters = default(PresentParameters);
            var crumb = GpuNativeBreadcrumbs.EnterHot(NativeCallNames.Present1, sync);
            var hr = ((delegate* unmanaged<nint, uint, uint, PresentParameters*, int>)Com.Table(_composedChain)[IDXGISwapChain1Slot.Present1])(_composedChain, sync, flags, &parameters);
            crumb.Leave(hr);
            if (Com.IsDeviceLost(hr))
                Com.Check(hr, "IDXGISwapChain1::Present1 (composition)"); // the device-lost path of the worker takes it from here
            if (hr < 0)
                throw new GpuException(hr, "IDXGISwapChain1::Present1 (composition)");
            Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.PresentActiveMode), (int)PresentPolicy.ModeFor(request, _composedTearing));
            Interlocked.Increment(ref NextGenControl.Long(ref control, NextGenControl.PresentedFrames));
            return true;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            FailComposition(ref control, generation, ex.Message);
            return false;
        }
    }

    // A swap chain for the editor's new surface (the previous one and its handle released first). On failure the generation is reported
    // bound in PresentMode.EditorCopy, so the editor stops waiting and keeps presenting.
    private static bool BindSurface(ref ControlBlock control, Dx12Device d3d12, nint surface, int generation, int width, int height, PresentRequest request)
    {
        DisposePresent();
        (_composedGeneration, _composedSurface, _composedQueue) = (generation, surface, d3d12.Graphics);
        if (!_tearingProbed)
            (_tearingSupported, _tearingProbed) = (Dxgi.TearingSupported(), true);
        var display = NextGenControl.Display(ref control);
        var color = PresentPolicy.ColorFor(HdrSwapChains && (request & PresentRequest.Hdr) != 0, display.AdvancedColor, scRgbSupported: true, hdr10Supported: true);
        try
        {
            _composedChain = Dxgi.CreateSwapChainForCompositionSurfaceHandle(d3d12.Graphics.Pointer, surface, width, height, color.Format,
                PresentPolicy.SwapChainFlags(_tearingSupported), PresentPolicy.BufferCount);
            if (!Dxgi.SetColorSpace(_composedChain, color.ColorSpace) && color.ColorSpace != PresentPolicy.ColorSpaceSrgb)
                throw new GpuException(Com.Unsupported, "SetColorSpace1 " + color.ColorSpace);
            (_composedSize, _composedColor, _composedTearing) = ((width, height), color, _tearingSupported);
            Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.PresentColorSpace), color.ColorSpace);
            Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.PresentActiveMode), (int)PresentPolicy.ModeFor(request, _composedTearing));
            Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.PresentBoundGeneration), generation);
            return true;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            FailComposition(ref control, generation, ex.Message);
            return false;
        }
    }

    // The frame just drawn (the published output slot's top-left width x height, BGRA8) into the back buffer the next Present shows.
    private static void CopyToBackBuffer(GpuDevice gpu, GpuTexture output, int width, int height)
    {
        var back = Dxgi.BackBuffer(_composedChain, Dxgi.CurrentBackBuffer(_composedChain));
        try
        {
            var list = GpuFrame.List(gpu);
            GpuFrame.CopySource(gpu, output);
            list.Texture(back, Dx12Usage.Common, Dx12Usage.CopyDest);
            list.FlushBarriers();
            var to = new TextureCopyLocation { Resource = back, Type = TextureCopyLocation.TypeSubresourceIndex };
            var from = new TextureCopyLocation { Resource = output.Resource, Type = TextureCopyLocation.TypeSubresourceIndex };
            var box = new Box { Right = (uint)Math.Min(width, _composedSize.Width), Bottom = (uint)Math.Min(height, _composedSize.Height), Back = 1 };
            list.List.CopyTextureRegion(&to, 0, 0, 0, &from, &box);
            list.Texture(back, Dx12Usage.CopyDest, Dx12Usage.Common);
            Settle(gpu, output);
            _ = GpuFrame.Submit(gpu);
        }
        finally
        {
            Com.Release(ref back);
        }
    }

    // The buffers at a new frame size (no back-buffer reference is held between presents; the queue idles first: rare, a window resize).
    private static bool ResizeComposed(int width, int height)
    {
        if (_composedQueue is not { } queue || !queue.WaitIdle(2000))
            return false;
        if (Dxgi.ResizeBuffers(_composedChain, width, height, _composedColor.Format, PresentPolicy.SwapChainFlags(_composedTearing)) < 0)
            return false;
        _composedSize = (width, height);
        return true;
    }

    private static void FailComposition(ref ControlBlock control, int generation, string why)
    {
        AppLog.Write("Compositor worker: composition presentation fell back to the editor's (" + why + ")");
        ReleaseComposed();
        Interlocked.Increment(ref NextGenControl.Int(ref control, NextGenControl.PresentFailures));
        Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.PresentActiveMode), (int)PresentMode.EditorCopy);
        Volatile.Write(ref NextGenControl.Int(ref control, NextGenControl.PresentBoundGeneration), generation);
    }

    /// <summary>
    /// The next frame's output transform: a player frame takes its bound swap chain's (OutputTransforms.ForDisplay), a P010 export the
    /// project's ColorSpace (OutputTransforms.ForExport), everything else SDR.
    /// </summary>
    private static OutputTarget OutputTargetFor(CompositorSharedMemory shared, int slot) => OutputTarget.Sdr;

    /// <summary>
    /// After Frame 1 (Law 1): probes tearing, composition swap chains (opt-in: CompositionVariable) and the video motion estimator (light
    /// checks only: no swap chain or estimator is made here), masked by HANDPEG_NEXTGEN_OFF. The decode lanes publish their own bits.
    /// </summary>
    private static NextGenCapability ProbePresent(GpuDevice gpu)
    {
        if (gpu.D3D12 is not { } d3d12)
            return NextGenCapability.None;
        if (!_tearingProbed)
            (_tearingSupported, _tearingProbed) = (Dxgi.TearingSupported(), true);
        var found = _tearingSupported ? NextGenCapability.Tearing : NextGenCapability.None;
        if (CompositionAsked && FactoryMediaPresent())
            found |= NextGenCapability.CompositionSwapChain;
        found |= HardwareMotion.Probe(d3d12, 1920, 1080);
        return NextGenGates.Mask(found);
    }

    // IDXGIFactoryMedia (CreateSwapChainForCompositionSurfaceHandle) on this system.
    private static bool FactoryMediaPresent()
    {
        var factory = Dxgi12.CreateFactory();
        var media = factory == 0 ? 0 : Com.Query(factory, Dxgi.IidFactoryMedia);
        var found = media != 0;
        Com.Release(ref media);
        Com.Release(ref factory);
        return found;
    }

    /// <summary>Releases the swap chain and its surface handle (teardown, device loss, a withdrawn or replaced surface).</summary>
    private static void DisposePresent()
    {
        ReleaseComposed();
        if (_composedSurface != 0)
        {
            _ = CloseHandle(_composedSurface);
            _composedSurface = 0;
        }
    }

    // The swap chain goes once the queue that presents it is idle (bounded): queued presents still read its buffers.
    private static void ReleaseComposed()
    {
        if (_composedChain == 0)
            return;
        _ = _composedQueue?.WaitIdle(2000);
        Com.Release(ref _composedChain);
        (_composedSize, _composedTearing) = (default, false);
    }
}
