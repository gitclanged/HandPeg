using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.Native;
using HandPegApp.Models.Effects;
using Float4 = System.Numerics.Vector4;

namespace HandPegApp.Compositor.Dx12;

// ----- The D3D12 compositor's passes (Pass 6.0A, lane L1): the hosts of Shaders\Dx12\*.hlsl and of the ported Shader Model 5 passes -----
//
// Every pass runs under the standard root signature (Dx12RootSignatures): b0 a root CBV from the upload ring, b1 sixteen root constants
// (Dx12DrawIndices for the new kernels; PortedSlots, tN's heap index in constant N, for the ported passes: Common.hlsli), the bindless
// heap indexed directly. All of it needs a bindless device (Shader Model 6.6, binding tier 3: Dx12Capabilities.Bindless), which every
// DXIL blob of the build targets; the callers check Supported first. Pipelines come from the disk ID3D12PipelineLibrary
// (Dx12PipelineCache), keyed by entry and state, so a second start compiles none of them.

/// <summary>The stages of the fused look megakernel (Look.hlsl LOOK_*): each a bit, so one pipeline serves every look.</summary>
[Flags]
internal enum LookStage : uint
{
    None = 0,

    /// <summary>The source is NV12 / P010 planes (Input luma, Aux chroma) converted by LookConstants.YuvRow0..2.</summary>
    Yuv = 0x1,

    /// <summary>PQ (or HLG with <see cref="Hlg"/>) to SDR through the BT.2390 knee and BT.2020 to BT.709.</summary>
    ToneMap = 0x2,
    Grade = 0x4,
    Lut = 0x8,
    Curve = 0x10,
    Vignette = 0x20,
    Grain = 0x40,
    Key = 0x80,

    /// <summary>Write linear light (the SPD pyramid's and Liquid Glass's backdrop input) instead of the compositor's gamma-encoded values.</summary>
    LinearOut = 0x100,
    TenBit = 0x200,
    Hlg = 0x400,

    /// <summary>An RGBA source holds premultiplied alpha (a working texture), unpremultiplied before the stages.</summary>
    Premultiplied = 0x800,
}

/// <summary>The sixteen root constants of a new kernel (Bindless.hlsli HpDrawIndices), field for field.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Dx12DrawIndices
{
    public uint Input, Output, Aux, Layer, Width, Height, Flags, Mip;
    public Float4 Values;
    public uint MoreX, MoreY, MoreZ, MoreW;

    public static Dx12DrawIndices Of(uint input, uint output, int width, int height) => new()
    {
        Input = input,
        Output = output,
        Aux = Dx12Bindless.NullTexture2D,
        Layer = 0,
        Width = (uint)Math.Max(width, 1),
        Height = (uint)Math.Max(height, 1),
        Mip = 0,
    };
}

/// <summary>
/// The sixteen root constants of a ported Shader Model 5 pass (Common.hlsli PortedSlots): constant N is the heap index of what register tN
/// read under D3D11. Unset slots are the null views (0 reads as an unbound D3D11 slot; t2 the null Texture3D).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PortedSlots
{
    public fixed uint Srv[16];

    public static PortedSlots Empty
    {
        get
        {
            var slots = default(PortedSlots);
            slots.Srv[2] = Dx12Bindless.NullTexture3D;
            return slots;
        }
    }

    /// <summary>t0 the pass input, t1 the auxiliary texture (both optional).</summary>
    public static PortedSlots Of(uint input, uint aux = Dx12Bindless.NullTexture2D)
    {
        var slots = Empty;
        slots.Srv[0] = input;
        slots.Srv[1] = aux;
        return slots;
    }
}

/// <summary>LookConstants (Look.hlsl, b0): fourteen float4 registers, 224 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct LookConstants
{
    public Float4 YuvRow0, YuvRow1, YuvRow2, UvRect, Tone, Lift, Gamma, Gain, Contrast, Vignette, Grain, KeyColor, KeyShape, LutDomain;

    /// <summary>
    /// Every stage neutral (an enabled stage with these values changes no pixel), the whole source, full opacity. Grade and Vignette hold
    /// PSColorGrade's and PSVignette's packets (Look.hlsl): contrast 1, gamma 1, no channel balance, saturation 1; no lens angle, round.
    /// </summary>
    public static LookConstants Neutral => new()
    {
        YuvRow0 = new(1, 0, 0, 0),
        YuvRow1 = new(0, 1, 0, 0),
        YuvRow2 = new(0, 0, 1, 0),
        UvRect = new(0, 0, 1, 1),
        Tone = new(1000, 203, 0, 0.75f),
        Lift = default,
        Gamma = new(1, 0, 0, 0),
        Gain = new(1, 1, 1, 1),
        Contrast = new(1, 0.18f, 1, 1),
        Vignette = new(0, 100, 0, 0),
        Grain = default,
        KeyColor = default,
        KeyShape = new(0.1f, 0, 1, 1),
        LutDomain = new(33, 1f / 33, 0, 0),
    };

    /// <summary>Copies a PassConstants YUV matrix (SceneRenderer's per-source rows) into the kernel's.</summary>
    public void Yuv(in PassConstants pass)
    {
        YuvRow0 = new(pass.YuvRow0.X, pass.YuvRow0.Y, pass.YuvRow0.Z, pass.YuvRow0.W);
        YuvRow1 = new(pass.YuvRow1.X, pass.YuvRow1.Y, pass.YuvRow1.Z, pass.YuvRow1.W);
        YuvRow2 = new(pass.YuvRow2.X, pass.YuvRow2.Y, pass.YuvRow2.Z, pass.YuvRow2.W);
    }
}

/// <summary>SpdConstants (Spd.hlsl, b0): the twelve mip UAVs, the mip count, the group count, the counter buffer and the groups across.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SpdConstants
{
    public fixed uint MipUavs[12];
    public uint MipCount, GroupCount, CounterUav, GroupsX;
}

/// <summary>The compute and render-pass hosts of the D3D12 compositor's kernels.</summary>
internal static unsafe class Dx12Passes
{
    /// <summary>Spatial.hlsl's tile sizes and reaches (TILE, HALO, LINE, LINE_HALO).</summary>
    public const int Tile = 16, TileReach = 8, Line = 128, LineReach = 64;

    /// <summary>Spd.hlsl: mips one dispatch writes below mip 0, and the largest mip 0 its tail covers (64 x 64 groups of 64 texels).</summary>
    public const int SpdMaxMips = 12, SpdMaxSide = 4096;

    private const uint SpatialGaussian = 1, SpdBright = 1, HalationRed = 1;

    /// <summary>True when the device runs the D3D12 compositor's DXIL (bindless Shader Model 6.6).</summary>
    public static bool Supported(Dx12Device gpu) => gpu.Capabilities.Bindless;

    private static readonly ConditionalWeakTable<Dx12Device, StrongBox<bool>> TypedLoads = new();

