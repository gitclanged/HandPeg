using System.Globalization;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A2 polish goldens. d3d12-60a2-transient-rollback (task 8, F3): a fault injected through Dx12TransientHeap.DescribeFault at each
/// step of Describe (before any view, after the SRV, the UAV, the RTV) fails that Rent with the injected exception and leaves nothing
/// behind: the resource and every view taken are released (their slots are the allocator's next, as it hands out the last freed first),
/// the heap interval FirstFit took is free again and nothing is kept; a committed overflow likewise, with no overflow counted. With the
/// seam off, both paths work as before. A WARP device with the smallest transient heap (4 MB): 64 x 64 RGBA16F fits, 1024 x 1024 does not.
/// Pass 6.0A3 L2 regression guards in the same case (lines only on a failure, so the golden text stays the contract): an activation over
/// aliased memory waits (the discard's SyncBefore) for the last use of every returned texture it overlaps, one an earlier activation
/// finished included, and a compute list's legacy states carry no pixel-shader or render-target bit.
/// </summary>
public static class D3D12Polish60A2Tests
{
    private static readonly string[] Steps = ["before any view", "after the SRV", "after the UAV", "after the RTV"];

    public static IEnumerable<GraphResult> All()
    {
        yield return Case("d3d12-60a2-transient-rollback",
            "# Dx12TransientHeap rolls back a failed Rent (Pass 6.0A2 F3): a Describe fault injected at each step frees the views, the resource and the heap interval it took; a committed overflow likewise.",
            TransientRollback);
    }

    private sealed class InjectedFault() : Exception("injected Describe fault");

