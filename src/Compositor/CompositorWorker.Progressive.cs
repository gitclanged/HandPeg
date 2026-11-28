namespace HandPegApp.Compositor;

// ----- Pass 6.0B2 (task 3): progressive non-blocking multi-layer presentation (the CompositorWorker.Turbo.cs seam) -----
//
// While scrubbing, the frame commit barrier (DecoderPool.HoldsForOthers) withheld every dual-video picture whose layers came from different
// times for up to its barrier, and a fast drag re-armed that barrier on every move: the viewport froze until the pointer rested. A scrubbed
// picture is now presented as soon as every visible layer has something to draw (each refines in place as its exact frame lands); one that
// would show a layer empty (a source awaiting its stamp, or nothing decoded yet) is still held, so a layer never flashes out.

public static partial class CompositorWorker
{
    static partial void PresentProgressively(DecoderPool decoders, ref bool held)
    {
        if (held && decoders.EveryLayerDrawable)
            held = false;
    }
}