    /// <summary>
    /// D3D12_FEATURE_DATA_D3D12_OPTIONS.TypedUAVLoadAdditionalFormats: typed UAV loads of RGBA16F (in-place corner feather, the sparse
    /// tile over); probed once per device.
    /// </summary>
    public static bool TypedUavLoads(Dx12Device gpu) => TypedLoads.GetValue(gpu, device =>
    {
        var options = default(FeatureDataOptions);
        return new StrongBox<bool>(device.Device.CheckFeatureSupport(D3D12.FeatureOptions, ref options) >= 0 && options.TypedUavLoadAdditionalFormats != 0);
    }).Value;

    // ----- Dispatch -----

    /// <summary>Runs compute entry <paramref name="entry"/> with its root constants and, when non-zero, the root CBV at <paramref name="constants"/>.</summary>
    public static void Dispatch(Dx12Device gpu, Dx12CommandList list, string entry, in Dx12DrawIndices draw, ulong constants, uint groupsX, uint groupsY, uint groupsZ = 1)
    {
        var state = gpu.Pipelines.Standard(entry);
        var commands = list.List;
        commands.SetComputeRootSignature(gpu.Pipelines.RootSignature);
        commands.SetPipelineState(state);
        if (constants != 0)
            commands.SetComputeRootConstantBufferView(Dx12RootSignatures.PassConstants, constants);
        fixed (Dx12DrawIndices* indices = &draw)
            commands.SetComputeRoot32BitConstants(Dx12RootSignatures.DrawIndices, Dx12RootSignatures.DrawIndexCount, indices, 0);
        list.Dispatch(Math.Max(groupsX, 1), Math.Max(groupsY, 1), Math.Max(groupsZ, 1));
    }

    private static uint Groups(int pixels, int per) => (uint)((Math.Max(pixels, 1) + per - 1) / per);

    // ----- The fused look megakernel -----

    /// <summary>
    /// One dispatch from a source (RGBA SRV, or NV12 / P010 luma and chroma SRVs with <see cref="LookStage.Yuv"/>) to the UAV
    /// <paramref name="output"/> (width x height, RGBA16F) through every stage in <paramref name="stages"/>. The source must be readable
    /// (ShaderResource or SharedRead) and the output in UnorderedAccess. <paramref name="lut"/> is a Texture3D SRV, <paramref name="curve"/>
    /// a 256 x 1 SRV; <paramref name="seed"/> changes the grain every frame.
    /// </summary>
    public static bool Look(Dx12Device gpu, Dx12CommandList list, in LookConstants look, LookStage stages, uint source, uint chroma, uint output,
        int width, int height, uint lut = Dx12Bindless.NullTexture3D, uint curve = Dx12Bindless.NullTexture2D, uint seed = 0)
    {
        if (!Supported(gpu))
            return false;
        var draw = Dx12DrawIndices.Of(source, output, width, height);
        draw.Aux = (stages & LookStage.Yuv) != 0 ? chroma : Dx12Bindless.NullTexture2D;
        draw.Flags = (uint)stages;
        (draw.MoreX, draw.MoreY, draw.MoreZ) = (lut, curve, seed);
        var constants = gpu.Upload.Constants(look);
        Dispatch(gpu, list, "CSLook", draw, constants.Gpu, Groups(width, 8), Groups(height, 8));
        return true;
    }

    // ----- Groupshared spatial kernels -----

    /// <summary>The dispatches <see cref="Blur"/> issues for <paramref name="radius"/>: one tiled pass, else two line passes (review F13).</summary>
    public static int BlurDispatches(float radius) => Math.Clamp(radius, 0, LineReach) <= TileReach ? 1 : 2;

    /// <summary>
    /// Box (or Gaussian) blur of <paramref name="source"/> into <paramref name="output"/> (both width x height): radius &lt;= 8 in one
    /// dispatch of 16 x 16 tiles (both directions on chip), &lt;= 64 as two line passes through a transient texture of the frame's heap
    /// (aliased once returned). Larger radii belong on a mip of the SPD pyramid. The source must be readable, the output in UnorderedAccess.
    /// </summary>
    public static bool Blur(Dx12Device gpu, Dx12CommandList list, uint source, uint output, int width, int height, float radius, bool gaussian)
    {
        if (!Supported(gpu))
            return false;
        radius = Math.Clamp(radius, 0, LineReach);
        var draw = Dx12DrawIndices.Of(source, output, width, height);
        draw.Values = new Float4(radius, 0, 0, 0);
        draw.Flags = gaussian ? SpatialGaussian : 0;
        if (radius <= TileReach)
        {
            Dispatch(gpu, list, "CSBlurTile", draw, 0, Groups(width, Tile), Groups(height, Tile));
            return true;
        }

        var between = gpu.Transient.Rent(width, height);
        gpu.Transient.Activate(list, between, Dx12Usage.UnorderedAccess);
        draw.Output = between.Uav;
        Dispatch(gpu, list, "CSBlurLineX", draw, 0, Groups(width, Line), (uint)Math.Max(height, 1));
        Dx12TransientHeap.Use(list, between, Dx12Usage.ShaderResource);
        draw.Input = between.Srv;
        draw.Output = output;
        Dispatch(gpu, list, "CSBlurLineY", draw, 0, Groups(height, Line), (uint)Math.Max(width, 1));
        gpu.Transient.Return(between, Dx12Usage.ShaderResource);
        return true;
    }

    /// <summary>Unsharp mask (PSSharpen's luma-only formula) with its box blur on chip: strength 0..1, threshold in 8-bit luma levels, box radius 1..4.</summary>
    public static bool Sharpen(Dx12Device gpu, Dx12CommandList list, uint source, uint output, int width, int height, float strength, float threshold, int boxRadius)
    {
        if (!Supported(gpu))
            return false;
        var draw = Dx12DrawIndices.Of(source, output, width, height);
        draw.Values = new Float4(strength, threshold, Math.Clamp(boxRadius, 1, 4), 0);
        Dispatch(gpu, list, "CSSharpenTile", draw, 0, Groups(width, Tile), Groups(height, Tile));
        return true;
    }

    /// <summary>
    /// Rounded corners and edge feather (texels). In place on <paramref name="target"/> (UAV) where the device loads RGBA16F through UAVs,
    /// visiting only the edge tiles; else from <paramref name="source"/> into <paramref name="target"/>, every pixel. True when the result is
    /// in <paramref name="target"/>.
    /// </summary>
    public static bool CornerFeather(Dx12Device gpu, Dx12CommandList list, uint source, uint target, int width, int height, float corner, float feather, bool inPlace)
    {
        if (!Supported(gpu))
            return false;
        var draw = Dx12DrawIndices.Of(source, target, width, height);
        draw.Values = new Float4(Math.Max(corner, 0), Math.Max(feather, 0), 0, 0);
        var entry = inPlace && TypedUavLoads(gpu) ? "CSCornerFeatherTile" : "CSCornerFeatherCopy";
        if (inPlace && entry == "CSCornerFeatherCopy")
            return false; // the caller keeps a copy path: in place needs typed UAV loads
        Dispatch(gpu, list, entry, draw, 0, Groups(width, Tile), Groups(height, Tile));
        return true;
    }

