using System.IO;
using System.Runtime.InteropServices;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A3 wave-0 contracts the lanes build on (the pure Direct3D 12 cutover): the contract files name no D3D11 type, keyed mutex,
/// ID3D10Multithread lock or SM 5.0 blob, and leave the retiring backend to Native\D3D11.cs's hooks; GpuDevice, GpuTexture and TexturePool
/// on a D3D12 device (bindless views, fence-deferred release, readback buffers); ShaderLibrary as DXIL only; the output ring's slot
/// handshake (OutputSlotGate) in free control space; and the NT-handle output texture and shared output fence opened by the editor's
/// presentation device (GpuPresenter) on a second device. Every line says what it proved.
/// </summary>
public static class ContractSeam60A3Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return Case("contract-60a3-pure-sources", "# The six contract files name no D3D11 API, keyed mutex, ID3D10Multithread or .cso; GpuDevice, GpuTexture and ShaderLibrary keep no hook for the retired backend.", PureSources);
        yield return Case("contract-60a3-device-textures", "# GpuDevice on D3D12: bindless SRV/UAV and RTV per GpuTextureUse, a pool keyed by size, format and use, release deferred past the graphics fence.", DeviceTextures);
        yield return Case("contract-60a3-dxil-library", "# ShaderLibrary on a D3D12 device: every VS/PS/CS DXIL entry, bytecode per device, no compiled-object indexer.", DxilShaders);
        yield return Case("contract-60a3-output-slot-gate", "# Output slots claimed by worker and reader (Dekker): never the newest or a held slot, abandons and detours counted, readbacks never shown.", OutputSlots);
        yield return Case("contract-60a3-output-sharing", "# A shared output texture and fence opened by name on the presentation device; its queue waits for the slot's content sequence.", OutputSharing);
    }

    private static readonly string[] ContractFiles =
    [
        Path.Combine("Compositor", "GpuDevice.cs"),
        Path.Combine("Compositor", "ShaderLibrary.cs"),
        Path.Combine("Services", "CompositorSharedMemory.cs"),
        Path.Combine("Services", "GpuPreviewEngine.cs"),
        Path.Combine("Controls", "VideoSurface.cs"),
        Path.Combine("Compositor", "Native", "ComSlots.cs"),
    ];

    // ----- contract-60a3-pure-sources -----

    private static void PureSources(Action<bool, string> expect)
    {
        var tokens = new List<string>();
        var legacy = new List<string>();
        foreach (var relative in ContractFiles)
        {
            var file = Path.Combine(SourceProbe.Root, "src", relative);
            tokens.AddRange(D3D11Retirement60A2Tests.References(file).Select(r => $"{relative}:{r.Line} {r.Token}"));
            legacy.AddRange(D3D11Retirement60A2Tests.CodeLines(File.ReadAllText(file))
                .Where(line => line.Code.Contains("ID3D10Multithread", StringComparison.Ordinal) || line.Code.Contains("AcquireSync", StringComparison.Ordinal)
                    || line.Code.Contains("IDXGIKeyedMutex", StringComparison.Ordinal) || line.Code.Contains(".cso", StringComparison.Ordinal)
                    || line.Code.Contains("HandPegApp.Shaders.", StringComparison.Ordinal))
                .Select(line => $"{relative}:{line.Line}"));
        }

        expect(tokens.Count == 0, "no code line of the six contract files names a D3D11 API (D3D11*, ID3D11*, ID3D10*, d3d11.dll)" + (tokens.Count == 0 ? "" : ": " + string.Join(", ", tokens.Take(8))));
        expect(legacy.Count == 0, "none takes a keyed mutex, an ID3D10Multithread lock or a legacy SM 5.0 blob (.cso)" + (legacy.Count == 0 ? "" : ": " + string.Join(", ", legacy.Take(8))));

        // Pass 6.0A3 cutover: the retired backend's file is gone, and with it every hook GpuDevice, GpuTexture and ShaderLibrary had for it.
        var device = SourceProbe.Src("Compositor", "GpuDevice.cs");
        var hooks = new[] { "CreateLegacy", "LegacyBackend", "LegacyDevicePointer", "LegacyRemovedReason", "LegacyTexture", "LegacyTrim", "DisposeLegacy", "LegacyResource" };
        expect(!File.Exists(Path.Combine(SourceProbe.Root, "src", "Compositor", "Native", "D3D11.cs")) && !device.Contains("partial ", StringComparison.Ordinal)
               && hooks.All(hook => !device.Contains(hook, StringComparison.Ordinal)),
            "GpuDevice and GpuTexture are pure Direct3D 12: the retired backend's file and every hook for it are gone");
        var library = SourceProbe.Src("Compositor", "ShaderLibrary.cs");
        expect(library.Contains("DxilLibrary.Get(", StringComparison.Ordinal) && !library.Contains("LoadLegacy", StringComparison.Ordinal) && !library.Contains("partial ", StringComparison.Ordinal),
            "ShaderLibrary reads DXIL through DxilLibrary only (no compiled-object hook)");
        var slots = SourceProbe.Src("Compositor", "Native", "ComSlots.cs");
        expect(slots.Contains("class ID3D12FenceSlot", StringComparison.Ordinal) && slots.Contains("class ID3D12CommandQueueSlot", StringComparison.Ordinal)
               && slots.Contains("class IDXGISwapChain3Slot", StringComparison.Ordinal) && ComSlotChecks.Verified == 1,
            "ComSlots keeps the D3D12 fence, queue and flip-model swap chain tables, still checked against the headers at compile time");
    }

    // ----- contract-60a3-device-textures -----

    private static void DeviceTextures(Action<bool, string> expect)
    {
        using var gpu = GpuDevice.CreateD3D12(-1, 0, allowWarp: true, pipelineCacheFolder: "");
        var d3d12 = gpu.D3D12!;
        expect(gpu.Backend == GpuRenderBackend.D3D12 && gpu.DevicePointer == d3d12.DevicePointer && gpu.AdapterLuid == d3d12.AdapterLuid,
            "a D3D12 GpuDevice reports D3D12, its ID3D12Device and its adapter");

        using (var sampled = gpu.CreateTexture(64, 32, Dxgi12Format.R16G16B16A16Float, renderTarget: false))
        using (var target = gpu.CreateTexture(64, 32, Dxgi12Format.R16G16B16A16Float, renderTarget: true))
        using (var storage = gpu.CreateTexture(64, 32, Dxgi12Format.R16G16B16A16Float, GpuTextureUse.RenderTarget | GpuTextureUse.UnorderedAccess, "contract uav"))
        {
            expect(sampled.Dx12 is not null && sampled.SrvIndex != uint.MaxValue && sampled.UavIndex == uint.MaxValue && sampled.RtvHandle.Ptr == 0
                   && sampled.Views == GpuTextureUse.Sampled && sampled.Width == 64 && sampled.Height == 32,
                "a sampled texture has a bindless SRV only");
            expect(target.SrvIndex != uint.MaxValue && target.RtvHandle.Ptr != 0 && target.UavIndex == uint.MaxValue && target.Views == GpuTextureUse.RenderTarget,
                "a render target adds an RTV");
            expect(storage.SrvIndex != uint.MaxValue && storage.RtvHandle.Ptr != 0 && storage.UavIndex != uint.MaxValue && storage.Resource != 0,
                "RenderTarget | UnorderedAccess adds a bindless UAV");
        }

        using (var nv12 = gpu.CreateTexture(64, 32, Dxgi12Format.Nv12, GpuTextureUse.Sampled))
            expect(nv12.SrvIndex != uint.MaxValue && nv12.ChromaSrvIndex != uint.MaxValue, "an NV12 texture has a luma and a chroma SRV");

        var pool = gpu.Textures;
        var first = pool.Rent(48, 48);
        var compute = pool.Rent(48, 48, Dxgi12Format.R16G16B16A16Float, GpuTextureUse.RenderTarget | GpuTextureUse.UnorderedAccess);
        expect(first != compute && first.Rented && compute.UavIndex != uint.MaxValue && first.UavIndex == uint.MaxValue,
            "the pool keys textures by use as well as size and format (a compute rental gets its UAV, a draw rental keeps compression)");
        pool.Return(first);
        var again = pool.Rent(48, 48);
        expect(ReferenceEquals(again, first), "a returned texture is rented again for the same size, format and use");
        pool.EndFrame();

        // A signal the GPU cannot pass yet holds released textures; once it passes, the next collection frees them.
        d3d12.Graphics.Signal();
        var held = d3d12.Graphics.Fence.LastSignaled;
        var released = pool.ReleaseFree();
        expect(released > 0 && pool.FreeCount == 0, "ReleaseFree empties the free list and reports the bytes");
        _ = d3d12.WaitIdle(2000);
        pool.EndFrame();
        expect(pool.RetiredCount == 0 && d3d12.Graphics.Fence.Completed >= held,
            "released textures are freed once the graphics queue passes the value it had signalled at release (none read after free)");

        var readback = gpu.CreateReadbackBuffer(4096, "contract readback");
        expect(readback != 0, "CreateReadbackBuffer makes a READBACK-heap buffer (the D3D12 staging)");
        Com.Release(ref readback);
        expect(gpu.Trim() == (gpu.UnifiedMemory && !gpu.IsWarp), "Trim gives back the driver's kept allocations on unified memory (no IDXGIDevice3 on D3D12) and is false on a discrete card or WARP");
    }

    // ----- contract-60a3-dxil-library -----

    private static void DxilShaders(Action<bool, string> expect)
    {
        using var gpu = GpuDevice.CreateD3D12(-1, 0, allowWarp: true, pipelineCacheFolder: "");
        using var library = new ShaderLibrary(gpu);
        var embedded = typeof(GpuDevice).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("HandPegApp.Dxil.", StringComparison.Ordinal) && name.EndsWith(".dxil", StringComparison.Ordinal) && !name.EndsWith(".fp32.dxil", StringComparison.Ordinal))
            .Select(name => name["HandPegApp.Dxil.".Length..^".dxil".Length]).Where(ShaderLibrary.IsStageEntry).ToHashSet(StringComparer.Ordinal);
        expect(embedded.Count > 0 && library.Count == embedded.Count && library.Entries.All(embedded.Contains),
            "the library lists every embedded VS/PS/CS DXIL entry and nothing else");
        var bad = library.Entries.Where(entry => (ulong)library.Bytecode(entry).Length < 4).ToList();
        expect(bad.Count == 0 && library.Native16Bit == gpu.D3D12!.Capabilities.Native16BitShaderOps,
            "each entry's bytecode is read in place, as the device's 16-bit or FP32 variant" + (bad.Count == 0 ? "" : ": " + string.Join(", ", bad.Take(6))));
        var first = library.Entries.First();
        expect(library.Has(first) && !library.Has("PSNotAShader"), "Has answers from the DXIL the build embeds");
        expect(typeof(ShaderLibrary).GetProperties().All(property => property.GetIndexParameters().Length == 0) && library.Bytecode(first).Length > 0,
            "a D3D12 device has no compiled shader objects: no indexer, only Bytecode");
    }

    // ----- contract-60a3-output-slot-gate -----

    private static void OutputSlots(Action<bool, string> expect)
    {
        var at = (string field) => (int)Marshal.OffsetOf<ControlBlock>(field);
        var fields = new[] { (nameof(ControlBlock.OutputReadSlot), 4), (nameof(ControlBlock.OutputFenceValue), 8), (nameof(ControlBlock.OutputReadSequence), 8),
            (nameof(ControlBlock.OutputWriteSlot), 4), (nameof(ControlBlock.OutputReadAbandons), 4), (nameof(ControlBlock.OutputWriteDetours), 4) };
        var placed = fields.Select(f => (At: at(f.Item1), Size: f.Item2)).OrderBy(f => f.At).ToList();
        var packed = placed.Zip(placed.Skip(1)).All(pair => pair.First.At + pair.First.Size <= pair.Second.At) && placed.All(f => f.At % f.Size == 0);
        expect(placed[0].At >= at(nameof(ControlBlock.OutputSyncKind)) + 4 && placed[^1].At + placed[^1].Size <= at(nameof(ControlBlock.Message)) && packed
               && Marshal.SizeOf<ControlBlock>() == CompositorProtocol.ControlBytes && CompositorProtocol.Version == 9,
            "the claims and fence value sit in free control space after OutputSyncKind, aligned, overlapping nothing; the block and protocol are unchanged");

        var control = new ControlBlock();
        var first = OutputSlotGate.ClaimWrite(ref control);
        expect(first is >= 0 and < CompositorProtocol.OutputRing && control.OutputWriteSlot == first + 1 && !OutputSlotGate.TryClaimRead(ref control, out _, out _),
            "before anything is presented the worker claims a slot and a reader gets none");

        OutputSlotGate.PublishWritten(ref control, first, 640, 360, 1, readback: false, sequence: 5);
        (control.PresentedIndex, control.PresentedSequence) = (first, 5);
        expect(control.OutputWriteSlot == 0 && control.OutputFenceValue == 5 && control.OutputContentSequence(first) == 5 && control.OutputContentWritten(first) == (640, 360),
            "publishing releases the worker's claim and records the slot's sequence as the newest fence value");

        var read = OutputSlotGate.TryClaimRead(ref control, out var readSlot, out var waitFor);
        expect(read && readSlot == first && waitFor == 5 && control.OutputReadSlot == first + 1 && control.OutputReadSequence == 5,
            "a reader claims the newest presented slot and waits for its content sequence on the output fence");

        var second = OutputSlotGate.ClaimWrite(ref control);
        expect(second != first && control.OutputWriteSlot == second + 1, "the worker never draws into the newest slot nor the one a reader holds");
        OutputSlotGate.PublishWritten(ref control, second, 640, 360, 1, readback: false, sequence: 6);
        (control.PresentedIndex, control.PresentedSequence) = (second, 6);
        var third = OutputSlotGate.ClaimWrite(ref control);
        expect(third != first && third != second, "with three slots the worker always has a free one (newest and held excluded)");

        // The reader releases; the worker draws into the slot a reader is about to claim: the reader gives up and counts it.
        OutputSlotGate.ReleaseRead(ref control);
        OutputSlotGate.AbandonWrite(ref control);
        Interlocked.Exchange(ref control.OutputWriteSlot, second + 1);
        var lost = !OutputSlotGate.TryClaimRead(ref control, out _, out _);
        expect(lost && control.OutputReadSlot == 0 && control.OutputReadAbandons == 1, "a reader never copies a slot being drawn: it drops its claim and counts the abandon");
        OutputSlotGate.AbandonWrite(ref control);

        // A reader holding the slot the worker picks makes the worker detour to the third slot.
        Interlocked.Exchange(ref control.OutputReadSlot, third + 1);
        var detour = OutputSlotGate.ClaimWrite(ref control);
        expect(detour != third && detour != second && control.OutputWriteSlot == detour + 1, "a claimed slot is passed over for the remaining free one");
        OutputSlotGate.ReleaseRead(ref control);
        OutputSlotGate.AbandonWrite(ref control);

        // A readback frame (capture, thumbnail, scopes) in the newest slot is never shown.
        OutputSlotGate.PublishWritten(ref control, second, 640, 360, 1, readback: true, sequence: 7);
        expect(!OutputSlotGate.TryClaimRead(ref control, out _, out _) && control.OutputReadSlot == 0, "a slot redrawn as a readback is not claimed for presentation");

        var block = new ControlBlock { RenderBackend = (int)GpuRenderBackend.D3D12, OutputSyncKind = (int)GpuOutputSync.Fence, OutputGeneration = 1, OutputWidth = 640, OutputHeight = 360 };
        var keyed = block;
        keyed.OutputSyncKind = (int)GpuOutputSync.KeyedMutex;
        expect(GpuPreviewEngine.Presents(block) && !GpuPreviewEngine.Presents(keyed) && GpuPreviewEngine.OutputSync == GpuOutputSync.Fence,
            "the editor presents a D3D12 worker's fence-synchronized ring and refuses a keyed-mutex one");
    }

    // ----- contract-60a3-output-sharing -----

    private static void OutputSharing(Action<bool, string> expect)
    {
        using var gpu = GpuDevice.CreateD3D12(-1, 0, allowWarp: true, pipelineCacheFolder: "");
        var d3d12 = gpu.D3D12!;
        var baseName = $"HandPegContract60A3.{Environment.ProcessId}.{Environment.TickCount64}";
        using var shared = gpu.CreateSharedTexture(64, 32, Dxgi12Format.B8G8R8A8Unorm, CompositorProtocol.OutputTexture(baseName, 1, 0));
        expect(shared.SharedHandle != 0 && shared.RtvHandle.Ptr != 0, "the worker's output slot is a shared-heap render target with an NT handle");

        using var fence = Dx12Fence.Create(d3d12.Device, shared: true);
        var name = fence.Share(d3d12.Device, CompositorProtocol.OutputFence(baseName, 1));
        try
        {
            fence.SignalFromCpu(7);
            using var presenter = GpuPresenter.Create(gpu.AdapterLuid, allowWarp: true);
            expect(presenter.AdapterLuid == gpu.AdapterLuid && presenter.Queue != 0, "the presentation device is made on the worker's adapter with its own DIRECT queue");

            var opened = presenter.OpenOutputTexture(CompositorProtocol.OutputTexture(baseName, 1, 0));
            expect(opened != 0 && presenter.OpenOutputTexture(CompositorProtocol.OutputTexture(baseName, 2, 0)) == 0,
                "it opens the slot by its NT-handle name (and finds no slot of another generation)");
            Com.Release(ref opened);

            using var output = presenter.OpenOutputFence(CompositorProtocol.OutputFence(baseName, 1));
            expect(output is not null && output.Completed >= 7, "it opens the generation's shared output fence and sees the worker's value");
            presenter.WaitForOutput(output!, 7);
            var done = presenter.Signal();
            expect(presenter.Fence.Wait(done, 5000), "its queue waits for the slot's content sequence before the work after it (no keyed mutex)");
            presenter.CheckAlive();
        }
        finally
        {
            HandPegApp.Native.Kernel32.CloseHandle(name);
        }
    }
}
