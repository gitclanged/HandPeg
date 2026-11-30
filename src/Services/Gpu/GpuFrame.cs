using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;
using D3D12Native = HandPegApp.Compositor.Native.D3D12;

namespace HandPegApp.Compositor;

// ----- The compositor's Direct3D 12 recording helper (Pass 6.0A3: replaces the D3D11 immediate context) -----
//
// Every thread that records GPU work on a GpuDevice gets its own graphics command list (Dx12CommandList is single-threaded), opened on
// first use after a submit. Only owned, long-lived threads record (the worker's drawing thread; a test or benchmark thread, which releases
// its recorder with ReleaseThread when done): a recorder belongs to its thread object, so a thread-pool id reused by another thread never
// inherits an open recording. Work is ordered by submission on the one graphics queue: the drawing thread submits its frame before the
// worker signals the shared output fence. Barriers follow each texture's tracked usage (GpuTexture.Use): sampled textures move to
// ShaderResource unless they rest in SharedRead (decoded frames, read at once by the graphics and async compute queues), targets to
// RenderTarget, copies to CopySource / CopyDest. Temporary upload buffers and retired resources (Retire: a texture or volume replaced on a
// resize, released by a trim) wait on the recording list that used them and are stamped with the exact fence value its Submit returns, so
// nothing is freed while a list that reads it is unsubmitted or in flight.

/// <summary>Records the compositor's GPU work on Direct3D 12: per-thread graphics lists, barriers, clears, copies, uploads and readbacks.</summary>
internal static unsafe class GpuFrame
{
    // One thread's recording: its list, and what to free once the graphics queue passes the list's next submission.
    private sealed class Recorder(Thread owner, Dx12CommandList list)
    {
        public readonly Thread Owner = owner;
        public readonly Dx12CommandList List = list;
        public readonly List<nint> Buffers = [];
        public readonly List<IDisposable> Items = [];
    }

    // A buffer (Com.Release) or an item (Dispose) freed once the graphics queue completes Fence.
    private readonly record struct Retiree(nint Buffer, IDisposable? Item, ulong Fence);

    private sealed class State
    {
        public readonly ConcurrentDictionary<int, Recorder> Recorders = new();
        public readonly ConcurrentQueue<Retiree> Retired = new();
    }

    private static readonly ConditionalWeakTable<Dx12Device, State> States = new();

    /// <summary>The device's Direct3D 12 half (throws once it is disposed).</summary>
    public static Dx12Device Dx12(GpuDevice gpu) => gpu.D3D12 ?? throw new InvalidOperationException("This GPU device has no Direct3D 12 device (disposed).");

    /// <summary>The calling thread's graphics command list on <paramref name="gpu"/>, recording (begun on first use after a submit).</summary>
    public static Dx12CommandList List(GpuDevice gpu) => Own(Dx12(gpu)).List;

    // The calling thread's recorder, recording. A recorder left by a dead thread whose id this one reuses is dropped first (its unsubmitted
    // commands discarded, its pending frees stamped with the queue's current value).
    private static Recorder Own(Dx12Device d3d12)
    {
        var state = States.GetValue(d3d12, _ => new State());
        var id = Environment.CurrentManagedThreadId;
        if (!state.Recorders.TryGetValue(id, out var recorder) || !ReferenceEquals(recorder.Owner, Thread.CurrentThread))
        {
            if (recorder is not null && state.Recorders.TryRemove(id, out var orphan))
                Drop(d3d12, state, orphan);
            recorder = new Recorder(Thread.CurrentThread, Dx12CommandList.Create(d3d12, d3d12.Graphics, "compositor"));
            state.Recorders[id] = recorder;
        }

        if (!recorder.List.IsRecording)
            recorder.List.Begin();
        return recorder;
    }

    // The calling thread's recorder when it has one (never made here).
    private static Recorder? Mine(Dx12Device d3d12) =>
        States.TryGetValue(d3d12, out var state) && state.Recorders.TryGetValue(Environment.CurrentManagedThreadId, out var recorder)
        && ReferenceEquals(recorder.Owner, Thread.CurrentThread) ? recorder : null;

    /// <summary>True while the calling thread has recorded work not yet submitted.</summary>
    public static bool Pending(GpuDevice gpu) => gpu.D3D12 is { } d3d12 && Mine(d3d12) is { List.IsRecording: true };