    // ----- Pass 6.0A5 B2: the live frame graph's fused plans (SceneRenderer.Fused.cs runs them) -----
    //
    // Each plan turns an effect packet into its kernel's arguments exactly as the ported pass reads it (RunEffect, Effects.hlsl), and
    // declines (zero) where the kernel cannot reproduce that pass, so the ported pass draws it: gpu-scene-differential holds both paths to
    // parity (HANDPEG_FUSED_KERNELS).

    /// <summary>
    /// Corner Feather (PSCornerFeather): the corner radius and the feather ramp in texels of a <paramref name="width"/> x
    /// <paramref name="height"/> work texture at <paramref name="pixelScale"/> (output pixels per canvas pixel); (0, 0) changes nothing.
    /// </summary>
    public static (float Corner, float Feather) CornerFeatherOf(in GpuEffectPacket packet, int width, int height, float pixelScale)
    {
        float shorter = Math.Min(width, height);
        var limit = MathF.Max(MathF.Floor(shorter / 2) - 1, 1);
        var corner = MathF.Min(MathF.Round(Math.Clamp(packet.P0, 0, 50) / 100 * shorter), limit);
        var feather = packet.P1 > 0.5f ? Math.Clamp(MathF.Round(packet.P2 * pixelScale), 1, limit) : 0;
        return (corner, feather);
    }

    /// <summary>
    /// Box Blur (RunEffect's FFmpeg boxblur semantics): the radius and the passes of <see cref="Blur"/> (box) that reproduce its separable
    /// PSBoxBlur passes, where the horizontal and vertical radii agree and fit <see cref="LineReach"/>; (0, 0) otherwise (the ported passes
    /// draw it). Dim (P3) stays the caller's pass after the blur.
    /// </summary>
    public static (float Radius, int Passes) BoxBlurOf(in GpuEffectPacket packet, float pxScale1080, int width, int height)
    {
        var radiusPx = Math.Clamp(packet.P0, 0, 50);
        if (radiusPx < 0.05f)
            return (0, 0);
        var passes = packet.P1 >= 1 ? (int)MathF.Round(Math.Clamp(packet.P1, 1, 4)) : 2;
        var frameWidth = (int)MathF.Round(pxScale1080 * 1080);
        var (across, down) = EffectRegistry.BlurSizes(radiusPx, packet.P2 > 0 ? packet.P2 : 1, passes, frameWidth, width, height);
        if (across <= 0 || down <= 0 || across != down || across > LineReach)
            return (0, 0);
        return (across, passes);
    }

    /// <summary>
    /// Sharpen (PSSharpen over BlurCopy's box): <see cref="Sharpen"/>'s strength (P0), threshold (P2, 8-bit luma levels) and box radius
    /// where the effect's box fits the tile (1..4 texels); radius 0 otherwise (the ported passes draw it, or nothing changes).
    /// </summary>
    public static (float Strength, float Threshold, int Radius) SharpenOf(in GpuEffectPacket packet, float pxScale1080, int width, int height)
    {
        if (packet.P0 < 0.005f)
            return (0, 0, 0);
        var frameWidth = (int)MathF.Round(pxScale1080 * 1080);
        var radius = EffectRegistry.SharpenBox(packet.P1 > 0 ? packet.P1 : EffectRegistry.SharpenDefaultRadius, frameWidth, width, height);
        return radius is >= 1 and <= 4 ? (packet.P0, packet.P2, radius) : (0, 0, 0);
    }

    // ----- Ported Shader Model 5 passes in DX12 render passes -----

    /// <summary>How a ported pass blends into its target (the D3D11 compositor's blend states).</summary>
    internal enum Blend
    {
        /// <summary>Overwrite (SetBlend(false)).</summary>
        None,

        /// <summary>Premultiplied over: ONE, INV_SRC_ALPHA (SetBlend(true)).</summary>
        Over,

        /// <summary>Additive: ONE, ONE (SetAdditive).</summary>
        Additive,
    }

    /// <summary>
    /// Draws a ported VS/PS pair (VSFull: 3 vertices, VSQuad: a 4-vertex strip) into <paramref name="rtv"/> (width x height, format
    /// <paramref name="format"/>) inside a DX12 render pass: a target wholly overwritten opens with DISCARD (<paramref name="discard"/>: a
    /// tile-based GPU such as Adreno never loads it from memory), one blended into opens with PRESERVE; the end always preserves. Without
    /// render passes the target is bound with OMSetRenderTargets. The target must be in RenderTarget.
    /// </summary>
    public static void DrawPorted(Dx12Device gpu, Dx12CommandList list, string vertex, string pixel, Blend blend, CpuDescriptor rtv, uint format, int width, int height,
        in PassConstants constants, in PortedSlots slots, bool discard, (int Left, int Top, int Right, int Bottom)? scissor = null)
    {
        var state = PortedState(gpu, vertex, pixel, blend, format);
        var commands = list.List;
        var clip = scissor ?? (0, 0, width, height);
        var opened = list.BeginRenderPass(rtv, BeginAccess(discard, blend, clip, width, height), D3D12.RenderPassEndPreserve);
        if (!opened)
        {
            list.FlushBarriers();
            var target = rtv;
            commands.OMSetRenderTargets(1, &target, 0, null);
        }

        commands.SetGraphicsRootSignature(gpu.Pipelines.RootSignature);
        commands.SetPipelineState(state);
        commands.SetGraphicsRootConstantBufferView(Dx12RootSignatures.PassConstants, gpu.Upload.Constants(constants).Gpu);
        fixed (PortedSlots* s = &slots)
            commands.SetGraphicsRoot32BitConstants(Dx12RootSignatures.DrawIndices, Dx12RootSignatures.DrawIndexCount, s->Srv, 0);
        var viewport = new Viewport12 { Width = width, Height = height, MaxDepth = 1 };
        commands.RSSetViewports(1, &viewport);
        var rect = new Rect12 { Left = clip.Left, Top = clip.Top, Right = clip.Right, Bottom = clip.Bottom };
        commands.RSSetScissorRects(1, &rect);
        var strip = vertex == "VSQuad" || vertex == "VSExploded";
        commands.IASetPrimitiveTopology(strip ? D3D12.TopologyTriangleStrip : D3D12.TopologyTriangleList);
        list.Draw(strip ? 4u : 3u);
        if (opened)
            list.EndRenderPass();
    }

    /// <summary>
    /// The render pass's beginning access for a ported draw: DISCARD leaves the whole target undefined (a tile-based GPU never loads it), so
    /// only an unblended draw that covers all of it may discard; a scissored one keeps what lies outside its rectangle (PRESERVE; Pass 6.0A3 L2).
    /// </summary>
    internal static uint BeginAccess(bool discard, Blend blend, (int Left, int Top, int Right, int Bottom) clip, int width, int height) =>
        discard && blend == Blend.None && clip.Left <= 0 && clip.Top <= 0 && clip.Right >= width && clip.Bottom >= height
            ? D3D12.RenderPassBeginDiscard
            : D3D12.RenderPassBeginPreserve;