    private static string F(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static void TransientRollback(Action<bool, string> expect)
    {
        Dx12Device gpu;
        try
        {
            gpu = Dx12Device.Create(new Dx12DeviceOptions { ForceWarp = true, AllowWarp = true, TransientHeapBytes = 4L << 20, PipelineCacheFolder = "" });
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            expect(false, "a D3D12 WARP device: " + ex.Message);
            return;
        }

        using (gpu)
        {
            var heap = gpu.Transient;
            heap.BeginFrame();
            expect(heap.DescribeFault is null && heap.Capacity == 4UL << 20 && heap.FreeBytes == heap.Capacity && heap.PlacedCount == 0,
                "a WARP device's 4 MB transient heap, all free, nothing placed, the fault seam off (null)");
            try
            {
                for (var step = 0; step < Steps.Length; step++)
                    Fault(expect, gpu, heap, step, committed: false);
                Fault(expect, gpu, heap, 2, committed: true);
            }
            finally
            {
                heap.DescribeFault = null;
            }

            var placed = heap.Rent(64, 64);
            expect(!placed.IsCommitted && placed.Offset == 0 && placed.ViewsHeld == 3 && placed.Resource != 0 && heap.PlacedCount == 1 && heap.FreeBytes == heap.Capacity - placed.Size,
                "with the seam off, a placed Rent lands at offset 0 with its three views (the faults left the free list whole)");
            var overflow = heap.Rent(1024, 1024);
            expect(overflow.IsCommitted && overflow.ViewsHeld == 3 && overflow.Resource != 0 && heap.CommittedCount == 1 && heap.Overflows == 1,
                "with the seam off, a frame that does not fit gets its committed texture, kept and counted once");
        }

        LegacyComputeStates(expect);
        AliasingWaits(expect);
        PortedDiscard(expect);
    }

    // A ported draw opens its render pass with DISCARD only when it overwrites the whole target: never blended, never scissored.
    private static void PortedDiscard(Action<bool, string> expect)
    {
        Guard(expect, Dx12Passes.BeginAccess(true, Dx12Passes.Blend.None, (0, 0, 64, 32), 64, 32) == D3D12.RenderPassBeginDiscard,
            "6.0A3 L2: an unblended draw over the whole target discards its old contents");
        Guard(expect, Dx12Passes.BeginAccess(true, Dx12Passes.Blend.None, (0, 0, 32, 32), 64, 32) == D3D12.RenderPassBeginPreserve
                      && Dx12Passes.BeginAccess(true, Dx12Passes.Blend.None, (8, 0, 64, 32), 64, 32) == D3D12.RenderPassBeginPreserve,
            "6.0A3 L2: a scissored draw preserves the target outside its rectangle (a tile-based GPU would load garbage there)");
        Guard(expect, Dx12Passes.BeginAccess(true, Dx12Passes.Blend.Over, (0, 0, 64, 32), 64, 32) == D3D12.RenderPassBeginPreserve
                      && Dx12Passes.BeginAccess(false, Dx12Passes.Blend.None, (0, 0, 64, 32), 64, 32) == D3D12.RenderPassBeginPreserve,
            "6.0A3 L2: a blended draw, or one not told to discard, preserves the target");
    }

    // A failure line only (the passing golden text is unchanged).
    private static void Guard(Action<bool, string> expect, bool holds, string what)
    {
        if (!holds)
            expect(false, what);
    }

    // Legacy barriers on a compute list: PIXEL_SHADER_RESOURCE and RENDER_TARGET are rejected there, so shader reads map to NON_PIXEL.
    private static void LegacyComputeStates(Action<bool, string> expect)
    {
        foreach (var usage in new[] { Dx12Usage.ShaderResource, Dx12Usage.SharedRead, Dx12Usage.UnorderedAccess, Dx12Usage.CopySource, Dx12Usage.Common })
        {
            var state = Dx12CommandList.LegacyStateOn(D3D12.CommandListCompute, usage);
            Guard(expect, (state & (D3D12.StatePixelShaderResource | D3D12.StateRenderTarget)) == 0,
                F($"6.0A3 L2: a compute list's legacy {usage} state carries no pixel-shader or render-target bit (0x{state:X})"));
        }

        Guard(expect, Dx12CommandList.LegacyStateOn(D3D12.CommandListCompute, Dx12Usage.ShaderResource) == D3D12.StateNonPixelShaderResource
                      && Dx12CommandList.LegacyStateOn(D3D12.CommandListDirect, Dx12Usage.ShaderResource) == D3D12.StateAllShaderResource,
            "6.0A3 L2: a shader read is NON_PIXEL_SHADER_RESOURCE on a compute list, both shader stages on a direct list");
    }

    // A (256 x 128, 256 KB) is returned after shader reads; B (64 x 64) is placed over A's start and activated, finishing A; D (64 x 64) is
    // placed next to B, over A only. Both discards must wait for A's shader reads: D's too, though B's activation already finished A.
    private static void AliasingWaits(Action<bool, string> expect)
    {
        Dx12Device gpu;
        try
        {
            gpu = Dx12Device.Create(new Dx12DeviceOptions { ForceWarp = true, AllowWarp = true, TransientHeapBytes = 4L << 20, PipelineCacheFolder = "" });
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            expect(false, "6.0A3 L2: a D3D12 WARP device for the aliasing check: " + ex.Message);
            return;
        }

        using (gpu)
        {
            if (!gpu.Capabilities.EnhancedBarriers)
                return;
            var heap = gpu.Transient;
            heap.BeginFrame();
            using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "golden aliasing");
            list.Begin();
            var shading = Dx12Usages.Enhanced(Dx12Usage.ShaderResource).Sync;
            var a = heap.Rent(256, 128);
            heap.Activate(list, a, Dx12Usage.UnorderedAccess);
            Dx12TransientHeap.Use(list, a, Dx12Usage.ShaderResource);
            list.FlushBarriers();
            heap.Return(a, Dx12Usage.ShaderResource);

            var b = heap.Rent(64, 64);
            heap.Activate(list, b, Dx12Usage.RenderTarget);
            var pending = list.PendingTextureBarriers;
            Guard(expect, b.Offset == a.Offset && b.Offset + b.Size < a.Offset + a.Size, F($"6.0A3 L2: B lands over A's start (A {a.Offset}+{a.Size}, B {b.Offset}+{b.Size})"));
            Guard(expect, pending.Length == 2 && pending[0].Resource == a.Resource && pending[0].AccessAfter == D3D12.AccessNoAccess && pending[0].SyncBefore == shading,
                "6.0A3 L2: B's activation finishes A (its shader reads, then NO_ACCESS)");
            Guard(expect, pending.Length == 2 && pending[1].Resource == b.Resource && pending[1].SyncBefore == shading && pending[1].AccessBefore == D3D12.AccessNoAccess
                          && pending[1].LayoutBefore == D3D12.LayoutUndefined && pending[1].Flags == D3D12.TextureBarrierFlagDiscard,
                F($"6.0A3 L2: B's discard waits for A's shader reads (SyncBefore 0x{(pending.Length == 2 ? pending[1].SyncBefore : 0):X}, not NONE)"));
            list.FlushBarriers();

            var d = heap.Rent(64, 64);
            heap.Activate(list, d, Dx12Usage.UnorderedAccess);
            pending = list.PendingTextureBarriers;
            Guard(expect, d.Offset >= b.Offset + b.Size && d.Offset + d.Size <= a.Offset + a.Size, F($"6.0A3 L2: D lands over A only (A {a.Offset}+{a.Size}, B {b.Offset}+{b.Size}, D {d.Offset}+{d.Size})"));
            Guard(expect, pending.Length == 1 && pending[0].Resource == d.Resource && pending[0].SyncBefore == shading && pending[0].Flags == D3D12.TextureBarrierFlagDiscard,
                F($"6.0A3 L2: D's discard waits for A's shader reads though B's activation finished A (SyncBefore 0x{(pending.Length == 1 ? pending[0].SyncBefore : 0):X})"));
            var done = list.Submit();
            Guard(expect, gpu.Graphics.Fence.Wait(done, 5000), "6.0A3 L2: the aliasing list finished");
        }
    }