    /// <summary>
    /// Submits the calling thread's recorded work; returns the graphics fence value that marks everything submitted so far done (the last
    /// signalled value when nothing was recorded). Buffers and retired items its list used are stamped with that exact value.
    /// <paramref name="endFrame"/> (the drawing thread, once per frame) also lets the upload ring and the frame descriptor ring reuse what
    /// this frame used once the GPU passes it.
    /// </summary>
    public static ulong Submit(GpuDevice gpu, bool endFrame = false)
    {
        if (gpu.D3D12 is not { } d3d12)
            return 0;
        var state = States.GetValue(d3d12, _ => new State());
        ulong value;
        if (Mine(d3d12) is { List.IsRecording: true } recorder)
        {
            value = recorder.List.Submit();
            Stamp(state, recorder, value);
        }
        else
        {
            value = d3d12.Graphics.Fence.LastSignaled;
        }

        // A11 (Pass 6.0A4): every submit of the rings' thread marks what it used (MarkSubmitted ignores other threads and empty marks), so
        // non-frame work between frames (warm-ups, readbacks) is reclaimed too; B8: the rings read the fence once per frame, here.
        if (value != 0)
        {
            d3d12.Upload.MarkSubmitted(value);
            d3d12.Descriptors.MarkSubmitted(value);
        }

        if (endFrame && value != 0)
        {
            d3d12.Upload.Reclaim();
            d3d12.Descriptors.Reclaim();
        }

        Collect(d3d12, state);
        return value;
    }

    /// <summary>Submits the calling thread's work and waits (bounded) until the GPU has run it: readbacks, tests, the benchmark; never per preview frame.</summary>
    public static void Finish(GpuDevice gpu, int timeoutMilliseconds = 10000)
    {
        var value = Submit(gpu);
        var d3d12 = Dx12(gpu);
        if (value != 0 && !d3d12.Graphics.Fence.Wait(value, timeoutMilliseconds))
        {
            gpu.CheckAlive();
            throw new GpuException(Com.WaitTimeout, "Waiting for the graphics queue");
        }

        Collect(d3d12, States.GetValue(d3d12, _ => new State()));
    }

    /// <summary>
    /// Frees <paramref name="item"/> (a texture, volume, timestamp heap...) once no list that may read it can still run: after the calling
    /// thread's open list is submitted and the graphics queue passes it, else once the queue passes everything already submitted. Never
    /// frees under the GPU (a resize every frame while a dock splitter is dragged, a trim between frames). Null is ignored.
    /// </summary>
    public static void Retire(GpuDevice gpu, IDisposable? item)
    {
        if (item is null)
            return;
        if (gpu.D3D12 is not { } d3d12)
        {
            item.Dispose();
            return;
        }

        Retire(d3d12, item);
    }

    /// <summary>The device-level form of <see cref="Retire(GpuDevice, IDisposable?)"/> (GpuTexture.Retire, nested renderer state).</summary>
    public static void Retire(Dx12Device d3d12, IDisposable item)
    {
        if (Mine(d3d12) is { List.IsRecording: true } recorder)
            recorder.Items.Add(item);
        else
            States.GetValue(d3d12, _ => new State()).Retired.Enqueue(new Retiree(0, item, d3d12.Graphics.Fence.LastSignaled));
    }

    /// <summary>Like <see cref="Retire(GpuDevice, IDisposable?)"/> for a raw resource (a readback buffer): released later, and zeroed here.</summary>
    public static void RetireBuffer(GpuDevice gpu, ref nint buffer)
    {
        if (buffer == 0)
            return;
        if (gpu.D3D12 is not { } d3d12)
        {
            Com.Release(ref buffer);
            return;
        }

        if (Mine(d3d12) is { List.IsRecording: true } recorder)
            recorder.Buffers.Add(buffer);
        else
            States.GetValue(d3d12, _ => new State()).Retired.Enqueue(new Retiree(buffer, null, d3d12.Graphics.Fence.LastSignaled));
        buffer = 0;
    }

    /// <summary>
    /// Ends the calling thread's recording on <paramref name="gpu"/> (a test or benchmark thread that is done): submits what it recorded,
    /// waits (bounded) for it, and disposes its list. The drawing thread keeps its recorder until <see cref="Release"/>.
    /// </summary>
    public static void ReleaseThread(GpuDevice gpu)
    {
        if (gpu.D3D12 is not { } d3d12 || !States.TryGetValue(d3d12, out var state) || Mine(d3d12) is not { } recorder)
            return;
        var value = recorder.List.IsRecording ? recorder.List.Submit() : recorder.List.LastSubmitted;
        Stamp(state, recorder, value);

        // F6 (Pass 6.0A4): the thread's last submission marks what it used of both rings (as Submit does), so its upload and frame
        // descriptor allocations retire with that fence instead of waiting for an unrelated later submit.
        if (value != 0)
        {
            d3d12.Upload.MarkSubmitted(value);
            d3d12.Descriptors.MarkSubmitted(value);
        }

        state.Recorders.TryRemove(Environment.CurrentManagedThreadId, out _);
        recorder.List.Dispose(); // waits (bounded) for its last submission
        Collect(d3d12, state);
    }

