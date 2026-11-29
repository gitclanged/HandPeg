using System.Numerics;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Models.Effects;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0C: Studio Keyer effect (StudioKeyerPass, StudioKeyer.hlsl) -----
// The Studio Keyer card's two packets (EffectRegistry.StudioKeyer) become StudioKeyerSettings, and CSStudioKeyer (CSStudioKeyer4Up for
// the 4-Up Keyer View) writes a pooled RGBA16F UAV texture: screen-difference key with shadow recovery, matte clip / gamma / softness and
// dual-stage despill with Rec.709 luminance restoration. The Keyer View is the Player's only: an export always renders the final
// composite. Per-layer effects run before the layers below are drawn, so no background is light-wrapped here; the card's Clean Plate
// (the media layer's still slot) feeds clean-plate difference keying. Without the compute
// path the classic PSChromaKey + PSDespill passes key the layer.
internal sealed unsafe partial class SceneRenderer
{
    /// <summary>
    /// Runs the Key Studio on <paramref name="work"/>; returns the keyed texture (the input returns to the pool). A media layer's still
    /// slot holds the card's Clean Plate (GpuScenePlan.AddCard), sampled by UV for clean-plate difference keying.
    /// </summary>
    private GpuTexture StudioKey(in GpuLayerDescriptor layer, GpuEffectPacket packet, GpuEffectPacket second, GpuTexture work)
    {
        var settings = StudioKeySettings(packet, second, _exporting, _pixelScale);
        if (_gpu.D3D12 is { } d3d12 && work.SrvIndex != uint.MaxValue && Dx12Passes.Supported(d3d12))
        {
            var output = RentWritable(work.Width, work.Height);
            if (output.UavIndex != uint.MaxValue)
            {
                var list = GpuFrame.List(_gpu);
                work.Use(list, Dx12Usage.ShaderResource);
                var plate = layer.SourceKind == (int)GpuSourceKind.Media ? _resources.Texture(layer.StillResourceId) : null;
                var plateSrv = plate is { SrvIndex: not uint.MaxValue } ? plate.SrvIndex : Dx12Bindless.NullTexture2D;
                if (plateSrv != Dx12Bindless.NullTexture2D)
                    plate!.Use(list, Dx12Usage.ShaderResource);
                Writable(list, output);
                _timer.Begin((int)GpuShaderSlot.StudioKeyer);
                var done = StudioKeyerPass.Dispatch(d3d12, list, settings, work.SrvIndex, output.UavIndex, work.Width, work.Height, cleanPlateSrv: plateSrv);
                _timer.End();
                if (done)
                {
                    _gpu.Textures.Return(work);
                    return output;
                }
            }

            _gpu.Textures.Return(output);
        }

        // Classic fallback: the screen colour at Chroma Key's default similarity, softness widening its blend, and half the despill.
        var classic = new GpuEffectPacket(GpuShaderSlot.ChromaKey, settings.KeyColor.X, settings.KeyColor.Y, settings.KeyColor.Z,
            0.15f, 0.05f + 0.25f * settings.MatteSoftness, 0.5f * settings.DespillStrength, 0, 0);
        work = Effect("PSChromaKey", classic, default, work, timedAs: (int)GpuShaderSlot.StudioKeyer);
        return classic.P5 > 0.001f ? Effect("PSDespill", classic, default, work, timedAs: (int)GpuShaderSlot.Despill) : work;
    }

    /// <summary>
    /// The Studio Keyer card's packets as pass settings. Lanes: screen colour (3), screen, balance, clip black, clip white, softness |
    /// despill, luma restore, edge despill, shadow recovery, matte gamma, view. A lone first packet keeps the second's defaults, and an
    /// export always renders the final composite.
    /// </summary>
    internal static StudioKeyerSettings StudioKeySettings(in GpuEffectPacket packet, in GpuEffectPacket second, bool exporting, float pixelScale)
    {
        var defaults = StudioKeyerSettings.Default;
        var paired = second.Slot == GpuShaderSlot.StudioKeyer;
        var clipBlack = KeyerLane(packet.P5, 0, 0.5f);
        var view = paired && !exporting
            ? (StudioKeyerViewMode)(int)MathF.Round(KeyerLane(second.P5, 0, (float)StudioKeyerViewMode.Quad4Up))
            : StudioKeyerViewMode.Composite;
        return defaults with
        {
            KeyColor = new Vector3(KeyerLane(packet.P0, 0, 1), KeyerLane(packet.P1, 0, 1), KeyerLane(packet.P2, 0, 1)),
            BlueScreen = packet.P3 >= 0.5f,
            ScreenBalance = KeyerLane(packet.P4, 0, 1),
            ClipBlack = clipBlack,
            ClipWhite = KeyerLane(packet.P6, clipBlack + 0.01f, 1),
            MatteSoftness = KeyerLane(packet.P7, 0, 1),
            DespillStrength = paired ? KeyerLane(second.P0, 0, 1) : defaults.DespillStrength,
            LumaRestore = paired ? KeyerLane(second.P1, 0, 1) : defaults.LumaRestore,
            EdgeDespillBoost = paired ? KeyerLane(second.P2, 0, 1) : defaults.EdgeDespillBoost,
            ShadowSimilarity = paired ? KeyerLane(second.P3, 0, 1) : defaults.ShadowSimilarity,
            MatteGamma = paired ? KeyerLane(second.P4, 0.2f, 5) : defaults.MatteGamma,
            LightWrapIntensity = 0,
            ViewMode = view,
            DividerPx = Math.Max((int)MathF.Round(float.IsFinite(pixelScale) ? pixelScale : 1), 1),
        };
    }

    // A finite lane clamped to [min, max]; NaN or infinity reads as min.
    private static float KeyerLane(float value, float min, float max) => float.IsFinite(value) ? Math.Clamp(value, min, max) : min;
}
