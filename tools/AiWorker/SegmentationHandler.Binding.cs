using HandPegApp.Compositor.AiBridge;

namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// SegmentationHandler's pure placement and binding rules (Pass 6.0.1). A file of its own with no session or device in it, so the goldens
/// compile it in beside OrtSession.Types.cs (GoldenTests.csproj) and call the very rules the worker runs by symbol, not by a string-named
/// lookup into the worker's build.
/// </summary>
internal sealed partial class SegmentationHandler
{
    /// <summary>Embeddings kept: the current still and the one before.</summary>
    public const int Kept = 2;

    private static readonly string[] ClickPrompts = ["point_coords", "point_labels"];

    /// <summary>
    /// Review A1-1: whether a SegmentEmbed of (<paramref name="key"/>, <paramref name="model"/>) forgets the cached embedding of
    /// (<paramref name="cachedKey"/>, <paramref name="cachedModel"/>): with Param1 1 (<paramref name="keep"/>: the editor's still changed),
    /// every one of another still or model. Pure; goldens (an A, B, A sequence of embeds and decodes through the worker's own rule).
    /// </summary>
    internal static bool Forgets(bool keep, long cachedKey, AiModelId cachedModel, long key, AiModelId model) =>
        keep && (cachedKey != key || cachedModel != model);

    /// <summary>
    /// Pass 6.0.1: the encoder outputs a model's decoder must take by name: sam2_hiera_small's image embedding and its two high-resolution
    /// feature maps (EdgeSAM: whichever outputs its decoder names, at least one).
    /// </summary>
    internal static string[] EmbeddingInputs(AiModelId model) => model == AiModelId.Sam2 ? ["image_embed", "high_res_feats_0", "high_res_feats_1"] : [];

    /// <summary>The decoder inputs bound as prompts, by role (Decode's Named): any other input must be an encoder output.</summary>
    internal static readonly string[] PromptInputs = ["point_coords", "point_labels", "has_mask_input", "mask_input", "orig_im_size"];

    /// <summary>
    /// Review F14: the prompt roles a model's decoder must take, or no click can reach it: EdgeSAM and SAM 2 both take the clicks as
    /// points and their labels (mask_input, has_mask_input and orig_im_size are bound only where the decoder names them).
    /// </summary>
    internal static string[] RequiredPrompts(AiModelId model) => model is AiModelId.EdgeSam or AiModelId.Sam2 ? ClickPrompts : [];

    /// <summary>
    /// Pass 6.0.1: true when a SegmentEmbed binds DirectML on the handler's COMPUTE queue: a ring still only (RingFrame != 0, in VRAM on the
    /// ring's device). A payload still (RingFrame 0: NV12 in the job's window, the editor's Smart Lasso) never forces DirectML onto that
    /// queue; it runs on a standard DirectML adapter session, staged.
    /// </summary>
    internal static bool DmlOnQueue(long ringFrame) => ringFrame != 0;

    /// <summary>
    /// Pass 6.0.1 binding check (pure; goldens): every name in <paramref name="embedding"/> is an encoder output the decoder takes by that
    /// name, at least one encoder output feeds the decoder, both ends of each matched embedding are float or float16 with matching element
    /// type, every role in <paramref name="prompts"/> is a non-embedding decoder input, and every other decoder input is a prompt
    /// (<see cref="PromptInputs"/>) in an element type a tensor is made in (float, float16, int32, int64). Null when they bind.
    /// </summary>
    internal static string? BindingProblem(string label, IReadOnlyList<string> embedding, IReadOnlyList<string> prompts, IReadOnlyList<string> encoderOutputs,
        IReadOnlyList<int> encoderTypes, IReadOnlyList<string> decoderInputs, IReadOnlyList<int> decoderTypes)
    {
        foreach (var name in embedding)
        {
            if (!encoderOutputs.Contains(name))
                return label + ": the encoder has no output " + name + ".";
            if (!decoderInputs.Contains(name))
                return label + ": the decoder takes no input " + name + ".";
        }

        var fed = 0;
        for (var i = 0; i < decoderInputs.Count; i++)
        {
            var name = decoderInputs[i];
            var type = i < decoderTypes.Count ? decoderTypes[i] : OrtSession.TensorFloat;
            var output = IndexOf(encoderOutputs, name);
            if (output >= 0)
            {
                var made = output < encoderTypes.Count ? encoderTypes[output] : OrtSession.TensorFloat;
                if (made is not (OrtSession.TensorFloat or OrtSession.TensorFloat16))
                    return label + ": encoder output " + name + " is " + OrtSession.ElementTypeName(made) + ", not float.";
                if (type is not (OrtSession.TensorFloat or OrtSession.TensorFloat16))
                    return label + ": decoder input " + name + " takes " + OrtSession.ElementTypeName(type) + ", not float.";
                if (type != made)
                    return label + ": decoder input " + name + " takes " + OrtSession.ElementTypeName(type) + ", not " + OrtSession.ElementTypeName(made) + ".";
                fed++;
                continue;
            }

            if (!PromptInputs.Any(role => name.Contains(role, StringComparison.OrdinalIgnoreCase)))
                return label + ": the decoder's input " + name + " is not known.";
            if (!OrtSession.MadeFromFloat(type))
                return label + ": decoder input " + name + " takes " + OrtSession.ElementTypeName(type) + ".";
        }

        foreach (var role in prompts)
        {
            if (!decoderInputs.Any(name => IndexOf(encoderOutputs, name) < 0 && name.Contains(role, StringComparison.OrdinalIgnoreCase)))
                return label + ": the decoder takes no " + role + ".";
        }

        return fed == 0 ? label + ": the decoder takes none of the encoder's outputs." : null;
    }

    private static int IndexOf(IReadOnlyList<string> names, string name)
    {
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i] == name)
                return i;
        }

        return -1;
    }
}
