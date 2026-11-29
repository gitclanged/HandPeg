<!--
Draft release notes for v6.0.0 (Pass 6.0C). Before the release:
  1. Paste everything from the "## HandPeg v6.0.0" heading down into CHANGELOG.md, above "## HandPeg v5.7.1", then delete this file.
     tools\Release.ps1 reads the notes from CHANGELOG.md only.
  2. Bump Version / AssemblyVersion / FileVersion to 6.0.0 / 6.0.0.0 / 6.0.0.0 in HandPegApp.csproj and HandPegBootstrap.csproj.
  3. Check each bullet against the merged 6.0A-6.0C passes. Three items stay out until they work end to end: the optional NVIDIA CUDA
     pack (its pins in CudaPackManager.cs are placeholders, so its download fails closed; the worker loads a dropped-in pack's own
     runtime for CUDA sessions, and ring jobs stay on DirectML), the speaker-embedding diarization (no app command feeds the room-mic
     auto-switcher yet) and the idle clip indexer (HandPeg.exe --idle-indexer runs and the Clip Library search reads its index: soak it).
  4. Do not tag, push or publish until the test-PC soak passes. The CorridorKey keyer is never named in public notes.
-->
## HandPeg v6.0.0 — A Direct3D 12 Engine, On-Device AI and AI Audio Stems

### New
- **A Direct3D 12 engine.** Compositing, effects, thumbnails, frame captures and exports run on Direct3D 12 (Direct3D 11 is
  retired; without a suitable graphics card, D3D12 WARP draws instead), with native D3D12 video decoding where the card supports the
  codec and Media Foundation decoding where it does not (AV1 or VP9 on older cards), DirectStorage loading and raytraced effects.
- **HDR exports that follow the project.** 10-bit (P010) HDR exports use the Project Settings colour space: SDR BT.709, HDR PQ or HLG.
- **Smoother fullscreen playback.** Fullscreen playback uses variable refresh rate by default.
- **On-device AI.** AI features run in their own process (HandPeg.AiWorker) on DirectML, and on the Qualcomm NPU of ARM64 PCs. The
  AI runtime and each model download the first time they are needed, pinned by SHA-256 like every other dependency.
- **Smart Lasso.** Click a subject to cut it out; the segmentation model (EdgeSAM or SAM-2) is picked to suit your PC.
- **AI frame interpolation (RIFE)** for slow motion and frame-rate changes, live in the player whenever it fits the frame budget.
- **Multi-GPU.** One switch shares decoding, filmstrips, scrub previews, AI and Quick Sync work across your graphics cards, with
  per-workload overrides. AI stays on discrete cards unless you allow an integrated one.
- **Unpack AI Audio Stems.** Right-click a recording to split its sound into Voice / Comms, Game SFX, Music and Drums / Bass Sub-Lanes
  (Demucs v4), cached per source, with Stem Re-Mix presets such as Duck SFX Under Voice and Voice Only. One step of Undo.
- **Key Studio.** A green and blue screen key with shadow recovery, matte clip and softness, and two-stage despill that restores
  brightness. Its Key Studio View shows the alpha matte, the despilled subject, an edge and spill heatmap, or all four at once (4-Up) in
  the player; exports always render the final composite.

### Changed
- **Scrubbing settles on the exact frame.** Fast scrubs show keyframes, then snap to the exact frame after a short rest (35-50 ms,
  depending on how costly the file is to decode).