    /// <summary>
    /// Waits (bounded) for the device's queues and frees every recorder, temporary buffer and retired item of it: worker teardown before its
    /// renderer and device are disposed. A device that does not go idle keeps its buffers (never freed under the GPU).
    /// </summary>
    public static void Release(GpuDevice gpu)
    {
        if (gpu.D3D12 is not { } d3d12 || !States.TryGetValue(d3d12, out var state))
            return;
        var idle = d3d12.CaptureRemoval() < 0 || d3d12.WaitIdle(2000);
        foreach (var (_, recorder) in state.Recorders)
        {
            Stamp(state, recorder, recorder.List.LastSubmitted);
            recorder.List.Dispose();
        }

        state.Recorders.Clear();
        while (idle && state.Retired.TryDequeue(out var retired))
            Free(retired);
        States.Remove(d3d12);
    }

    /// <summary>
    /// Frees every retired buffer and item the graphics queue has passed, without waiting (a trim between frames, so what it released goes
    /// now rather than at the next frame's submission).
    /// </summary>
    public static void Sweep(GpuDevice gpu)
    {
        if (gpu.D3D12 is { } d3d12 && States.TryGetValue(d3d12, out var state))
            Collect(d3d12, state);
    }

    /// <summary>Retired buffers and items not yet freed on <paramref name="gpu"/> (goldens).</summary>
    internal static int RetiredCount(GpuDevice gpu) =>
        gpu.D3D12 is { } d3d12 && States.TryGetValue(d3d12, out var state)
            ? state.Retired.Count + state.Recorders.Values.Sum(r => r.Buffers.Count + r.Items.Count)
            : 0;

    // Stamps a recorder's pending frees with the fence value of its submission.
    private static void Stamp(State state, Recorder recorder, ulong value)
    {
        foreach (var buffer in recorder.Buffers)
            state.Retired.Enqueue(new Retiree(buffer, null, value));
        foreach (var item in recorder.Items)
            state.Retired.Enqueue(new Retiree(0, item, value));
        recorder.Buffers.Clear();
        recorder.Items.Clear();
    }

    // A dead thread's recorder: its open commands are discarded (never submitted), and what they used is freed once the queue passes
    // everything submitted so far.
    private static void Drop(Dx12Device d3d12, State state, Recorder orphan)
    {
        Stamp(state, orphan, Math.Max(orphan.List.LastSubmitted, d3d12.Graphics.Fence.LastSignaled));
        orphan.List.Dispose();
    }

    // Frees temporary buffers and retired items the graphics queue has passed (any thread; each is dequeued once).
    private static void Collect(Dx12Device d3d12, State state)
    {
        var completed = d3d12.Graphics.Fence.Completed;
        var count = state.Retired.Count;
        for (var i = 0; i < count && state.Retired.TryDequeue(out var retired); i++)
        {
            if (completed >= retired.Fence)
                Free(retired);
            else
                state.Retired.Enqueue(retired);
        }
    }

    private static void Free(Retiree retired)
    {
        var buffer = retired.Buffer;
        Com.Release(ref buffer);
        retired.Item?.Dispose();
    }

    // ----- Barriers -----

    /// <summary>The texture is sampled next: ShaderResource, unless it rests in SharedRead (both queues read it) or is already there.</summary>
    public static void Read(GpuDevice gpu, GpuTexture? texture)
    {
        if (texture?.Dx12 is { } t && t.Usage is not (Dx12Usage.ShaderResource or Dx12Usage.SharedRead))
            t.Use(List(gpu), Dx12Usage.ShaderResource);
        else if (texture?.Transient is { } tr && (!texture.TransientActivated || tr.Usage != Dx12Usage.ShaderResource))
            texture.Use(List(gpu), Dx12Usage.ShaderResource);
    }

    /// <summary>The texture is drawn into next.</summary>
    public static void Target(GpuDevice gpu, GpuTexture texture) => texture.Use(List(gpu), Dx12Usage.RenderTarget);

    /// <summary>The texture is a copy source next (a SharedRead texture already is one).</summary>
    public static void CopySource(GpuDevice gpu, GpuTexture texture)
    {
        if (texture.Dx12 is { } t && t.Usage is not (Dx12Usage.CopySource or Dx12Usage.SharedRead))
            t.Use(List(gpu), Dx12Usage.CopySource);
        else if (texture.Transient is { } tr && (!texture.TransientActivated || tr.Usage != Dx12Usage.CopySource))
            texture.Use(List(gpu), Dx12Usage.CopySource);
    }

    // ----- Work -----

    /// <summary>Clears a render target to straight RGBA.</summary>
    public static void Clear(GpuDevice gpu, GpuTexture target, float r, float g, float b, float a)
    {
        var list = List(gpu);
        target.Use(list, Dx12Usage.RenderTarget);
        list.FlushBarriers();
        var rgba = stackalloc float[4] { r, g, b, a };
        list.List.ClearRenderTargetView(target.RtvHandle, rgba);
    }

