using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Storage;

/// <summary>
/// The Video Scopes on the async compute queue (Scopes.hlsl): histogram, Luma Waveform, RGB Parade and Vectorscope of a decoded or
/// composited frame in one wave-intrinsic dispatch, counted into a 256 x 1029 R32_UINT table and read back as <see cref="ScopeCounts"/>
/// (the CPU's VideoScopes counts, level for level). The frame is read where it sits: the producer leaves it in
/// <see cref="Dx12Usage.SharedRead"/> (GENERIC_READ, enhanced barriers), so the graphics queue keeps compositing from it while the compute
/// queue counts (no transition, no copy, no ID3D10Multithread-style lock); the compute queue waits on the producer's fence on the GPU.
/// <para>Bindless devices with wave operations only (<see cref="Supported"/>); elsewhere the pane measures its paused capture on the CPU as
/// before. One measurement in flight; render-thread only.</para>
/// </summary>
internal sealed unsafe class Dx12Scopes : IDisposable
{
    public const string ClearEntry = "CSScopeClear", CountEntry = "CSScopeCount";

    /// <summary>Flags bit: the input is linear light (RGBA16F composite), encoded to sRGB before counting.</summary>
    public const uint LinearInput = 16;

    /// <summary>Flags bit: one atomic per pixel instead of the wave-aggregated adds (a driver whose wave intrinsics miscount: <see cref="PlainAtomics"/>).</summary>
    public const uint PlainAtomicsFlag = 32;

    /// <summary>Flags bit: count the shader's procedural test picture instead of the input (<see cref="SelfTest"/>).</summary>
    public const uint ProceduralFlag = 64;

    private const int SelfTestSide = 256;

    private readonly Dx12Device _gpu;
    private Dx12CommandList? _list;
    private Dx12Texture? _table;
    private nint _readback;
    private ulong _fence;
    private (int Width, int Height, ScopeSet Set) _pending;
    private int _dispatches;

    private Dx12Scopes(Dx12Device gpu) => _gpu = gpu;

    /// <summary>The device runs the scopes pass: bindless heap indexing, wave intrinsics and the compiled kernels.</summary>
    public static bool Supported(Dx12Device gpu) =>
        gpu.Capabilities.Bindless && gpu.Capabilities.WaveOps && DxilLibrary.Has(ClearEntry) && DxilLibrary.Has(CountEntry);

    /// <summary>Async-compute dispatches recorded so far (ControlBlock.AsyncComputeDispatches counts them per frame).</summary>
    public int Dispatches => Volatile.Read(ref _dispatches);

    /// <summary>Counts with one atomic per pixel (no wave aggregation): set when <see cref="SelfTest"/> finds the wave path miscounting.</summary>
    public bool PlainAtomics { get; set; }

    /// <summary>True while a measurement is submitted and not yet read.</summary>
    public bool Busy => _fence != 0;

    /// <summary>The engine on <paramref name="gpu"/>'s compute queue; null where the device cannot run it.</summary>
    public static Dx12Scopes? Create(Dx12Device gpu)
    {
        if (!Supported(gpu))
            return null;
        var scopes = new Dx12Scopes(gpu);
        try
        {
            scopes._list = Dx12CommandList.Create(gpu, gpu.Compute, "Scopes");
            scopes._table = Dx12Texture.Create(gpu, ScopeCounts.PackedColumns, ScopeCounts.PackedRows, Dxgi12Format.R32Uint,
                D3D12.ResourceFlagAllowUnorderedAccess, Dx12Usage.UnorderedAccess, "HandPeg scopes table");
            var (_, bytes) = scopes._table.Footprint();
            Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(bytes),
                D3D12.StateCopyDest, null, out scopes._readback), "CreateCommittedResource (scopes readback)");
            D3D12.Name(scopes._readback, "HandPeg scopes readback");
            scopes.SelfTest();
            return scopes;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            scopes.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Counts the shader's procedural picture with the wave-aggregated adds and with one atomic per pixel and compares the tables: a driver
    /// whose wave intrinsics miscount (WaveMatch under divergence) gets <see cref="PlainAtomics"/>, exact at some cost in atomics. Run once
    /// by <see cref="Create"/>; returns false (and leaves PlainAtomics set) when the two differ or the test did not finish.
    /// </summary>
    public bool SelfTest()
    {
        PlainAtomics = false;
        var wave = Measure(ProceduralFlag);
        var plain = Measure(ProceduralFlag | PlainAtomicsFlag);
        var agree = wave is not null && plain is not null && wave.AsSpan().SequenceEqual(plain);
        PlainAtomics = !agree;
        SelfTestAgreed = agree;
        GpuNativeBreadcrumbs.Mark("D3D12", agree ? "scopes: wave-aggregated counts verified" : "scopes: wave counts differ, one atomic per pixel");
        return agree;
    }