    private static readonly ConditionalWeakTable<Dx12Device, Dictionary<(string, string, Blend, uint), nint>> PortedStates = new();

    // The pipeline of a ported pair, looked up before its description is built (the DXIL lookups are not free per draw); the states live
    // as long as the device's pipeline cache, which owns them.
    private static nint PortedState(Dx12Device gpu, string vertex, string pixel, Blend blend, uint format)
    {
        var states = PortedStates.GetValue(gpu, _ => []);
        lock (states)
        {
            if (states.TryGetValue((vertex, pixel, blend, format), out var known))
                return known;
            var made = gpu.Pipelines.Graphics(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{vertex}+{pixel}|{blend}|{format}"),
                PortedPipeline(gpu, vertex, pixel, blend, format));
            states[(vertex, pixel, blend, format)] = made;
            return made;
        }
    }

    private static GraphicsPipelineStateDesc PortedPipeline(Dx12Device gpu, string vertex, string pixel, Blend blend, uint format)
    {
        var native16 = gpu.Capabilities.Native16BitShaderOps;
        var desc = new GraphicsPipelineStateDesc
        {
            RootSignature = gpu.Pipelines.RootSignature,
            VS = DxilLibrary.Get(vertex, native16),
            PS = DxilLibrary.Get(pixel, native16),
            SampleMask = uint.MaxValue,
            PrimitiveTopologyType = D3D12.PrimitiveTopologyTypeTriangle,
            NumRenderTargets = 1,
            SampleCount = 1,
        };
        desc.RtvFormats[0] = format;
        desc.RasterizerState = new RasterizerDesc12 { FillMode = D3D12.FillSolid, CullMode = D3D12.CullNone, DepthClipEnable = 1 };
        desc.BlendState.RenderTarget[0] = blend switch
        {
            Blend.Over => Blending(D3D12.BlendOne, D3D12.BlendInvSrcAlpha),
            Blend.Additive => Blending(D3D12.BlendOne, D3D12.BlendOne),
            _ => new RenderTargetBlendDesc12 { LogicOp = D3D12.LogicOpNoop, RenderTargetWriteMask = (byte)D3D12.ColorWriteAll },
        };
        return desc;
    }

    private static RenderTargetBlendDesc12 Blending(uint source, uint destination) => new()
    {
        BlendEnable = 1,
        SrcBlend = source,
        DestBlend = destination,
        BlendOp = D3D12.BlendOpAdd,
        SrcBlendAlpha = source,
        DestBlendAlpha = destination,
        BlendOpAlpha = D3D12.BlendOpAdd,
        LogicOp = D3D12.LogicOpNoop,
        RenderTargetWriteMask = (byte)D3D12.ColorWriteAll,
    };

    // ----- Buffers and views the kernels need beyond Dx12Texture -----

    /// <summary>A default-heap buffer, UAV-capable, with a raw (RWByteAddressBuffer) UAV at a new persistent slot.</summary>
    internal static (nint Buffer, uint Uav) RawBuffer(Dx12Device gpu, ulong bytes, string name)
    {
        bytes = (Math.Max(bytes, 16) + 255) & ~255UL;
        var desc = D3D12.Buffer(bytes, D3D12.ResourceFlagAllowUnorderedAccess);
        Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone, desc, D3D12.StateCommon, null, out var buffer), "CreateCommittedResource " + name);
        D3D12.Name(buffer, name);
        uint uav;
        try
        {
            uav = gpu.Descriptors.AllocatePersistent();
        }
        catch
        {
            // Review F15: no slot, no buffer (the caller never sees it to free it).
            Com.Release(ref buffer);
            throw;
        }

        var view = new UnorderedAccessViewDesc12
        {
            Format = Dxgi12Format.R32Typeless,
            ViewDimension = D3D12.UavDimensionBuffer,
            BufferNumElements = (uint)(bytes / 4),
            BufferFlags = D3D12.BufferUavFlagRaw,
        };
        gpu.Device.CreateUnorderedAccessView(buffer, 0, &view, gpu.Descriptors.Cpu(uav));
        return (buffer, uav);
    }

    /// <summary>
    /// Resets a kernel buffer through its <paramref name="views"/> (Pass 6.0B3, review F2: ClearUnorderedAccessViewUint, a command of every
    /// direct and compute list, not an upload-ring copy), leaving it in ComputeUnorderedAccess with the clears ordered before the compute
    /// kernels that read it (review F16: a UAV barrier from the clear's sync to compute's, not every shading stage's). The kernels' buffers
    /// rest in Common between uses (buffers decay to COMMON after every ExecuteCommandLists anyway): each use starts here or with
    /// <see cref="Use"/> and ends with <see cref="Rest"/>, so the legacy states recorded always match the real ones.
    /// </summary>
    internal static void Reset(Dx12CommandList list, Dx12ClearViews views)
    {
        list.Buffer(views.Buffer, Dx12Usage.Common, Dx12Usage.ClearUnorderedAccess, bracketed: true);
        views.Clear(list);
        list.Buffer(views.Buffer, Dx12Usage.ClearUnorderedAccess, Dx12Usage.ComputeUnorderedAccess);
    }

    /// <summary>A resting buffer (Common) becomes <paramref name="usage"/> (a kernel's buffer: every use bracketed by Use or Reset and Rest).</summary>
    internal static void Use(Dx12CommandList list, nint buffer, Dx12Usage usage) => list.Buffer(buffer, Dx12Usage.Common, usage, bracketed: true);

    /// <summary>A buffer's use ends: back to Common.</summary>
    internal static void Rest(Dx12CommandList list, nint buffer, Dx12Usage usage) => list.Buffer(buffer, usage, Dx12Usage.Common);

    internal static void FreeRawBuffer(Dx12Device gpu, ref nint buffer, ref uint uav)
    {
        if (uav != 0)
            gpu.Descriptors.FreePersistent(uav);
        uav = 0;
        Com.Release(ref buffer);
    }

    /// <summary>A Texture2D SRV of mips [<paramref name="mostDetailed"/>, +<paramref name="levels"/>) of <paramref name="resource"/> at <paramref name="index"/>.</summary>
    internal static void WriteMipSrv(Dx12Device gpu, uint index, nint resource, uint format, uint mostDetailed, uint levels)
    {
        var desc = new ShaderResourceViewDesc12
        {
            Format = format,
            ViewDimension = D3D12.SrvDimensionTexture2D,
            Shader4ComponentMapping = D3D12.DefaultComponentMapping,
            Texture2DMostDetailedMip = mostDetailed,
            Texture2DMipLevels = levels,
        };
        gpu.Device.CreateShaderResourceView(resource, &desc, gpu.Descriptors.Cpu(index));
    }

    // ----- Bloom / Halation over the SPD pyramid -----

    /// <summary>
    /// Film Halation (red-led glow) or Bloom of <paramref name="picture"/> (premultiplied, gamma-encoded SRV) into <paramref name="output"/>
    /// (UAV), both width x height: the pyramid (built from the picture's linear, bright-passed copy) is gathered coarse to fine with a tent
    /// filter through transient textures, then added in linear light. <paramref name="tint"/> is linear RGB; <paramref name="spread"/> the
    /// share each coarser level adds (0..1).
    /// </summary>
    public static bool Glow(Dx12Device gpu, Dx12CommandList list, Dx12Pyramid pyramid, uint picture, uint output, int width, int height,
        float intensity, (float R, float G, float B) tint, float spread, bool halation)
    {
        if (!Supported(gpu) || pyramid.Levels == 0)
            return false;

        // Coarse to fine: up[n-1] = mip[n-1]; up[k] = mip[k] + tent(up[k+1]) * spread.
        var levels = pyramid.Levels;
        Dx12TransientTexture? coarser = null;
        for (var k = levels - 2; k >= 0; k--)
        {
            var (w, h) = pyramid.Size(k);
            var up = gpu.Transient.Rent(w, h);
            gpu.Transient.Activate(list, up, Dx12Usage.UnorderedAccess);
            var draw = Dx12DrawIndices.Of(coarser?.Srv ?? pyramid.MipSrv(k + 1), up.Uav, w, h);
            draw.Aux = pyramid.MipSrv(k);
            draw.Values = new Float4(Math.Clamp(spread, 0, 1), 0, 0, 0);
            Dispatch(gpu, list, "CSBloomUpsample", draw, 0, Groups(w, 8), Groups(h, 8));
            Dx12TransientHeap.Use(list, up, Dx12Usage.ShaderResource);
            if (coarser is not null)
                gpu.Transient.Return(coarser, Dx12Usage.ShaderResource);
            coarser = up;
        }

        var composite = Dx12DrawIndices.Of(picture, output, width, height);
        composite.Aux = coarser?.Srv ?? pyramid.MipSrv(0);
        composite.Values = new Float4(intensity, tint.R, tint.G, tint.B);
        composite.Flags = halation ? HalationRed : 0;
        Dispatch(gpu, list, "CSHalationComposite", composite, 0, Groups(width, 8), Groups(height, 8));
        if (coarser is not null)
            gpu.Transient.Return(coarser, Dx12Usage.ShaderResource);
        return true;
    }

    internal static uint SpdBrightFlag => SpdBright;
}

