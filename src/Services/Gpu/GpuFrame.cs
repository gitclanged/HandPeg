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
// first use after a submit. Work is ordered by submission on the one graphics queue: a decode lane submits its upload before it publishes
// the frame, the drawing thread submits its frame before the worker signals the shared output fence. Barriers follow each texture's
// tracked usage (GpuTexture.Use): sampled textures move to ShaderResource unless they rest in SharedRead (decoded frames, read at once by
// the graphics and async compute queues), targets to RenderTarget, copies to CopySource / CopyDest. Temporary upload and readback buffers
// are released once the graphics queue passes the submission that used them, never under the GPU.

/// <summary>Records the compositor's GPU work on Direct3D 12: per-thread graphics lists, barriers, clears, copies, uploads and readbacks.</summary>
internal static unsafe class GpuFrame
{
    private sealed class State
    {
        public readonly ConcurrentDictionary<int, Dx12CommandList> Lists = new();
        public readonly ConcurrentQueue<(nint Buffer, ulong Fence)> Retired = new();
    }

    private static readonly ConditionalWeakTable<Dx12Device, State> States = new();

    /// <summary>The device's Direct3D 12 half (throws once it is disposed).</summary>
    public static Dx12Device Dx12(GpuDevice gpu) => gpu.D3D12 ?? throw new InvalidOperationException("This GPU device has no Direct3D 12 device (disposed).");

    /// <summary>The calling thread's graphics command list on <paramref name="gpu"/>, recording (begun on first use after a submit).</summary>
    public static Dx12CommandList List(GpuDevice gpu)
    {
        var d3d12 = Dx12(gpu);
        var state = States.GetValue(d3d12, _ => new State());
        var list = state.Lists.GetOrAdd(Environment.CurrentManagedThreadId, static (_, device) => Dx12CommandList.Create(device, device.Graphics, "compositor"), d3d12);
        if (!list.IsRecording)
            list.Begin();
        return list;
    }

    /// <summary>True while the calling thread has recorded work not yet submitted.</summary>
    public static bool Pending(GpuDevice gpu) =>
        gpu.D3D12 is { } d3d12 && States.TryGetValue(d3d12, out var state) && state.Lists.TryGetValue(Environment.CurrentManagedThreadId, out var list) && list.IsRecording;

