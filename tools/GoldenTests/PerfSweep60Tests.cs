using HandPegApp;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Dxr;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// The 6.0 GPU performance sweep: a steady frame allocates nothing on the render thread (render and submit), standard compute pipelines
/// are looked up without building or locking a key, the DXR shader table sits in GPU_UPLOAD within the ReBAR budget, readback ring copies
/// wake the worker loop through the graphics fence, and the smaller hot-path trims (one-shot readback copies, the transient heap's sizing
/// off its reuse path, the Live Encoded Preview decoder's kept output sample).
/// </summary>
public static class PerfSweep60Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("perf-60-frame-allocations", "# A steady frame on a real renderer (6.0 perf sweep): two layers, raw and letterboxed, render and submit with no managed allocation on the render thread.", FrameAllocations);
        yield return GoldenKit.Case("perf-60-pipeline-keys", "# Standard compute pipelines (6.0 perf sweep): looked up by entry with no key built per dispatch and no lock taken, the same state as the library key's, no dispatch site building it.", PipelineKeys);
        yield return GoldenKit.Case("perf-60-dxr-table", "# DXR shader table (6.0 perf sweep): in GPU_UPLOAD through the budgeted helper (UPLOAD fallback), its budget returned on dispose.", DxrTable);
        yield return GoldenKit.Case("perf-60-readback-wake", "# Readback ring wake (6.0 perf sweep): the graphics fence sets the loop's event as the oldest ring copy lands, armed once per fence value; the 1 ms poll only when unarmed or deferred.", ReadbackWake);
        yield return GoldenKit.Case("perf-60-hot-trims", "# Hot-path trims (6.0 perf sweep): queue failure texts made once, one-shot readback copies, transient sizing off the reuse path, the loopback decoder's kept sample, no paused-frame closures.", HotTrims);
    }

    // A WARP device whose pipeline library lives in a temporary folder (never the user's shader cache).
    private static Dx12Device Warp() => Dx12Device.Create(new Dx12DeviceOptions
    {
        ForceWarp = true, AllowWarp = true,
        PipelineCacheFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HandPeg.Golden.Perf60", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
    });

    // ----- perf-60-frame-allocations -----

    private static void FrameAllocations(Action<bool, string> expect)
    {
        const int W = 256, H = 144;
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HandPeg.GoldenTests.P60." + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(folder);
        try
        {
            var path = System.IO.Path.Combine(folder, "p60.bin");
            System.IO.File.WriteAllBytes(path, new byte[16]);
            using var gpu = GpuDevice.Create(-1);
            using var shaders = new ShaderLibrary(gpu);
            using var shared = CompositorSharedMemory.Create("HandPeg.GoldenTests.P60." + Guid.NewGuid().ToString("N"));
            using var decoders = new DecoderPool(gpu, shared);
            using var resources = new ResourceCache(gpu, shared);
            using var renderer = new SceneRenderer(gpu, shaders, decoders, resources);
            using var output = gpu.CreateTexture(W, H, DxgiFormat.R16G16B16A16Float, renderTarget: true);

            // Source 1 with its frame at 1 s cached, as CachedFrameCommon60A4Tests sets it up.
            ref var entry = ref shared.Source(1);
            (entry.Kind, entry.StreamIndex, entry.IFrameCount, entry.PathHash) = ((int)GpuSourceKind.Media, 0, 0, CompositorSharedMemory.PathHash(path));
            CompositorSharedMemory.WriteString(entry.Path, path);
            Volatile.Write(ref entry.Generation, 1);
            Interlocked.Increment(ref shared.Control.SourcesVersion);
            decoders.SyncSources();
            decoders.StampsBackForTests(10_000);
            var frame = decoders.Cache.Rent(64, 64, tenBit: false, software: true);
            (frame.Source, frame.Time, frame.Until, frame.Closed) = (decoders.SerialOf(1), 1.0, 1.0 + 1 / 30.0, true);
            decoders.Cache.Insert(frame);

            // A full-frame layer and a smaller translucent one over it (PSComposite or the sparse over).
            var layers = new GpuLayerDescriptor[2];
            for (var l = 0; l < layers.Length; l++)
            {
                ref var layer = ref layers[l];
                layer.SourceKind = (int)GpuSourceKind.Media;
                (layer.SourceId, layer.MediaSeconds, layer.ClipKey) = (1, 1.001, 7 + l);
                (layer.X, layer.Y, layer.Width, layer.Height) = (l * 16, l * 8, W - l * 64, H - l * 36);
                (layer.AnchorX, layer.AnchorY, layer.Opacity) = (0.5f, 0.5f, l == 0 ? 1 : 0.6f);
                (layer.MaskResourceId, layer.LutResourceId, layer.CurveResourceId, layer.StillResourceId) = (-1, -1, -1, -1);
                (layer.CropRight, layer.CropBottom) = (1, 1);
                layer.Flags = GpuLayerDescriptor.FlagVisible;
            }

            foreach (var (name, flags, raw) in new[] { ("raw", 0, true), ("letterboxed", FrameSceneHeader.FlagLetterbox, false) })
            {
                var header = new FrameSceneHeader { CanvasWidth = W, CanvasHeight = H, OutputWidth = W, OutputHeight = H, ActiveLayerCount = layers.Length, PlayheadSeconds = 1.001, Flags = flags };
                long render = 0, submit = 0;
                var drawn = true;
                for (var i = 0; i < 40; i++)
                {
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    renderer.Render(header, layers, output, W, H, raw);
                    var rendered = GC.GetAllocatedBytesForCurrentThread();
                    _ = GpuFrame.Submit(gpu, endFrame: true);
                    var submitted = GC.GetAllocatedBytesForCurrentThread();
                    if (i >= 20)
                        (render, submit) = (render + rendered - before, submit + submitted - rendered);
                    drawn &= decoders.LastFrameExact;
                    GpuFrame.Finish(gpu);
                }

                // Twenty steady frames after twenty warm ones; a stray runtime allocation (a resize, a tier-up) is allowed for, not one a frame.
                var quiet = render + submit <= 256;
                expect(drawn && quiet, name + ": twenty steady frames drew the cached frame and allocated nothing on the render thread"
                                       + (quiet ? "" : " (render " + render + " B, submit " + submit + " B)"));
            }
        }
        finally
        {
            try
            {
                System.IO.Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                // Still open by a decode lane's failed probe of the stand-in file: left in the temp folder.
            }
        }
    }

    // ----- perf-60-pipeline-keys -----

    private static void PipelineKeys(Action<bool, string> expect)
    {
        using (var gpu = Warp())
        {
            var first = gpu.Pipelines.Standard("CSClearFloat4");
            var again = gpu.Pipelines.Standard("CSClearFloat4");
            var keyed = gpu.Pipelines.Compute("CSClearFloat4|standard", "CSClearFloat4");
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
                _ = gpu.Pipelines.Standard("CSClearFloat4");
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            expect(first != 0 && first == again && first == keyed, "Standard(entry) is the state the library key entry|standard names, made once");
            expect(allocated == 0, "a thousand lookups allocate nothing" + (allocated == 0 ? "" : " (" + allocated + " B)"));
        }

        var cache = SourceProbe.Src("Compositor", "D3D12", "Dx12PipelineCache.cs");
        var standard = SourceProbe.Member(cache, "public nint Standard(string entry)");
        expect(SourceProbe.InOrder(standard, "_standard.TryGetValue(entry, out var cached)", "Compute(entry + \"|standard\", entry)", "_standard[entry] = state;")
               && !standard.Contains("lock (", StringComparison.Ordinal) && cache.Contains("ConcurrentDictionary<string, nint> _standard", StringComparison.Ordinal)
               && SourceProbe.InOrder(SourceProbe.Member(cache, "public void Dispose()"), "_states.Clear();", "_standard.Clear();"),
            "the per-entry map is read without the cache lock (a warm-up or a library save holds it), fills from the keyed cache and empties with it");

        string[][] sites =
        [
            ["Compositor", "Shaders", "Dx12", "Dx12Passes.cs"], ["Compositor", "D3D12", "Dx12Kernels.cs"], ["Compositor", "DirectStorage", "Scopes", "Dx12Scopes.cs"],
            ["Compositor", "AiBridge", "RifeBridge.cs"], ["Compositor", "AiBridge", "AiTensorBridge.cs"],
        ];
        var keyedSites = sites.Where(parts => SourceProbe.Src(parts).Contains("|standard\"", StringComparison.Ordinal)).Select(parts => parts[^1]).ToList();
        expect(keyedSites.Count == 0 && SourceProbe.Member(SourceProbe.Src("Compositor", "Shaders", "Dx12", "Dx12Passes.cs"), "public static void Dispatch(").Contains("gpu.Pipelines.Standard(entry)", StringComparison.Ordinal),
            "no dispatch site builds or names the library key" + (keyedSites.Count == 0 ? "" : " (" + string.Join(", ", keyedSites) + ")"));
    }

    // ----- perf-60-dxr-table -----

    private static void DxrTable(Action<bool, string> expect)
    {
        var pipeline = SourceProbe.Src("Compositor", "Dxr", "DxrPipeline.cs");
        expect(SourceProbe.Member(pipeline, "private bool Make()").Contains("_gpu.CreateUploadBuffer(TableBytes, \"HandPeg DXR shader table\", out _tableGpuUpload)", StringComparison.Ordinal)
               && !pipeline.Contains("HeapTypeUpload", StringComparison.Ordinal)
               && SourceProbe.Member(pipeline, "public void Dispose()").Contains("_gpu.ReleaseUploadBuffer(ref _table, TableBytes, _tableGpuUpload);", StringComparison.Ordinal),
            "the shader table comes from the budgeted GPU_UPLOAD helper and gives its budget back");

        using var gpu = Warp();
        var table = gpu.CreateUploadBuffer(3UL * DxrApi.ShaderTableAlignment, "golden shader table", out var gpuUpload);
        var made = table != 0;
        gpu.ReleaseUploadBuffer(ref table, 3UL * DxrApi.ShaderTableAlignment, gpuUpload);
        expect(made && !gpuUpload && table == 0 && gpu.GpuUploadInUse == 0, "on WARP (no budget) the table falls back to UPLOAD silently, and nothing stays charged");
    }

    // ----- perf-60-readback-wake -----

    private static void ReadbackWake(Action<bool, string> expect)
    {
        expect(CompositorWorker.ReadbackWaitMs(deferred: false, armed: true, others: 100) == CompositorWorker.ReadbackArmedMs
               && CompositorWorker.ReadbackWaitMs(deferred: false, armed: true, others: 2) == 2 && CompositorWorker.ReadbackArmedMs == 16,
            "an armed copy waits for its fence's event, at most 16 ms (the tick the 1 ms poll rounded up to), less when another wait is shorter");
        expect(CompositorWorker.ReadbackWaitMs(deferred: false, armed: false, others: 100) == CompositorWorker.ReadbackPollMs
               && CompositorWorker.ReadbackWaitMs(deferred: true, armed: true, others: 100) == CompositorWorker.ReadbackPollMs,
            "unarmed (no fence yet, a failed registration) or deferred (waiting on the client, which no fence announces) it polls as before");

        var readback = SourceProbe.Src("Compositor", "CompositorWorker.Readback.cs");
        var arm = SourceProbe.Member(readback, "private static bool ArmReadbackWake(GpuDevice gpu)");
        expect(SourceProbe.InOrder(arm, "engine.OldestPendingFence", "if (fence == _readbackArmed)", "SetEventOnCompletion(fence, ReadbackLanded.SafeWaitHandle.DangerousGetHandle())", "_readbackArmed = fence;")
               && readback.Contains("private static readonly AutoResetEvent ReadbackLanded = new(false);", StringComparison.Ordinal),
            "the oldest submitted copy's fence value is registered once per value on a never-disposed event");
        var worker = SourceProbe.Src("Compositor", "CompositorWorker.cs");
        expect(worker.Contains("WaitHandle[] waits = [wake, clientExit, decoders.FramesArrived, ReadbackLanded];", StringComparison.Ordinal)
               && SourceProbe.InOrder(worker, "DrainReadbacks(shared, gpu, wait: false);", "ReadbackWaitMs(_ringDeferred, ArmReadbackWake(gpu), others)", "if (woke == 1)"),
            "the event is the loop's fourth wait handle (index 3 only wakes it), and every turn drains landed copies before waiting again");
        var engine = SourceProbe.Member(SourceProbe.Src("Compositor", "ReadbackRingEngine.cs"), "public ulong OldestPendingFence");
        expect(SourceProbe.InOrder(engine, "_slots[i].Filling && _slots[i].Fence != 0 && (slot < 0 || _slots[i].Sequence < _slots[slot].Sequence)", "return slot < 0 ? 0 : _slots[slot].Fence;"),
            "the armed fence is the slot TryLanded publishes next (the oldest submitted one still filling)");
    }

    // ----- perf-60-hot-trims -----

    private static void HotTrims(Action<bool, string> expect)
    {
        var queue = SourceProbe.Src("Compositor", "D3D12", "Dx12Queue.cs");
        expect(queue.Contains("(_signalWhat, _waitWhat) = (\"ID3D12CommandQueue::Signal \" + name, \"ID3D12CommandQueue::Wait \" + name);", StringComparison.Ordinal)
               && SourceProbe.Member(queue, "private ulong SignalLocked()").Contains("_signalWhat", StringComparison.Ordinal) && !queue.Contains("\"ID3D12CommandQueue::Signal \" + Name", StringComparison.Ordinal),
            "a queue's Signal and Wait failure texts are made once (every submit concatenated one before)");

        // One-shot readback copy: rows alike on both sides go as one copy, byte for byte what the row loop copies.
        var (oneShot, rowByRow) = (CopyOutOf(pitch: 64, rowPitch: 64, rowBytes: 64, rows: 4), CopyOutOf(pitch: 48, rowPitch: 64, rowBytes: 48, rows: 4));
        expect(oneShot && rowByRow, "a readback whose pitches match goes as one copy, others row by row, both byte for byte the rows");
        var copyOut = SourceProbe.Member(SourceProbe.Src("Services", "Gpu", "GpuFrame.cs"), "public static void CopyOut(");
        expect(SourceProbe.InOrder(copyOut, "copy == pitch && pitch == (int)footprint.RowPitch && (long)rows * pitch <= destination.Length", "return;", "for (var y = 0; y < rows; y++)"),
            "the one-shot copy runs only where both layouts are the same contiguous rows and the destination holds them all");

        var transient = SourceProbe.Member(SourceProbe.Src("Compositor", "D3D12", "Dx12TransientHeap.cs"), "public Dx12TransientTexture Rent(");
        expect(SourceProbe.InOrder(transient, "foreach (var kept in _placed)", "return Hand(kept);", "GetResourceAllocationInfo(desc)", "FirstFit(size)"),
            "the transient heap asks the driver for a size only when no kept placement is reused");

        var codec = SourceProbe.Src("Compositor", "MfLoopbackCodec.cs");
        var decoder = codec[codec.IndexOf("internal sealed unsafe class MfDecoderMft", StringComparison.Ordinal)..];
        expect(SourceProbe.InOrder(SourceProbe.Member(decoder, "private bool Drain()"), "if (_spare != 0 && _spareBytes != bytes)", "(own, _spare) = (_spare != 0 ? _spare : MfEncoderMft.Sample(bytes), 0);",
                   "if (hr == Mf.NeedMoreInput)", "if (own != 0 && buffer.Sample == own)", "(_spare, own) = (own, 0);")
               && SourceProbe.Member(decoder, "public void Dispose()").Contains("Com.Release(ref _spare);", StringComparison.Ordinal)
               && SourceProbe.InOrder(SourceProbe.Member(decoder, "private int PickOutput()"), "Com.Release(ref _spare);", "_outputSize = info.Size;")
               && decoder.Contains("private nint _spare;", StringComparison.Ordinal),
            "the loopback decoder keeps the sample a need-more-input probe left untouched, and lets it go on a size or type change and on dispose");

        var pool = SourceProbe.Member(SourceProbe.Src("Compositor", "DecoderPool.cs"), "public void EndFrame()");
        expect(pool.Contains("_demands.RemoveAll(_undrawnPreRoll ??= d =>", StringComparison.Ordinal) && pool.Contains("old.ClipKey == clipKey", StringComparison.Ordinal)
               && !pool.Contains("RemoveAll(d => d.Kind == DemandKind.PreRoll && d.ClipKey == clipKey", StringComparison.Ordinal),
            "a paused frame's pre-roll filters make no closure (one cached predicate, a plain loop for the per-layer one)");
    }

    // GpuFrame.CopyOut of a readback buffer whose bytes encode their row and column, into rows of `pitch` bytes: whether every row's first
    // `rowBytes` bytes arrived intact.
    private static unsafe bool CopyOutOf(int pitch, int rowPitch, int rowBytes, int rows)
    {
        using var gpu = GpuDevice.Create(-1);
        var buffer = gpu.CreateReadbackBuffer((ulong)(rowPitch * rows), "golden copy out");
        try
        {
            Com.Check(new D3D12ResourceRef(buffer).Map(false, out var mapped), "Map (golden)");
            for (var i = 0; i < rowPitch * rows; i++)
                ((byte*)mapped)[i] = (byte)(i / rowPitch * 16 + i % rowPitch % 16);
            new D3D12ResourceRef(buffer).Unmap();
            var footprint = new PlacedSubresourceFootprint { Offset = 0, Format = Dxgi12Format.R8Unorm, Width = (uint)rowBytes, Height = (uint)rows, Depth = 1, RowPitch = (uint)rowPitch };
            var destination = new byte[pitch * rows];
            GpuFrame.CopyOut(buffer, footprint, destination, pitch, rowBytes, rows);
            var matches = true;
            for (var y = 0; y < rows; y++)
            {
                for (var x = 0; x < rowBytes; x++)
                    matches &= destination[y * pitch + x] == (byte)(y * 16 + x % 16);
            }

            return matches;
        }
        finally
        {
            Com.Release(ref buffer);
        }
    }
}