/// <summary>
/// A linear-FP16 mip pyramid built by one SPD dispatch (Spd.hlsl CSSpdDownsample): level k is mip k + 1 of its source (half its size and
/// down), each with an SRV and a UAV, plus the atomic counter and mip 6 buffer of SPD's tail. Kept across frames at a size (rebuilt only
/// when the source size changes); one per use (Bloom / Halation, Liquid Glass's backdrop through Dx12Bindless.LayerBackdrop).
/// </summary>
internal sealed unsafe class Dx12Pyramid : IDisposable
{
    private readonly Dx12Device _gpu;
    private readonly Dx12Retired _retired;
    private nint _texture, _counter;
    private uint _counterUav, _allSrv;

    // Review F2: the counter's first four words, cleared to 0 by ClearUnorderedAccessViewUint before a dispatch that reaches mip 6.
    private Dx12ClearViews? _counterClear;
    private readonly uint[] _srv = new uint[Dx12Passes.SpdMaxMips], _uav = new uint[Dx12Passes.SpdMaxMips];
    private (int Width, int Height) _source;
    private Dx12Usage _usage = Dx12Usage.Common;

    // The list the pyramid was last built into (its readers record into the same list after Build): a pyramid replaced at a new size is
    // freed only once that list has finished on the GPU.
    private Dx12CommandList? _lastList;

    public Dx12Pyramid(Dx12Device gpu) => (_gpu, _retired) = (gpu, new Dx12Retired(gpu));

    /// <summary>Replaced pyramids still waiting for the GPU (tests).</summary>
    internal int Retiring => _retired.Pending;

    /// <summary>Levels below the source (0 before the first build).</summary>
    public int Levels { get; private set; }

    /// <summary>The SRV of all levels (trilinear sampling across them: a frosted backdrop's fractional mip).</summary>
    public uint AllSrv => _allSrv;

    public nint Resource => _texture;

    /// <summary>The pyramid texture's description (level k is its subresource k).</summary>
    public ResourceDesc Desc { get; private set; }

    public uint MipSrv(int level) => _srv[Math.Clamp(level, 0, Math.Max(Levels - 1, 0))];

    public (int Width, int Height) Size(int level) => (Math.Max(_source.Width >> (level + 1), 1), Math.Max(_source.Height >> (level + 1), 1));

    /// <summary>
    /// Builds the pyramid of <paramref name="source"/> (a readable SRV, width x height, linear light) in one dispatch, bright-passed with a
    /// soft knee when <paramref name="bright"/>. Leaves it readable (ShaderResource). False on a device without bindless DXIL.
    /// </summary>
    public bool Build(Dx12CommandList list, uint source, int width, int height, bool bright, float threshold = 1, float knee = 0.5f)
    {
        if (!Dx12Passes.Supported(_gpu))
            return false;
        width = Math.Clamp(width, 2, 16384);
        height = Math.Clamp(height, 2, 16384);
        _retired.Collect();
        if (_texture == 0 || _source != (width, height))
            Make(width, height);
        _lastList = list;

        // The tail (mips 7..12) only where every 64 x 64 group fits SPD's 64 x 64 mip 6 (sources up to 4096 a side).
        var groupsX = (uint)((width + 63) / 64);
        var groupsY = (uint)((height + 63) / 64);
        var mips = width <= Dx12Passes.SpdMaxSide && height <= Dx12Passes.SpdMaxSide ? Levels : Math.Min(Levels, 6);
        var constants = default(SpdConstants);
        for (var i = 0; i < Levels; i++)
            constants.MipUavs[i] = _uav[i];
        for (var i = Levels; i < Dx12Passes.SpdMaxMips; i++)
            constants.MipUavs[i] = Dx12Bindless.NullRwTexture2D;
        constants.MipCount = (uint)mips;
        constants.GroupCount = groupsX * groupsY;
        constants.CounterUav = _counterUav;
        constants.GroupsX = groupsX;

        list.Texture(_texture, _usage, Dx12Usage.UnorderedAccess, discard: _usage == Dx12Usage.Common);
        _usage = Dx12Usage.UnorderedAccess;
        if (mips > 6)
            Dx12Passes.Reset(list, _counterClear!);
        var draw = Dx12DrawIndices.Of(source, Dx12Bindless.NullRwTexture2D, width, height);
        draw.Flags = bright ? Dx12Passes.SpdBrightFlag : 0;
        draw.Values = new System.Numerics.Vector4(threshold, knee, 0, 0);
        Dx12Passes.Dispatch(_gpu, list, "CSSpdDownsample", draw, _gpu.Upload.Constants(constants).Gpu, groupsX, groupsY);
        if (mips > 6)
            Dx12Passes.Rest(list, _counter, Dx12Usage.ComputeUnorderedAccess);
        list.Texture(_texture, Dx12Usage.UnorderedAccess, Dx12Usage.ShaderResource);
        _usage = Dx12Usage.ShaderResource;
        return true;
    }