    /// <summary>Copies a whole texture into another of the same size and format.</summary>
    public static void Copy(GpuDevice gpu, GpuTexture destination, GpuTexture source)
    {
        var list = List(gpu);
        CopySource(gpu, source);
        destination.Use(list, Dx12Usage.CopyDest);
        list.CopyResource(destination.Resource, source.Resource);
    }

    /// <summary>Copies <paramref name="box"/> of a subresource of <paramref name="source"/> to (x, y) of a subresource of <paramref name="destination"/>.</summary>
    public static void CopyRegion(GpuDevice gpu, GpuTexture destination, uint destinationSubresource, uint x, uint y, GpuTexture source, uint sourceSubresource, in Box box)
    {
        var list = List(gpu);
        CopySource(gpu, source);
        destination.Use(list, Dx12Usage.CopyDest);
        CopyRegion(list, destination.Resource, destinationSubresource, x, y, source.Resource, sourceSubresource, box);
    }

    /// <summary>The raw copy of <see cref="CopyRegion(GpuDevice, GpuTexture, uint, uint, uint, GpuTexture, uint, in Box)"/> (barriers recorded by the caller).</summary>
    public static void CopyRegion(Dx12CommandList list, nint destination, uint destinationSubresource, uint x, uint y, nint source, uint sourceSubresource, in Box box)
    {
        var to = new TextureCopyLocation { Resource = destination, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = destinationSubresource };
        var from = new TextureCopyLocation { Resource = source, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = sourceSubresource };
        var region = box;
        list.FlushBarriers();
        list.List.CopyTextureRegion(&to, x, y, 0, &from, &region);
    }

    /// <summary>
    /// Draws a ported VS/PS pair into <paramref name="target"/> (moved to RenderTarget; the inputs named by <paramref name="slots"/> must
    /// already be readable: <see cref="Read"/>) inside a DX12 render pass that preserves the target, or discards it for a full-screen unblended
    /// draw over all of it (Dx12Passes.BeginAccess; Dx12Passes.DrawPorted's model, with a
    /// vertex count: VSFull 3, VSQuad / VSExploded a 4-vertex strip, VSSparks six per particle; 0 picks the vertex shader's own count).
    /// </summary>
    public static void Draw(GpuDevice gpu, string vertex, string pixel, Dx12Passes.Blend blend, GpuTexture target, int width, int height, in PassConstants constants,
        in PortedSlots slots, (int Left, int Top, int Right, int Bottom)? scissor = null, uint vertices = 0)
    {
        var d3d12 = Dx12(gpu);
        var list = List(gpu);
        target.Use(list, Dx12Usage.RenderTarget);
        var strip = vertex is "VSQuad" or "VSExploded";
        var state = PipelineState(d3d12, vertex, pixel, blend, target.Format);
        var commands = list.List;

        // Pass 6.0B3: a full-screen unblended draw over the whole target begins with DISCARD (a tile-based GPU never loads the old contents
        // from memory; no ported pixel shader discards pixels); a quad, a blended or a scissored draw keeps them (PRESERVE).
        // Review F7: the effective vertex count decides too (a VSFull draw of fewer than 3 vertices covers nothing).
        var count = vertices != 0 ? vertices : strip ? 4u : 3u;
        var clip = scissor ?? (0, 0, width, height);
        var begin = Dx12Passes.BeginAccess(vertex == "VSFull" && count >= 3 && width >= target.Width && height >= target.Height, blend, clip, target.Width, target.Height);
        var opened = list.BeginRenderPass(target.RtvHandle, begin, D3D12Native.RenderPassEndPreserve);
        if (!opened)
        {
            list.FlushBarriers();
            var rtv = target.RtvHandle;
            commands.OMSetRenderTargets(1, &rtv, 0, null);
        }

        commands.SetGraphicsRootSignature(d3d12.Pipelines.RootSignature);
        commands.SetPipelineState(state);
        commands.SetGraphicsRootConstantBufferView(Dx12RootSignatures.PassConstants, d3d12.Upload.Constants(constants).Gpu);
        fixed (PortedSlots* s = &slots)
            commands.SetGraphicsRoot32BitConstants(Dx12RootSignatures.DrawIndices, Dx12RootSignatures.DrawIndexCount, s->Srv, 0);
        var viewport = new Viewport12 { Width = width, Height = height, MaxDepth = 1 };
        commands.RSSetViewports(1, &viewport);
        var rect = new Rect12 { Left = clip.Left, Top = clip.Top, Right = clip.Right, Bottom = clip.Bottom };
        commands.RSSetScissorRects(1, &rect);
        commands.IASetPrimitiveTopology(strip ? D3D12Native.TopologyTriangleStrip : D3D12Native.TopologyTriangleList);
        list.Draw(count);
        if (opened)
            list.EndRenderPass();
    }

