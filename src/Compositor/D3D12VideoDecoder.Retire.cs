using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

/// <summary>
/// Deferred retirement (Pass 6.0A5 0x119 fix): a decoder whose last decode, or last picture copy out of its DPB, does not finish within
/// Dispose's wait never releases its decoder, heap, reference-only DPB, conversion output, handoff array, allocators, list or bitstreams under
/// the GPU. They are retired with references of their own to the two fences that guard them (the decode queue's, the copy queue's: either may
/// go before the bundle does) and released once both have passed, or the device is removed (UINT64_MAX), swept whenever a decoder is made or
/// disposed. Seek, reconfigure, cancel and stuck-wait paths never release early either: Flush and Configure wait (WaitIdle) before they forget
/// or release, Submit waits for an allocator's last decode before its Reset, and a wait that times out throws device hung (the worker
/// restarts) with nothing released.
/// </summary>
internal sealed unsafe partial class D3D12VideoDecoder
{
    private sealed class RetiredObjects(nint decodeFence, ulong decodeValue, nint copyFence, ulong copyValue, nint[] objects)
    {
        public nint DecodeFence = decodeFence, CopyFence = copyFence;
        public readonly ulong DecodeValue = decodeValue, CopyValue = copyValue;
        public readonly nint[] Objects = objects;
    }

    private static readonly List<RetiredObjects> Retirement = [];
    private static readonly Lock RetirementGate = new();

    /// <summary>Retired bundles still waiting for their fences (goldens, diagnostics).</summary>
    internal static int RetiredBundles
    {
        get
        {
            lock (RetirementGate)
                return Retirement.Count;
        }
    }

    // Moves every object this decoder holds to the retirement, guarded by its last decode and last picture copy; the decoder holds none after.
    private void RetireAll()
    {
        var objects = new List<nint>();
        void Take(ref nint instance)
        {
            if (instance != 0)
                objects.Add(instance);
            instance = 0;
        }

        Take(ref _list1);
        Take(ref _dpb);
        Take(ref _out);
        Take(ref _heap);
        Take(ref _decoder);
        Take(ref _handoffDpb);
        for (var i = 0; i < Allocators; i++)
        {
            Take(ref _bitstreams[i]);
            _bitstreamData[i] = null;
            _bitstreamSize[i] = 0;
            Take(ref _allocators[i]);
        }

        Take(ref _list);
        Take(ref _video);
        _handoff.Clear();
        _handoffOut = 0;
        _handoffDecoded = 0;
        _codedWidth = _codedHeight = _slots = 0;
        var (decodeValue, copyFence, copyValue) = (_lastSubmitted, _copyFence, _copyValue);
        (_lastSubmitted, _copyFence, _copyValue) = (0, null, 0);
        if (objects.Count == 0)
            return;
        var decode = _queue.Fence.Pointer;
        var copy = copyFence?.Pointer ?? 0;
        Com.AddRef(decode);
        Com.AddRef(copy);
        lock (RetirementGate)
            Retirement.Add(new RetiredObjects(decode, decodeValue, copy, copyValue, [.. objects]));
    }

    /// <summary>Releases every retired bundle whose fences have passed (or whose device is removed); returns how many went.</summary>
    internal static int SweepRetired()
    {
        List<RetiredObjects>? done = null;
        lock (RetirementGate)
        {
            for (var i = Retirement.Count - 1; i >= 0; i--)
            {
                var bundle = Retirement[i];
                if (!Passed(bundle.DecodeFence, bundle.DecodeValue) || !Passed(bundle.CopyFence, bundle.CopyValue))
                    continue;
                (done ??= []).Add(bundle);
                Retirement.RemoveAt(i);
            }
        }

        if (done is null)
            return 0;
        foreach (var bundle in done)
        {
            for (var i = 0; i < bundle.Objects.Length; i++)
                Com.Release(ref bundle.Objects[i]);
            Com.Release(ref bundle.DecodeFence);
            Com.Release(ref bundle.CopyFence);
        }

        GpuNativeBreadcrumbs.Mark("D3D12Video", $"{done.Count} retired decoder bundle(s) released after their fences passed");
        return done.Count;
    }

    // GetCompletedValue on the bundle's own fence reference: UINT64_MAX after a device removal passes too (the device's objects go with it).
    private static bool Passed(nint fence, ulong value) =>
        fence == 0 || value == 0 || ((delegate* unmanaged<nint, ulong>)Com.Table(fence)[ID3D12FenceSlot.GetCompletedValue])(fence) >= value;
}