    private void Make(int width, int height)
    {
        Retire();
        _source = (width, height);

        // Only the levels Build's dispatch writes: past 4096 a side SPD stops at mip 6 (no tail), so no unwritten level is allocated or sampled.
        var maxMips = width <= Dx12Passes.SpdMaxSide && height <= Dx12Passes.SpdMaxSide ? Dx12Passes.SpdMaxMips : 6;
        var levels = 0;
        for (var side = Math.Max(width, height) >> 1; side >= 1 && levels < maxMips; side >>= 1)
            levels++;
        Levels = Math.Max(levels, 1);
        var format = Dxgi12Format.R16G16B16A16Float;
        var desc = D3D12.Texture2D(Math.Max(width >> 1, 1), Math.Max(height >> 1, 1), format, D3D12.ResourceFlagAllowUnorderedAccess, mipLevels: (ushort)Levels);
        Desc = desc;
        _gpu.CountTexture();
        int hr;
        if (_gpu.Capabilities.EnhancedBarriers)
        {
            hr = new D3D12DeviceRef(_gpu.Device10Pointer).CreateCommittedResource3(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone, ResourceDesc1.From(desc),
                D3D12.LayoutCommon, null, out _texture);
        }
        else
        {
            hr = _gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone, desc, D3D12.StateCommon, null, out _texture);
        }

        Com.Check(hr, "CreateCommittedResource (SPD pyramid)");
        D3D12.Name(_texture, "HandPeg SPD pyramid");
        _usage = Dx12Usage.Common;
        var descriptors = _gpu.Descriptors;
        for (var i = 0; i < Levels; i++)
        {
            _srv[i] = descriptors.AllocatePersistent();
            Dx12Passes.WriteMipSrv(_gpu, _srv[i], _texture, format, (uint)i, 1);
            _uav[i] = descriptors.AllocatePersistent();
            descriptors.WriteTexture2DUav(_uav[i], _texture, format, (uint)i);
        }

        _allSrv = descriptors.AllocatePersistent();
        Dx12Passes.WriteMipSrv(_gpu, _allSrv, _texture, format, 0, (uint)Levels);

        // The counter (byte 0) and each group's mip 6 texel (byte 16 on, 16 bytes each, 64 x 64 groups at most).
        (_counter, _counterUav) = Dx12Passes.RawBuffer(_gpu, 16 + 64 * 64 * 16, "HandPeg SPD counter");
        _counterClear = new Dx12ClearViews(_gpu, _counter, (0, 4, 0));
    }

    // The pyramid at its old size (texture, SPD counter, every view) to the retirement list: a frame in flight, or this list earlier in the
    // frame, may still read it (F6). Fields are cleared before Retire can throw (it collects: device lost), so each object has one owner.
    private void Retire()
    {
        if (_texture == 0 && _counter == 0 && _allSrv == 0 && Levels == 0)
            return;
        var detached = _counterClear?.Detach();
        _counterClear = null;
        var clearHeap = detached?.Heap ?? 0;
        var clearSlots = detached?.Slots ?? [];
        var slots = new uint[2 * Levels + 2 + clearSlots.Length];
        for (var i = 0; i < Levels; i++)
            (slots[2 * i], slots[2 * i + 1]) = (_srv[i], _uav[i]);
        (slots[2 * Levels], slots[2 * Levels + 1]) = (_allSrv, _counterUav);
        clearSlots.CopyTo(slots, 2 * Levels + 2);
        nint[] resources = clearHeap != 0 ? [_texture, _counter, clearHeap] : [_texture, _counter];
        Array.Clear(_srv);
        Array.Clear(_uav);
        (_texture, _counter, _allSrv, _counterUav, Levels) = (0, 0, 0, 0, 0);
        _retired.Retire(_lastList, resources, slots);
    }

    private void Release()
    {
        var descriptors = _gpu.Descriptors;
        for (var i = 0; i < Levels; i++)
        {
            descriptors.FreePersistent(_srv[i]);
            descriptors.FreePersistent(_uav[i]);
            _srv[i] = _uav[i] = 0;
        }

        if (_allSrv != 0)
            descriptors.FreePersistent(_allSrv);
        _allSrv = 0;
        Levels = 0;
        _counterClear?.Dispose();
        _counterClear = null;
        Dx12Passes.FreeRawBuffer(_gpu, ref _counter, ref _counterUav);
        Com.Release(ref _texture);
    }

    /// <summary>Frees the pyramid, retired ones too; call once no frame in flight reads it (after the graphics queue's fence passed its last use).</summary>
    public void Dispose()
    {
        Release();
        _retired.Dispose();
    }
}