    /// <summary>
    /// Submits the calling thread's recorded work; returns the graphics fence value that marks everything submitted so far done (the last
    /// signalled value when nothing was recorded). <paramref name="endFrame"/> (the drawing thread, once per frame) also lets the upload
    /// ring and the frame descriptor ring reuse what this frame used once the GPU passes it.
    /// </summary>
    public static ulong Submit(GpuDevice gpu, bool endFrame = false)
    {
        if (gpu.D3D12 is not { } d3d12)
            return 0;
        var state = States.GetValue(d3d12, _ => new State());
        ulong value;
        if (state.Lists.TryGetValue(Environment.CurrentManagedThreadId, out var list) && list.IsRecording)
            value = list.Submit();
        else
            value = d3d12.Graphics.Fence.LastSignaled;
        if (endFrame && value != 0)
        {
            d3d12.Upload.EndFrame(value);
            d3d12.Descriptors.EndFrame(value);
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

    /// <summary>Waits for the device's graphics queue and frees every list and temporary buffer of it (before GpuDevice.Dispose).</summary>
    public static void Release(GpuDevice gpu)
    {
        if (gpu.D3D12 is not { } d3d12 || !States.TryGetValue(d3d12, out var state))
            return;
        var idle = d3d12.CaptureRemoval() < 0 || d3d12.Graphics.WaitIdle(2000);
        foreach (var list in state.Lists.Values)
            list.Dispose();
        state.Lists.Clear();
        while (idle && state.Retired.TryDequeue(out var retired))
        {
            var buffer = retired.Buffer;
            Com.Release(ref buffer);
        }

        States.Remove(d3d12);
    }

    // Frees temporary buffers the graphics queue has passed (any thread; each buffer is dequeued once).
    private static void Collect(Dx12Device d3d12, State state)
    {
        var completed = d3d12.Graphics.Fence.Completed;
        var count = state.Retired.Count;
        for (var i = 0; i < count && state.Retired.TryDequeue(out var retired); i++)
        {
            if (completed >= retired.Fence)
            {
                var buffer = retired.Buffer;
                Com.Release(ref buffer);
            }
            else
            {
                state.Retired.Enqueue(retired);
            }
        }
    }

    // A temporary buffer used by the calling thread's open list: released once the graphics queue passes that list's submission.
    private static void RetireAfterSubmit(Dx12Device d3d12, nint buffer) =>
        States.GetValue(d3d12, _ => new State()).Retired.Enqueue((buffer, d3d12.Graphics.Fence.LastSignaled + 1 + (ulong)Environment.ProcessorCount));

    // ----- Barriers -----

    /// <summary>The texture is sampled next: ShaderResource, unless it rests in SharedRead (both queues read it) or is already there.</summary>
    public static void Read(GpuDevice gpu, GpuTexture? texture)
    {
        if (texture?.Dx12 is { } t && t.Usage is not (Dx12Usage.ShaderResource or Dx12Usage.SharedRead))
            t.Use(List(gpu), Dx12Usage.ShaderResource);
    }

    /// <summary>The texture is drawn into next.</summary>
    public static void Target(GpuDevice gpu, GpuTexture texture) => texture.Use(List(gpu), Dx12Usage.RenderTarget);

    /// <summary>The texture is a copy source next (a SharedRead texture already is one).</summary>
    public static void CopySource(GpuDevice gpu, GpuTexture texture)
    {
        if (texture.Dx12 is { } t && t.Usage is not (Dx12Usage.CopySource or Dx12Usage.SharedRead))
            t.Use(List(gpu), Dx12Usage.CopySource);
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
    /// already be readable: <see cref="Read"/>) inside a DX12 render pass that preserves the target (Dx12Passes.DrawPorted's model, with a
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
        var opened = list.BeginRenderPass(target.RtvHandle, D3D12Native.RenderPassBeginPreserve, D3D12Native.RenderPassEndPreserve);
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
        var clip = scissor ?? (0, 0, width, height);
        var rect = new Rect12 { Left = clip.Left, Top = clip.Top, Right = clip.Right, Bottom = clip.Bottom };
        commands.RSSetScissorRects(1, &rect);
        commands.IASetPrimitiveTopology(strip ? D3D12Native.TopologyTriangleStrip : D3D12Native.TopologyTriangleList);
        list.Draw(vertices != 0 ? vertices : strip ? 4u : 3u);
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

    /// <summary>A committed buffer in an UPLOAD heap (GENERIC_READ) of at least <paramref name="bytes"/>; the caller writes it through Map.</summary>
    private static nint UploadBuffer(Dx12Device d3d12, ulong bytes)
    {
        var desc = D3D12Native.Buffer(Math.Max(bytes, 256UL));
        Com.Check(d3d12.Device.CreateCommittedResource(D3D12Native.Heap(D3D12Native.HeapTypeUpload), D3D12Native.HeapFlagNone, desc, D3D12Native.StateGenericRead, null, out var buffer),
            "CreateCommittedResource (upload)");
        return buffer;
    }

    /// <summary>
    /// Records an upload of <paramref name="rows"/> rows of <paramref name="rowBytes"/> (per slice, <paramref name="slices"/> deep) from
    /// <paramref name="data"/> (rows <paramref name="pitch"/> apart) into subresource <paramref name="subresource"/> of
    /// <paramref name="resource"/> (desc <paramref name="desc"/>, already a copy destination). Visible to work submitted after it.
    /// </summary>
    public static void UploadRows(GpuDevice gpu, nint resource, in ResourceDesc desc, uint subresource, ReadOnlySpan<byte> data, int pitch, int rowBytes, int rows, int slices = 1)
    {
        var d3d12 = Dx12(gpu);
        PlacedSubresourceFootprint footprint;
        ulong total;
        d3d12.Device.GetCopyableFootprints(desc, subresource, 1, 0, &footprint, null, null, &total);
        var buffer = UploadBuffer(d3d12, total);
        try
        {
            Com.Check(new D3D12ResourceRef(buffer).Map(true, out var mapped), "Map (upload)");
            var copy = Math.Min(rowBytes, (int)footprint.RowPitch);
            for (var z = 0; z < Math.Max(slices, 1); z++)
            {
                for (var y = 0; y < rows; y++)
                {
                    var from = (z * rows + y) * pitch;
                    if (from + copy > data.Length)
                        break;
                    data.Slice(from, copy).CopyTo(new Span<byte>((byte*)mapped + (long)footprint.RowPitch * (z * footprint.Height + y), copy));
                }
            }

            new D3D12ResourceRef(buffer).Unmap();
        }
        catch
        {
            Com.Release(ref buffer);
            throw;
        }

        var list = List(gpu);
        var to = new TextureCopyLocation { Resource = resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = subresource };
        var from2 = new TextureCopyLocation
        {
            Resource = buffer,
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
        RetireAfterSubmit(d3d12, buffer);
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
        try
        {
            var list = List(gpu);
            CopySource(gpu, texture);
            t.CopyTo(list, buffer, subresource);
            Finish(gpu);
            CopyOut(buffer, footprint, destination, pitch, rowBytes, rows);
        }
        finally
        {
            Com.Release(ref buffer);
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