    /// <summary>Whether <see cref="SelfTest"/> found the wave-aggregated counts exact.</summary>
    public bool SelfTestAgreed { get; private set; }

    private uint[]? Measure(uint flags)
    {
        if (!Record(Dx12Bindless.NullTexture2D, SelfTestSide, SelfTestSide, (uint)ScopeSet.All | flags, null, 0))
            return null;
        if (!_gpu.Compute.Fence.Wait(_fence, 2000))
            return null;
        _fence = 0;
        var resource = new D3D12ResourceRef(_readback);
        if (resource.Map(writeOnly: false, out var data) < 0)
            return null;
        try
        {
            return new ReadOnlySpan<uint>(data, ScopeCounts.PackedCount).ToArray();
        }
        finally
        {
            resource.Unmap();
        }
    }

    /// <summary>
    /// Measures the frame at SRV <paramref name="frameSrv"/> (width x height, in SharedRead) once <paramref name="producer"/> reaches
    /// <paramref name="producerValue"/> (a GPU wait; 0 for none). False when a measurement is still in flight or nothing is asked.
    /// </summary>
    public bool Submit(uint frameSrv, int width, int height, ScopeSet set, bool linear, Dx12Fence? producer, ulong producerValue)
    {
        if ((set & ScopeSet.All) == 0)
            return false;
        var flags = (uint)(set & ScopeSet.All) | (linear ? LinearInput : 0) | (PlainAtomics ? PlainAtomicsFlag : 0);
        if (!Record(frameSrv, width, height, flags, producer, producerValue))
            return false;
        _pending = (width, height, set);
        return true;
    }

    // Records and submits the clear, the count and the readback copy.
    private bool Record(uint frameSrv, int width, int height, uint flags, Dx12Fence? producer, ulong producerValue)
    {
        if (_fence != 0 || _list is null || _table is null || width <= 0 || height <= 0)
            return false;

        var indices = stackalloc uint[(int)Dx12RootSignatures.DrawIndexCount];
        indices[0] = frameSrv;
        indices[1] = _table.Uav;
        indices[4] = (uint)width;
        indices[5] = (uint)height;
        indices[6] = flags;

        _list.Begin();
        _table.Use(_list, Dx12Usage.UnorderedAccess);
        _list.List.SetComputeRootSignature(_gpu.Pipelines.RootSignature);
        _list.List.SetComputeRoot32BitConstants(Dx12RootSignatures.DrawIndices, Dx12RootSignatures.DrawIndexCount, indices, 0);
        _list.List.SetPipelineState(_gpu.Pipelines.Compute(ClearEntry + "|standard", ClearEntry));
        _list.Dispatch((uint)(ScopeCounts.PackedCount + 63) / 64, 1);
        _list.UavBarrier(_table.Resource);
        _list.List.SetPipelineState(_gpu.Pipelines.Compute(CountEntry + "|standard", CountEntry));
        _list.Dispatch((uint)(width + 7) / 8, (uint)(height + 7) / 8);
        _table.Use(_list, Dx12Usage.CopySource);
        _table.CopyTo(_list, _readback);

        if (producer is not null && producerValue != 0)
            _gpu.Compute.GpuWait(producer, producerValue);
        _fence = _list.Submit();
        Interlocked.Add(ref _dispatches, 2);
        return true;
    }

    /// <summary>The finished measurement, without blocking: null while it runs (or when none was submitted).</summary>
    public ScopeCounts? TryRead() => _fence != 0 && _gpu.Compute.IsDone(_fence) ? Collect() : null;

    /// <summary>The measurement, waiting up to <paramref name="timeoutMilliseconds"/> for it (a paused frame's scopes); null on time-out.</summary>
    public ScopeCounts? Read(int timeoutMilliseconds)
    {
        if (_fence == 0 || !_gpu.Compute.Fence.Wait(_fence, timeoutMilliseconds))
            return null;
        return Collect();
    }

    private ScopeCounts? Collect()
    {
        _fence = 0;
        var resource = new D3D12ResourceRef(_readback);
        if (resource.Map(writeOnly: false, out var data) < 0)
            return null;
        try
        {
            // Rows of 256 counts are 1024 bytes: already the 256-byte footprint pitch, so the buffer is the packed table as-is.
            return ScopeCounts.FromPacked(new ReadOnlySpan<uint>(data, ScopeCounts.PackedCount), _pending.Width, _pending.Height, _pending.Set);
        }
        finally
        {
            resource.Unmap();
        }
    }

    public void Dispose()
    {
        if (_fence != 0)
        {
            try
            {
                _gpu.Compute.Fence.Wait(_fence, 2000);
            }
            catch (GpuException)
            {
            }

            _fence = 0;
        }

        _table?.Dispose();
        _table = null;
        Com.Release(ref _readback);
        _list?.Dispose();
        _list = null;
    }
}