/// <summary>
/// GPU-driven sparse compositing (TileCull.hlsl): a classify dispatch lists the 16 x 16 tiles of a layer with visible alpha and counts
/// them into D3D12_DISPATCH_ARGUMENTS; ExecuteIndirect then runs one group per listed tile, so a mostly transparent HUD cutout, mask or
/// caption costs its visible tiles only, and the CPU never reads the count. For 1:1 unrotated placements on devices with typed UAV loads of
/// RGBA16F; everything else composites through the graphics path.
/// </summary>
internal sealed unsafe class Dx12SparseOver : IDisposable
{
    // D3D12_INDIRECT_ARGUMENT_TYPE_DISPATCH, and D3D12_INDIRECT_ARGUMENT_DESC / D3D12_COMMAND_SIGNATURE_DESC as laid out in d3d12.h.
    private const uint IndirectArgumentDispatch = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct IndirectArgumentDesc
    {
        public uint Type, A, B, C;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommandSignatureDesc
    {
        public uint ByteStride, NumArgumentDescs;
        public IndirectArgumentDesc* ArgumentDescs;
        public uint NodeMask;
    }

    /// <summary>
    /// The most tiles one layer may have: each classify dispatch dimension, each packed 16:16 tile coordinate and the indirect over's one
    /// group per visible tile in X are at most 65535 (D3D12_CS_DISPATCH_MAX_THREAD_GROUPS_PER_DIMENSION). A larger layer declines (F5).
    /// </summary>
    internal const int MaxTiles = 0xFFFF;

    private readonly Dx12Device _gpu;
    private readonly Dx12Retired _retired;
    private nint _signature, _arguments, _list;
    private uint _argumentsUav, _listUav;

    // Review F2: the arguments' count cleared to 0 and Y, Z to 1 by ClearUnorderedAccessViewUint at each composite.
    private Dx12ClearViews? _argumentsClear;
    private int _capacity;

    // The list the tile list buffer was last recorded into: a replaced buffer is freed only once that list has finished on the GPU.
    private Dx12CommandList? _lastList;

    public Dx12SparseOver(Dx12Device gpu) => (_gpu, _retired) = (gpu, new Dx12Retired(gpu));

    /// <summary>Replaced tile list buffers still waiting for the GPU (tests).</summary>
    internal int Retiring => _retired.Pending;

    /// <summary>True when this device composites sparsely (bindless DXIL and typed UAV loads of RGBA16F).</summary>
    public bool Available => Dx12Passes.Supported(_gpu) && Dx12Passes.TypedUavLoads(_gpu);

    /// <summary>
    /// Premultiplied over of <paramref name="layer"/> (SRV, width x height, readable) onto <paramref name="canvas"/> (UAV, in
    /// UnorderedAccess) at (<paramref name="x"/>, <paramref name="y"/>), skipping tiles whose alpha never exceeds
    /// <paramref name="threshold"/>. False when unavailable, or when a size is not positive, the canvas is past 65535 a side or the layer
    /// past <see cref="MaxTiles"/> tiles (the caller draws the layer's quad instead).
    /// </summary>
    public bool Composite(Dx12CommandList list, uint layer, int width, int height, uint canvas, int canvasWidth, int canvasHeight, int x, int y, float opacity, float threshold = 1f / 512)
    {
        if (!Available || width <= 0 || height <= 0 || canvasWidth is <= 0 or > 0xFFFF || canvasHeight is <= 0 or > 0xFFFF)
            return false;
        var tiles = ((width + 15L) / 16) * ((height + 15L) / 16);
        if (tiles > MaxTiles)
            return false;
        Ensure((int)tiles);
        _lastList = list;

        // Count 0, Y 1, Z 1: then the classify pass raises X once per visible tile.
        Dx12Passes.Reset(list, _argumentsClear!);
        Dx12Passes.Use(list, _list, Dx12Usage.ComputeUnorderedAccess);
        var draw = Dx12DrawIndices.Of(layer, Dx12Bindless.NullRwTexture2D, width, height);
        draw.Aux = _listUav;
        draw.MoreX = _argumentsUav;
        draw.Values = new System.Numerics.Vector4(threshold, 0, 0, 0);
        Dx12Passes.Dispatch(_gpu, list, "CSTileClassify", draw, 0, (uint)((width + 15) / 16), (uint)((height + 15) / 16));

        // Review F16: classify and the tile over are compute dispatches, so their buffers sync with compute only.
        list.Buffer(_list, Dx12Usage.ComputeUnorderedAccess, Dx12Usage.ComputeUnorderedAccess);
        list.Buffer(_arguments, Dx12Usage.ComputeUnorderedAccess, Dx12Usage.IndirectArgument);
        var over = Dx12DrawIndices.Of(layer, canvas, width, height);
        over.Aux = _listUav;
        over.Values = new System.Numerics.Vector4(0, Math.Clamp(opacity, 0, 1), 0, 0);
        (over.MoreY, over.MoreZ, over.MoreW) = ((uint)x, (uint)y, (uint)canvasWidth | ((uint)canvasHeight << 16));
        var state = _gpu.Pipelines.Standard("CSTileOver");
        var commands = list.List;
        commands.SetComputeRootSignature(_gpu.Pipelines.RootSignature);
        commands.SetPipelineState(state);
        commands.SetComputeRoot32BitConstants(Dx12RootSignatures.DrawIndices, Dx12RootSignatures.DrawIndexCount, &over, 0);
        list.FlushBarriers();
        ((delegate* unmanaged<nint, nint, uint, nint, ulong, nint, ulong, void>)Com.Table(list.Pointer)[ID3D12GraphicsCommandListSlot.ExecuteIndirect])(
            list.Pointer, _signature, 1, _arguments, 0, 0, 0);
        Dx12Passes.Rest(list, _arguments, Dx12Usage.IndirectArgument);
        Dx12Passes.Rest(list, _list, Dx12Usage.ComputeUnorderedAccess);
        return true;
    }

    // The command signature and arguments buffer (once), and a tile list buffer holding `tiles` entries: a smaller one is retired, not freed
    // under a list that may still read it (F6). Composite's guard keeps `tiles` in 1..MaxTiles; anything else is a caller bug (F5).
    private void Ensure(int tiles)
    {
        if (tiles is <= 0 or > MaxTiles)
            throw new ArgumentOutOfRangeException(nameof(tiles), tiles, "A sparse over takes 1 to 65535 tiles.");
        _retired.Collect();
        if (_signature == 0)
        {
            var argument = new IndirectArgumentDesc { Type = IndirectArgumentDispatch, A = 0, B = 0, C = 0 };
            var desc = new CommandSignatureDesc { ByteStride = 12, NumArgumentDescs = 1, ArgumentDescs = &argument, NodeMask = 0 };
            var id = Iid.D3D12CommandSignature;
            nint signature = 0;
            var hr = ((delegate* unmanaged<nint, CommandSignatureDesc*, nint, Guid*, nint*, int>)Com.Table(_gpu.DevicePointer)[ID3D12DeviceSlot.CreateCommandSignature])(
                _gpu.DevicePointer, &desc, 0, &id, &signature);
            Com.Check(hr, "CreateCommandSignature (sparse tiles)");
            nint arguments = 0;
            uint argumentsUav = 0;
            Dx12ClearViews clear;
            try
            {
                (arguments, argumentsUav) = Dx12Passes.RawBuffer(_gpu, 16, "HandPeg sparse tile arguments");

                // Count 0, Y 1, Z 1 at each reset (review F2: two cleared runs, the indirect dispatch's Y and Z never left at 0).
                clear = new Dx12ClearViews(_gpu, arguments, (0, 1, 0), (1, 2, 1));
            }
            catch
            {
                Dx12Passes.FreeRawBuffer(_gpu, ref arguments, ref argumentsUav);
                Com.Release(ref signature);
                throw;
            }

            // Review F15: published together once all three exist, so a failed try leaves none (the next one starts over, never a
            // signature without its arguments or their clear views).
            (_signature, _arguments, _argumentsUav, _argumentsClear) = (signature, arguments, argumentsUav, clear);
        }

        if (tiles <= _capacity)
            return;

        // Handed over before anything can throw (Retire collects: device lost), so the buffer has exactly one owner.
        var (old, oldUav) = (_list, _listUav);
        (_list, _listUav, _capacity) = (0, 0, 0);
        if (old != 0)
            _retired.Retire(_lastList, [old], [oldUav]);
        var capacity = Math.Max(tiles, 1024);
        (_list, _listUav) = Dx12Passes.RawBuffer(_gpu, (ulong)capacity * 4, "HandPeg sparse tile list");
        _capacity = capacity;
    }

    /// <summary>Frees the buffers, retired ones too; call once no frame in flight reads them.</summary>
    public void Dispose()
    {
        Dx12Passes.FreeRawBuffer(_gpu, ref _list, ref _listUav);
        _argumentsClear?.Dispose();
        _argumentsClear = null;
        Dx12Passes.FreeRawBuffer(_gpu, ref _arguments, ref _argumentsUav);
        Com.Release(ref _signature);
        _retired.Dispose();
    }
}

/// <summary>
/// Pass 6.0B3 (review F2): the views a small kernel buffer is reset through by ClearUnorderedAccessViewUint. Each run of words (first, count,
/// value) has a typed R32_UINT UAV in a persistent bindless slot (the clear's GPU handle, in the bound heap) and the same view in a CPU-only
/// heap of its own (its CPU handle, which the API requires from a heap the shaders never see).
/// </summary>
internal sealed unsafe class Dx12ClearViews : IDisposable
{
    private readonly Dx12Device _gpu;
    private readonly (uint First, uint Count, uint Value)[] _runs;
    private uint[] _slots;
    private nint _heap;
    private readonly CpuDescriptor _cpuStart;