    private static readonly ConditionalWeakTable<Dx12Device, Dictionary<(string, string, Dx12Passes.Blend, uint), nint>> States12 = new();

    // The pipeline of a ported pair (owned by the device's pipeline cache), looked up before its description is built.
    private static nint PipelineState(Dx12Device d3d12, string vertex, string pixel, Dx12Passes.Blend blend, uint format)
    {
        var states = States12.GetValue(d3d12, _ => []);
        lock (states)
        {
            if (states.TryGetValue((vertex, pixel, blend, format), out var known))
                return known;
            var native16 = d3d12.Capabilities.Native16BitShaderOps;
            var desc = new GraphicsPipelineStateDesc
            {
                RootSignature = d3d12.Pipelines.RootSignature,
                VS = DxilLibrary.Get(vertex, native16),
                PS = DxilLibrary.Get(pixel, native16),
                SampleMask = uint.MaxValue,
                PrimitiveTopologyType = D3D12Native.PrimitiveTopologyTypeTriangle,
                NumRenderTargets = 1,
                SampleCount = 1,
            };
            desc.RtvFormats[0] = format;
            desc.RasterizerState = new RasterizerDesc12 { FillMode = D3D12Native.FillSolid, CullMode = D3D12Native.CullNone, DepthClipEnable = 1 };
            desc.BlendState.RenderTarget[0] = blend switch
            {
                Dx12Passes.Blend.Over => Blending(D3D12Native.BlendOne, D3D12Native.BlendInvSrcAlpha),
                Dx12Passes.Blend.Additive => Blending(D3D12Native.BlendOne, D3D12Native.BlendOne),
                _ => new RenderTargetBlendDesc12 { LogicOp = D3D12Native.LogicOpNoop, RenderTargetWriteMask = (byte)D3D12Native.ColorWriteAll },
            };
            var made = d3d12.Pipelines.Graphics(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{vertex}+{pixel}|{blend}|{format}"), desc);
            states[(vertex, pixel, blend, format)] = made;
            return made;
        }
    }

    private static RenderTargetBlendDesc12 Blending(uint source, uint destination) => new()
    {
        BlendEnable = 1,
        SrcBlend = source,
        DestBlend = destination,
        BlendOp = D3D12Native.BlendOpAdd,
        SrcBlendAlpha = source,
        DestBlendAlpha = destination,
        BlendOpAlpha = D3D12Native.BlendOpAdd,
        LogicOp = D3D12Native.LogicOpNoop,
        RenderTargetWriteMask = (byte)D3D12Native.ColorWriteAll,
    };

    // ----- Uploads and readbacks -----

    // Review F4: a staging lease the list's copy reads, back to the device's pool once the graphics queue passes that list's submission
    // (Retire stamps it with the exact value Submit returns).
    private sealed class StagingReturn(Dx12StagingPool pool, Dx12StagingPool.Lease lease) : IDisposable
    {
        public void Dispose() => pool.Return(lease, null, 0);
    }

    /// <summary>
    /// Records an upload of <paramref name="rows"/> rows of <paramref name="rowBytes"/> (per slice, <paramref name="slices"/> deep) from
    /// <paramref name="data"/> (rows <paramref name="pitch"/> apart) into subresource <paramref name="subresource"/> of
    /// <paramref name="resource"/> (desc <paramref name="desc"/>, already a copy destination). Visible to work submitted after it. Pass 6.0B3
    /// (review F4): through a pooled staging lease (GPU_UPLOAD within the device's budget, else UPLOAD), each row written once, in order, at
    /// the footprint's pitch (write-combined memory: never read), and returned to the pool once the graphics queue passes the submission.
    /// </summary>
    public static void UploadRows(GpuDevice gpu, nint resource, in ResourceDesc desc, uint subresource, ReadOnlySpan<byte> data, int pitch, int rowBytes, int rows, int slices = 1)
    {
        var d3d12 = Dx12(gpu);
        PlacedSubresourceFootprint footprint;
        uint footprintRows;
        ulong rowSize, total;
        d3d12.Device.GetCopyableFootprints(desc, subresource, 1, 0, &footprint, &footprintRows, &rowSize, &total);
        CheckRows(data.Length, pitch, rowBytes, rows, slices, footprintRows, rowSize, footprint.Depth);
        var lease = d3d12.Staging.Rent(Math.Max(total, 256UL), "HandPeg row upload");
        Dx12CommandList list;
        try
        {
            // Every row of every slice is written (CheckRows): the whole footprint the copy reads is this upload's, never a pooled lease's last.
            var copy = (int)rowSize;
            for (var z = 0; z < slices; z++)
            {
                for (var y = 0; y < rows; y++)
                    data.Slice((z * rows + y) * pitch, copy).CopyTo(new Span<byte>(lease.Cpu + (long)footprint.RowPitch * ((long)z * footprintRows + y), copy));
            }

            list = List(gpu); // A11 (Pass 6.0A4): inside the try, so a recorder that cannot be had gives the lease back
        }
        catch
        {
            d3d12.Staging.Return(lease, null, 0);
            throw;
        }

        var to = new TextureCopyLocation { Resource = resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = subresource };
        var from2 = new TextureCopyLocation
        {
            Resource = lease.Buffer,
            Type = TextureCopyLocation.TypePlacedFootprint,
            FootprintOffset = footprint.Offset,
            FootprintFormat = footprint.Format,
            FootprintWidth = footprint.Width,
            FootprintHeight = footprint.Height,
            FootprintDepth = footprint.Depth,
            FootprintRowPitch = footprint.RowPitch,
        };
        list.FlushBarriers();
        list.List.CopyTextureRegion(&to, 0, 0, 0, &from2, null);
        Retire(d3d12, new StagingReturn(d3d12.Staging, lease));
    }

    /// <summary>
    /// Review F10: <see cref="UploadRows"/> copies the whole subresource, so its rows must cover the footprint exactly (rows and slices as
    /// GetCopyableFootprints counts them, each row at least the footprint's row size) and the source must hold them all (checked arithmetic):
    /// a short source would hand a pooled lease's stale bytes to the texture, extra rows or slices would write past the lease. Pure; goldens.
    /// </summary>
    internal static void CheckRows(long length, int pitch, int rowBytes, int rows, int slices, uint footprintRows, ulong rowSize, uint depth)
    {
        if (rowSize == 0 || rowBytes <= 0 || (ulong)rowBytes < rowSize || pitch < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(rowBytes), rowBytes, "Each row must cover the subresource's row and fit its pitch.");
        if (rows <= 0 || (uint)rows != footprintRows)
            throw new ArgumentOutOfRangeException(nameof(rows), rows, "The rows must be the subresource's rows.");
        if (slices <= 0 || (uint)slices != depth)
            throw new ArgumentOutOfRangeException(nameof(slices), slices, "The slices must be the subresource's depth.");
        long needed;
        try
        {
            needed = checked(((long)(slices - 1) * rows + (rows - 1)) * pitch + rowBytes);
        }
        catch (OverflowException ex)
        {
            throw new ArgumentException("The rows overflow the source.", nameof(pitch), ex);
        }

        if (needed > length)
            throw new ArgumentException("The source is shorter than the rows it names.", nameof(length));
    }

    /// <summary>Uploads a whole subresource of <paramref name="texture"/> from CPU rows, leaving it readable by shaders (ShaderResource).</summary>
    public static void Upload(GpuDevice gpu, GpuTexture texture, uint subresource, ReadOnlySpan<byte> data, int pitch, int rowBytes, int rows)
    {
        var t = texture.Dx12 ?? throw new InvalidOperationException("Not a Direct3D 12 texture.");
        var list = List(gpu);
        t.Use(list, Dx12Usage.CopyDest);
        UploadRows(gpu, t.Resource, t.Desc, subresource, data, pitch, rowBytes, rows);
        t.Use(list, Dx12Usage.ShaderResource);
    }

    /// <summary>A sampled texture made from CPU pixels (<paramref name="pitch"/> bytes per row), readable by shaders once the calling thread submits.</summary>
    public static GpuTexture CreateTexture(GpuDevice gpu, int width, int height, uint format, ReadOnlySpan<byte> data, int pitch)
    {
        var texture = gpu.CreateTexture(width, height, format, GpuTextureUse.Sampled);
        try
        {
            Upload(gpu, texture, 0, data, pitch, Math.Min(pitch, width * Dxgi12Format.BytesPerPixel(format)), height);
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads subresource <paramref name="subresource"/> of <paramref name="texture"/> back into <paramref name="destination"/> (<paramref name="rows"/>
    /// rows of <paramref name="rowBytes"/>, <paramref name="pitch"/> apart), blocking until the GPU has copied it. Tests, stills, the
    /// benchmark and the readback section only; never per preview frame.
    /// </summary>
    public static void ReadBack(GpuDevice gpu, GpuTexture texture, uint subresource, Span<byte> destination, int pitch, int rowBytes, int rows)
    {
        var t = texture.Dx12 ?? throw new InvalidOperationException("Not a Direct3D 12 texture.");
        var (footprint, total) = t.Footprint(subresource);
        var buffer = gpu.CreateReadbackBuffer(total, "readback");
        var finished = false;
        try
        {
            var list = List(gpu);
            CopySource(gpu, texture);
            t.CopyTo(list, buffer, subresource);
            Finish(gpu);
            finished = true;
            CopyOut(buffer, footprint, destination, pitch, rowBytes, rows);
        }
        finally
        {
            // A11 (Pass 6.0A4): a Finish that timed out or threw may leave the copy in flight: the buffer is retired to the fence instead.
            if (finished)
                Com.Release(ref buffer);
            else
                RetireBuffer(gpu, ref buffer);
        }
    }

    /// <summary>Copies rows out of a readback buffer laid out at <paramref name="footprint"/> (the GPU must be done with it).</summary>
    public static void CopyOut(nint buffer, in PlacedSubresourceFootprint footprint, Span<byte> destination, int pitch, int rowBytes, int rows)
    {
        Com.Check(new D3D12ResourceRef(buffer).Map(false, out var mapped), "Map (readback)");
        try
        {
            var copy = Math.Min(rowBytes, (int)footprint.RowPitch);
            rows = Math.Min(rows, (int)footprint.Height);
            var source = (byte*)mapped + (long)footprint.Offset;

            // Perf sweep (6.0): rows laid out alike on both sides (BGRA at 1080p or 4K, NV12 and P010 at 3840...) go as one copy.
            if (rows > 0 && copy == pitch && pitch == (int)footprint.RowPitch && (long)rows * pitch <= destination.Length)
            {
                new ReadOnlySpan<byte>(source, rows * pitch).CopyTo(destination);
                return;
            }

            for (var y = 0; y < rows; y++)
            {
                var to = y * pitch;
                if (to + copy > destination.Length)
                    break;
                new ReadOnlySpan<byte>((byte*)mapped + (long)footprint.Offset + (long)footprint.RowPitch * y, copy).CopyTo(destination.Slice(to, copy));
            }
        }
        finally
        {
            new D3D12ResourceRef(buffer).Unmap();
        }
    }
}

/// <summary>A sampled 3D texture (LUTs, the baked noise volume) with its persistent bindless SRV, made from CPU texels.</summary>
internal sealed unsafe class GpuVolume : IDisposable
{
    private readonly Dx12Device _d3d12;
    private nint _resource;

    private GpuVolume(Dx12Device d3d12) => _d3d12 = d3d12;

    /// <summary>The persistent bindless Texture3D SRV (<see cref="Dx12Bindless.NullTexture3D"/> once disposed).</summary>
    public uint Srv { get; private set; } = Dx12Bindless.NullTexture3D;

    public int Size { get; private set; }

    public nint Resource => _resource;

    /// <summary>
    /// A <paramref name="width"/> x <paramref name="height"/> x <paramref name="depth"/> volume of <paramref name="format"/> from
    /// <paramref name="data"/> (rows <paramref name="rowPitch"/> apart, slices <paramref name="height"/> rows apart), readable once the
    /// calling thread submits.
    /// </summary>
    public static GpuVolume Create(GpuDevice gpu, int width, int height, int depth, uint format, ReadOnlySpan<byte> data, int rowPitch, string name)
    {
        var d3d12 = GpuFrame.Dx12(gpu);
        var volume = new GpuVolume(d3d12) { Size = width };
        var desc = D3D12Native.Texture2D(width, height, format);
        desc.Dimension = 4; // D3D12_RESOURCE_DIMENSION_TEXTURE3D
        desc.DepthOrArraySize = (ushort)depth;
        try
        {
            Com.Check(d3d12.Device.CreateCommittedResource(D3D12Native.Heap(D3D12Native.HeapTypeDefault), D3D12Native.HeapFlagNone, desc, D3D12Native.StateCopyDest, null, out volume._resource),
                "CreateCommittedResource " + name);
            D3D12Native.Name(volume._resource, "HandPeg " + name);
            d3d12.CountTexture();
            var list = GpuFrame.List(gpu);
            GpuFrame.UploadRows(gpu, volume._resource, desc, 0, data, rowPitch, Math.Min(rowPitch, width * Dxgi12Format.BytesPerPixel(format)), height, depth);
            list.Texture(volume._resource, Dx12Usage.CopyDest, Dx12Usage.ShaderResource);
            volume.Srv = d3d12.Descriptors.AllocatePersistent();
            var view = new ShaderResourceViewDesc12
            {
                Format = format,
                ViewDimension = D3D12Native.SrvDimensionTexture3D,
                Shader4ComponentMapping = D3D12Native.DefaultComponentMapping,
                Texture2DMostDetailedMip = 0, // Texture3D.MostDetailedMip and MipLevels share the Texture2D fields' offsets
                Texture2DMipLevels = 1,
            };
            d3d12.Device.CreateShaderResourceView(volume._resource, &view, d3d12.Descriptors.Cpu(volume.Srv));
            return volume;
        }
        catch
        {
            volume.Dispose();
            throw;
        }
    }

    /// <summary>Frees the view and the resource: call once no submitted list reads it.</summary>
    public void Dispose()
    {
        if (Srv != Dx12Bindless.NullTexture3D)
            _d3d12.Descriptors.FreePersistent(Srv);
        Srv = Dx12Bindless.NullTexture3D;
        Com.Release(ref _resource);
    }
}

/// <summary>Direct3D 12 timestamps on the graphics queue (a TIMESTAMP query heap resolved into a readback buffer): tests and the benchmark.</summary>
internal sealed unsafe class GpuTimestamps : IDisposable
{
    public const int Capacity = 4096;
    private const uint HeapTypeTimestamp = 1, QueryTypeTimestamp = 2;

    private readonly GpuDevice _gpu;
    private nint _heap, _readback;
    private int _used;

    public GpuTimestamps(GpuDevice gpu) => _gpu = gpu;

    public int Used => _used;

    /// <summary>Starts a frame's timestamps (indices restart at 0).</summary>
    public void Reset() => _used = 0;

    /// <summary>Writes a timestamp on the calling thread's list; returns its index, or -1 once <see cref="Capacity"/> are used.</summary>
    public int Stamp()
    {
        if (_used >= Capacity || !Ensure())
            return -1;
        var index = _used++;
        GpuFrame.List(_gpu).List.EndQuery(_heap, QueryTypeTimestamp, (uint)index);
        return index;
    }

    /// <summary>Writes timestamp <paramref name="index"/> (a fixed slot, for rings that never block); false when unsupported.</summary>
    public bool StampAt(int index)
    {
        if ((uint)index >= Capacity || !Ensure())
            return false;
        GpuFrame.List(_gpu).List.EndQuery(_heap, QueryTypeTimestamp, (uint)index);
        return true;
    }

    /// <summary>Records the resolve of <paramref name="count"/> stamps from <paramref name="start"/> into the readback buffer at the same slots.</summary>
    public void Resolve(int start, int count)
    {
        if (_heap == 0 || start < 0 || count <= 0 || start + count > Capacity)
            return;
        var list = GpuFrame.List(_gpu);
        list.FlushBarriers();
        list.List.ResolveQueryData(_heap, QueryTypeTimestamp, (uint)start, (uint)count, _readback, (ulong)start * sizeof(ulong));
    }

    /// <summary>
    /// Reads resolved stamps without waiting (the caller knows the graphics queue has passed the resolve); null when unsupported.
    /// </summary>
    public (ulong[] Ticks, ulong Frequency)? Read(int start, int count)
    {
        if (_readback == 0 || start < 0 || count <= 0 || start + count > Capacity || _gpu.D3D12 is not { } d3d12)
            return null;
        if (d3d12.Graphics.Queue.GetTimestampFrequency(out var frequency) < 0 || frequency == 0)
            return null;
        var ticks = new ulong[count];
        Com.Check(new D3D12ResourceRef(_readback).Map(false, out var mapped), "Map (timestamps)");
        try
        {
            new ReadOnlySpan<ulong>((ulong*)mapped + start, count).CopyTo(ticks);
        }
        finally
        {
            new D3D12ResourceRef(_readback).Unmap();
        }

        return (ticks, frequency);
    }

    /// <summary>Resolves the stamps written, waits for the GPU and returns ticks (and ticks per second); null when none or unsupported.</summary>
    public (ulong[] Ticks, ulong Frequency)? Collect()
    {
        if (_used == 0 || _heap == 0)
            return null;
        var list = GpuFrame.List(_gpu);
        list.FlushBarriers();
        list.List.ResolveQueryData(_heap, QueryTypeTimestamp, 0, (uint)_used, _readback, 0);
        GpuFrame.Finish(_gpu);
        var d3d12 = GpuFrame.Dx12(_gpu);
        if (d3d12.Graphics.Queue.GetTimestampFrequency(out var frequency) < 0 || frequency == 0)
            return null;
        var ticks = new ulong[_used];
        Com.Check(new D3D12ResourceRef(_readback).Map(false, out var mapped), "Map (timestamps)");
        try
        {
            new ReadOnlySpan<ulong>(mapped, _used).CopyTo(ticks);
        }
        finally
        {
            new D3D12ResourceRef(_readback).Unmap();
        }

        return (ticks, frequency);
    }

    private bool Ensure()
    {
        if (_heap != 0)
            return true;
        var d3d12 = _gpu.D3D12;
        if (d3d12 is null)
            return false;
        var desc = stackalloc uint[3] { HeapTypeTimestamp, Capacity, 0 };
        var id = Iid.D3D12QueryHeap;
        nint heap;
        var device = d3d12.DevicePointer;
        if (((delegate* unmanaged<nint, uint*, Guid*, nint*, int>)Com.Table(device)[ID3D12DeviceSlot.CreateQueryHeap])(device, desc, &id, &heap) < 0)
            return false;
        _heap = heap;
        _readback = _gpu.CreateReadbackBuffer(Capacity * sizeof(ulong), "timestamps");
        return true;
    }

    public void Dispose()
    {
        Com.Release(ref _readback);
        Com.Release(ref _heap);
    }
}