    // One Rent with a fault injected at `step` of Describe: placed (64 x 64 fits the 4 MB heap) or committed (1024 x 1024 RGBA16F is 8 MB).
    // Four lines whatever happens, so a regression reads as NOT lines rather than missing ones.
    private static void Fault(Action<bool, string> expect, Dx12Device gpu, Dx12TransientHeap heap, int step, bool committed)
    {
        var what = (committed ? "committed (the frame does not fit)" : "placed") + ", fault " + Steps[step];
        var descriptors = gpu.Descriptors;
        var peek = descriptors.AllocatePersistent();
        descriptors.FreePersistent(peek);
        var (placedBefore, committedBefore, overflowsBefore) = (heap.PlacedCount, heap.CommittedCount, heap.Overflows);
        (Dx12TransientTexture Texture, int Views, uint Srv, uint Uav, CpuDescriptor Rtv)? seen = null;
        heap.DescribeFault = (texture, at) =>
        {
            if (at != step)
                return;
            seen = (texture, texture.ViewsHeld, texture.Srv, texture.Uav, texture.Rtv);
            throw new InjectedFault();
        };

        var thrown = false;
        try
        {
            var size = committed ? 1024 : 64;
            heap.Rent(size, size);
        }
        catch (InjectedFault)
        {
            thrown = true;
        }
        finally
        {
            heap.DescribeFault = null;
        }

        var fired = seen.HasValue;
        var fault = seen.GetValueOrDefault();
        expect(thrown && fired && fault.Views == step, F($"{what}: Rent rethrows it, {step} of 3 views taken"));
        expect(fired && fault.Texture.Resource == 0 && fault.Texture.ViewsHeld == 0, what + ": the resource and every view taken are released");
        expect(committed ? heap.CommittedCount == committedBefore && heap.Overflows == overflowsBefore : heap.FreeBytes == heap.Capacity && heap.PlacedCount == placedBefore,
            what + (committed ? ": nothing kept, no overflow counted" : ": the heap interval is free again, nothing kept"));
        expect(fired && SlotsBack(descriptors, fault.Views, fault.Srv, fault.Uav, fault.Rtv, peek),
            what + (step == 0 ? ": no view slot was taken" : ": the view slots taken are handed out again first"));
    }

    // The slots Release gave back are the allocator's next: the UAV's then the SRV's, and the RTV; with none taken, the slot peeked before
    // the Rent. Every slot taken here is freed again.
    private static bool SlotsBack(Dx12DescriptorHeaps descriptors, int views, uint srv, uint uav, CpuDescriptor rtv, uint peek)
    {
        uint[] expected = views switch { 0 => [peek], 1 => [srv], _ => [uav, srv] };
        var got = new uint[expected.Length];
        for (var i = 0; i < got.Length; i++)
            got[i] = descriptors.AllocatePersistent();
        var back = got.AsSpan().SequenceEqual(expected);
        if (views == 3)
        {
            var next = descriptors.AllocateRtv();
            back &= next.Ptr == rtv.Ptr;
            descriptors.FreeRtv(next);
        }

        for (var i = got.Length - 1; i >= 0; i--)
            descriptors.FreePersistent(got[i]);
        return back;
    }
}