    public Dx12ClearViews(Dx12Device gpu, nint buffer, params (uint First, uint Count, uint Value)[] runs)
    {
        (_gpu, Buffer, _runs, _slots) = (gpu, buffer, runs, new uint[runs.Length]);
        Com.Check(gpu.Device.CreateDescriptorHeap(new DescriptorHeapDesc { Type = D3D12.DescriptorHeapCbvSrvUav, NumDescriptors = (uint)Math.Max(runs.Length, 1) }, out _heap),
            "CreateDescriptorHeap (clear views)");
        var made = 0;
        try
        {
            _cpuStart = new D3D12DescriptorHeapRef(_heap).CpuStart;
            for (var i = 0; i < runs.Length; i++)
            {
                var view = new UnorderedAccessViewDesc12
                {
                    Format = Dxgi12Format.R32Uint,
                    ViewDimension = D3D12.UavDimensionBuffer,
                    BufferFirstElement = runs[i].First,
                    BufferNumElements = runs[i].Count,
                };
                _slots[i] = gpu.Descriptors.AllocatePersistent();
                made++;
                gpu.Device.CreateUnorderedAccessView(buffer, 0, &view, gpu.Descriptors.Cpu(_slots[i]));
                gpu.Device.CreateUnorderedAccessView(buffer, 0, &view, _cpuStart.Offset((uint)i, gpu.Descriptors.Increment));
            }
        }
        catch
        {
            // Review F15: a slot that could not be had gives back those taken and the CPU heap (no Dispose follows a throwing constructor).
            for (var i = 0; i < made; i++)
                gpu.Descriptors.FreePersistent(_slots[i]);
            _slots = [];
            Com.Release(ref _heap);
            throw;
        }
    }

    /// <summary>The buffer the views clear.</summary>
    public nint Buffer { get; }

    /// <summary>Records each run's clear (the buffer in UnorderedAccess; a UAV barrier after orders it before the buffer's readers).</summary>
    public void Clear(Dx12CommandList list)
    {
        list.FlushBarriers();
        var clear = (delegate* unmanaged<nint, GpuDescriptor, CpuDescriptor, nint, uint*, uint, void*, void>)Com.Table(list.Pointer)[ID3D12GraphicsCommandListSlot.ClearUnorderedAccessViewUint];
        var values = stackalloc uint[4];
        for (var i = 0; i < _runs.Length && i < _slots.Length; i++)
        {
            values[0] = values[1] = values[2] = values[3] = _runs[i].Value;
            clear(list.Pointer, _gpu.Descriptors.Gpu(_slots[i]), _cpuStart.Offset((uint)i, _gpu.Descriptors.Increment), Buffer, values, 0, null);
        }
    }

    /// <summary>Hands the heap and slots over (to a retirement list: a list in flight may still clear through them); Dispose then frees nothing.</summary>
    public (nint Heap, uint[] Slots) Detach()
    {
        var detached = (_heap, _slots);
        (_heap, _slots) = (0, []);
        return detached;
    }

    public void Dispose()
    {
        foreach (var slot in _slots)
            _gpu.Descriptors.FreePersistent(slot);
        _slots = [];
        Com.Release(ref _heap);
    }
}

/// <summary>
/// GPU objects a pass replaced (resources and persistent descriptor slots), kept until no command list can still read them, never freed
/// mid-command-list (F6): those last recorded into a list still recording wait for that list's next submission, then for its queue's
/// fence to pass it; those of a list already submitted wait for its last submission. Like the passes that own it, one recording thread.
/// </summary>
internal sealed class Dx12Retired(Dx12Device gpu) : IDisposable
{
    // Fence is the value on List's queue that frees the batch; while Awaiting (List was recording at retirement and has not been submitted
    // since) it is not known yet: the next submission, the first LastSubmitted past SubmittedBefore, holds the last use.
    private struct Batch
    {
        public Dx12CommandList List;
        public bool Awaiting;
        public ulong SubmittedBefore, Fence;
        public nint[] Resources;
        public uint[] Slots;
    }

    private readonly List<Batch> _batches = [];

    /// <summary>Batches still waiting for the GPU.</summary>
    public int Pending => _batches.Count;

    /// <summary>
    /// Takes over <paramref name="resources"/> (one reference each) and persistent descriptor <paramref name="slots"/> (0 entries skipped),
    /// last recorded into <paramref name="lastUse"/>; never recorded (null), they are freed now.
    /// </summary>
    public void Retire(Dx12CommandList? lastUse, nint[] resources, uint[] slots)
    {
        if (lastUse is null)
        {
            Free(resources, slots);
            return;
        }

        var recording = lastUse.IsRecording;
        _batches.Add(new Batch
        {
            List = lastUse,
            Awaiting = recording,
            SubmittedBefore = lastUse.LastSubmitted,
            Fence = recording ? 0 : lastUse.LastSubmitted,
            Resources = resources,
            Slots = slots,
        });
        Collect();
    }

    /// <summary>Frees every batch whose list's queue has passed its fence (throws device lost once the device is removed).</summary>
    public void Collect()
    {
        for (var i = _batches.Count - 1; i >= 0; i--)
        {
            var batch = _batches[i];
            if (batch.Awaiting)
            {
                // Seen later than the submission itself, LastSubmitted is that value or a later one: never early.
                if (batch.List.LastSubmitted <= batch.SubmittedBefore)
                    continue;
                (batch.Awaiting, batch.Fence) = (false, batch.List.LastSubmitted);
                _batches[i] = batch;
            }

            if (batch.List.Queue.Fence.Completed < batch.Fence)
                continue;
            Free(batch.Resources, batch.Slots);
            _batches.RemoveAt(i);
        }
    }

    /// <summary>Frees every batch now; call once no frame in flight reads them (the owner's Dispose).</summary>
    public void Dispose()
    {
        foreach (var batch in _batches)
            Free(batch.Resources, batch.Slots);
        _batches.Clear();
    }

    private void Free(nint[] resources, uint[] slots)
    {
        foreach (var slot in slots)
        {
            if (slot != 0)
                gpu.Descriptors.FreePersistent(slot);
        }

        for (var i = 0; i < resources.Length; i++)
            Com.Release(ref resources[i]);
    }
}
