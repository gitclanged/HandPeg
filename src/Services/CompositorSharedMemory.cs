using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HandPegApp.Models.Effects;

namespace HandPegApp.Services;

// ----- Compositor control plane -----
//
// One named memory-mapped file created by the client (HandPeg) and opened by the worker (HandPeg.exe --compositor-worker).
// Layout is fixed-size, blittable and append-only: fields are never moved or renumbered; new fields use reserved space.
// No serialization: both sides read and write structs in place.
//
//   Control block       4 KB    who is running, the frame shown last, commands, timings, the last error
//   Scene slots     3 x 64 KB   FrameScene, a lock-free triple buffer (CompositorSharedMemory.Publish / TakeLatest)
//   Source table   64 x 1 KB    media files the layers draw from (path, stream, generation)
//   Resource table 64 x 128 B   textures the client hands over (masks, LUTs, curves, stills), each in its own section

/// <summary>Control-plane constants: sizes, offsets and kernel object names derived from one base name.</summary>
public static class CompositorProtocol
{
    /// <summary>"HPGC": a mapping that is not a compositor's control plane is refused.</summary>
    public const uint Magic = 0x43475048;

    /// <summary>
    /// Bumped only on an incompatible change; a worker of another version refuses the mapping. History: 2 seek hints and counters;
    /// 3 hints of 32 bytes with a stretch and a moment, at 3584; 4 NV12 readbacks; 6 a layer's shutter; 7 a layer's 3D tilt, 784 bytes
    /// a layer; 8 an output ring that can be larger than its frames, each slot's content size at 3176; 9 a source entry exactly
    /// <see cref="SourceEntryBytes"/> (paths of up to <see cref="MaxPathChars"/> - 1 characters).
    /// </summary>
    public const int Version = 9;

    /// <summary>NV12 frame size in bytes: Y plane then interleaved UV at half resolution (rounded up), rows packed.</summary>
    public static long Nv12Bytes(int width, int height) => (long)width * height + 2L * ((width + 1) / 2) * ((height + 1) / 2);

    /// <summary>P010 frame size: NV12 layout with two bytes per sample.</summary>
    public static long P010Bytes(int width, int height) => 2 * Nv12Bytes(width, height);

    public const int MaxLayers = 64;
    public const int MaxEffectsPerLayer = 16;
    public const int SceneBytes = 64 * 1024;
    public const int SceneSlots = 3;
    public const int MaxSources = 64;
    public const int MaxResources = 64;
    public const int OutputRing = 3;

    /// <summary>
    /// UTF-16 chars in a source entry's path field including the terminator: 32-byte header + 496 x 2 = 1024 =
    /// <see cref="SourceEntryBytes"/>. Longer paths are rejected (CompositorClient.SetSource), never truncated.
    /// </summary>
    public const int MaxPathChars = 496;

    /// <summary>How many seek hints the client can leave in the control block (<see cref="ControlBlock.Hints"/>).</summary>
    public const int MaxHints = 16;

    /// <summary>
    /// File times one Slice-Preview burst can carry (<see cref="ControlBlock.SliceBurstMedia"/>; Pass 5.7.1, append-only in free control
    /// space, so <see cref="Version"/> is unchanged: a worker without it never answers and the ribbon keeps its placeholders).
    /// </summary>
    public const int MaxSliceSlots = 8;

    public const int ControlOffset = 0;
    public const int ControlBytes = 4096;
    public const int SceneOffset = ControlOffset + ControlBytes;
    public const int SourceEntryBytes = 1024;
    public const int SourceTableOffset = SceneOffset + SceneSlots * SceneBytes;
    public const int ResourceEntryBytes = 128;
    public const int ResourceTableOffset = SourceTableOffset + MaxSources * SourceEntryBytes;
    public const int TotalBytes = ResourceTableOffset + MaxResources * ResourceEntryBytes;

    /// <summary>Worker exit code after device removal/reset (TDR): respawn; not a fault.</summary>
    public const int DeviceLostExitCode = 0x0D3D;

    /// <summary>The worker's exit code when the control plane could not be opened or is of another version.</summary>
    public const int BadControlPlaneExitCode = 0x0BAD;

    public static string WakeEvent(string baseName) => baseName + ".Wake";

    public static string FrameEvent(string baseName) => baseName + ".Frame";

    public static string TakeOverEvent(string baseName, int standby) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{baseName}.TakeOver{standby}");

    /// <summary>
    /// Output slot texture name, unique per worker generation: the NT-handle name of a shared-heap D3D12 texture (the worker's
    /// ID3D12Device::CreateSharedHandle, GpuDevice.CreateSharedTexture; readers ID3D12Device::OpenSharedHandleByName, GpuPresenter
    /// .OpenOutputTexture), on the adapter <see cref="ControlBlock.AdapterLuid"/> names. Synchronized by <see cref="OutputFence"/> and
    /// <see cref="OutputSlotGate"/>, never by a keyed mutex (Pass 6.0A3).
    /// </summary>
    public static string OutputTexture(string baseName, int generation, int index) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{baseName}.Out{generation}.{index}");

    /// <summary>Resource pixel section (created by the client, read once per generation by the worker).</summary>
    public static string ResourceSection(string baseName, int id, int generation) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{baseName}.Res{id}.{generation}");

    /// <summary>Readback section for FlagReadback frames: BGRA8, rows packed, created by the client.</summary>
    public static string ReadbackSection(string baseName, int generation) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{baseName}.Readback{generation}");

    /// <summary>Section with a source's I-frame times (double seconds, file time base), when known to the client.</summary>
    public static string IFrameSection(string baseName, int id, int generation) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{baseName}.IFrames{id}.{generation}");

    // ----- Direct3D 12 worker (Pass 6.0A): shared fences and the AI worker's VRAM ring, opened by name -----

    /// <summary>
    /// The worker's output fence (ID3D12Device::CreateFence with D3D12_FENCE_FLAG_SHARED, named by CreateSharedHandle), one per output
    /// generation and the only GPU synchronization of the output slots (<see cref="GpuOutputSync.Fence"/>; Pass 6.0A3): the worker's graphics
    /// queue signals it with a slot's content sequence (<see cref="ControlBlock.OutputContentSequence(int)"/>) right after the lists that draw
    /// the slot, and the reader's queue waits for that value (ID3D12CommandQueue::Wait, GpuPresenter.WaitForOutput) before its copy runs.
    /// Values only grow within a generation; <see cref="ControlBlock.OutputFenceValue"/> is the newest. Who may touch which slot is
    /// <see cref="OutputSlotGate"/>'s handshake.
    /// </summary>
    public static string OutputFence(string baseName, int generation) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{baseName}.OutFence{generation}");

    /// <summary>
    /// The zero-copy AI bridge's shared VRAM ring (6.0B HandPeg.AiWorker.exe; D3D12_HEAP_FLAG_SHARED, made by the compositor worker on its
    /// adapter): <see cref="AiRingSlots"/> slots, each an input frame (NV12 or RGBA16F) and its NCHW FP16 tensor, then the AI outputs
    /// (Depth, MotionVectors, AiMatte) the compositor binds to a layer's reserved bindless SRV slots (<see cref="GpuLayerDescriptor.AiInputs"/>).
    /// </summary>
    public static string AiRingHeap(string baseName, int generation) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{baseName}.AiRing{generation}");

    /// <summary>The AI bridge's timeline fence, compositor to AI worker: signalled with a slot's frame number once its input is packed.</summary>
    public static string AiInputFence(string baseName, int generation) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{baseName}.AiIn{generation}");

    /// <summary>The AI bridge's timeline fence, AI worker to compositor: signalled with the frame number once a slot's outputs are written.</summary>
    public static string AiOutputFence(string baseName, int generation) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{baseName}.AiOut{generation}");

    /// <summary>Slots in the AI bridge's VRAM ring (<see cref="AiRingHeap"/>): one in inference, one being packed, one being sampled, one spare.</summary>
    public const int AiRingSlots = 4;
}

/// <summary>The graphics API a worker composites with (<see cref="ControlBlock.RenderBackend"/>).</summary>
public enum GpuRenderBackend
{
    /// <summary>Not yet reported (or a worker from before Pass 6.0A, which is D3D11).</summary>
    Unknown = 0,
    D3D11 = 11,
    D3D12 = 12,
}

/// <summary>How readers synchronize with the output slots (<see cref="ControlBlock.OutputSyncKind"/>).</summary>
public enum GpuOutputSync
{
    /// <summary>The slot texture's keyed mutex (key 0): a worker from before Pass 6.0A3. Retired: a reader of this build refuses it.</summary>
    KeyedMutex = 0,

    /// <summary>
    /// The generation's shared output fence (<see cref="CompositorProtocol.OutputFence"/>), waited for the slot's content sequence, with
    /// <see cref="OutputSlotGate"/>'s claims deciding who may touch a slot: the pure Direct3D 12 output contract (Pass 6.0A3).
    /// </summary>
    Fence = 1,
}

/// <summary>
/// The output ring's slot handshake (Pass 6.0A3; it replaces the D3D11 keyed mutex). The worker draws only into a slot it has claimed
/// (<see cref="ClaimWrite"/>: never the newest presented slot, never one a reader holds) and, after submitting the slot's lists and signalling
/// <see cref="CompositorProtocol.OutputFence"/> with the frame's sequence on the same queue, publishes it (<see cref="PublishWritten"/>: size,
/// tag, sequence, fence value, then the claim released) before writing <see cref="ControlBlock.PresentedIndex"/> and
/// <see cref="ControlBlock.PresentedSequence"/>. A reader claims the newest presented slot (<see cref="TryClaimRead"/>), reads its metadata
/// while it holds the claim, makes its queue wait on the fence for <see cref="ControlBlock.OutputContentSequence(int)"/>, copies, and releases
/// the claim (<see cref="ReleaseRead"/>) only once its copy has finished on the GPU. Each side writes its claim with a full fence
/// (Interlocked) and then reads the other's (Dekker's handshake), so at least one of two racing sides sees the other: the worker never draws
/// into a slot whose copy is in flight and a reader never copies a slot being drawn. With <see cref="CompositorProtocol.OutputRing"/> = 3
/// slots the worker always has one free, so it never waits for a reader; a reader that loses a race skips one frame. One reader per control
/// plane (the editor's frame pump thread); the worker's drawing thread is the one writer.
/// </summary>
public static class OutputSlotGate
{
    /// <summary>
    /// Worker: claims and returns the slot to draw the next frame into, neither the newest presented slot (a reader may be about to claim
    /// it) nor the one a reader holds.
    /// </summary>
    public static int ClaimWrite(ref ControlBlock control)
    {
        var newest = Volatile.Read(ref control.PresentedSequence) == 0 ? -1 : Math.Clamp(Volatile.Read(ref control.PresentedIndex), 0, CompositorProtocol.OutputRing - 1);
        var skipped = -1;
        for (var attempt = 0; attempt < CompositorProtocol.OutputRing; attempt++)
        {
            var held = Volatile.Read(ref control.OutputReadSlot) - 1;
            var slot = -1;
            for (var step = 1; step <= CompositorProtocol.OutputRing && slot < 0; step++)
            {
                var candidate = (Math.Max(newest, 0) + step) % CompositorProtocol.OutputRing;
                if (candidate != newest && candidate != held && candidate != skipped)
                    slot = candidate;
            }

            if (slot < 0)
                slot = (Math.Max(newest, 0) + 1) % CompositorProtocol.OutputRing; // unreachable with three slots; never block the worker
            Interlocked.Exchange(ref control.OutputWriteSlot, slot + 1);
            if (Volatile.Read(ref control.OutputReadSlot) - 1 != slot)
                return slot;
            Interlocked.Increment(ref control.OutputWriteDetours);
            skipped = slot;
        }

        // A reader moved its claim on every attempt (it cannot: it claims only the newest slot, which this thread alone changes).
        var last = (Math.Max(newest, 0) + 1) % CompositorProtocol.OutputRing;
        Interlocked.Exchange(ref control.OutputWriteSlot, last + 1);
        return last;
    }

    /// <summary>
    /// Worker: publishes claimed <paramref name="slot"/> once its lists are submitted and the output fence is signalled with
    /// <paramref name="sequence"/> on the same queue: its content size, tag and sequence, the newest fence value, then the claim released.
    /// The caller then writes <see cref="ControlBlock.PresentedIndex"/> and <see cref="ControlBlock.PresentedSequence"/> (not for a readback).
    /// </summary>
    public static void PublishWritten(ref ControlBlock control, int slot, int width, int height, int generation, bool readback, long sequence)
    {
        control.SetOutputContentSize(slot, width, height, generation, readback, sequence);
        Volatile.Write(ref control.OutputFenceValue, sequence);
        Interlocked.Exchange(ref control.OutputWriteSlot, 0);
    }

    /// <summary>Worker: drops its claim without publishing (a frame abandoned before submission, a device loss).</summary>
    public static void AbandonWrite(ref ControlBlock control) => Interlocked.Exchange(ref control.OutputWriteSlot, 0);

    /// <summary>
    /// Reader: claims the newest presented slot and returns it with its content sequence (the output fence value to wait for); false (no
    /// claim held) when nothing is presented, the worker is drawing that slot (counted in <see cref="ControlBlock.OutputReadAbandons"/>), or
    /// the slot holds no frame to show (never drawn, or redrawn meanwhile as a readback: capture, thumbnail, scopes).
    /// </summary>
    public static bool TryClaimRead(ref ControlBlock control, out int slot, out long sequence)
    {
        (slot, sequence) = (-1, 0);
        if (Volatile.Read(ref control.PresentedSequence) == 0)
            return false;
        var newest = Math.Clamp(Volatile.Read(ref control.PresentedIndex), 0, CompositorProtocol.OutputRing - 1);
        Interlocked.Exchange(ref control.OutputReadSlot, newest + 1);
        if (Volatile.Read(ref control.OutputWriteSlot) == newest + 1)
        {
            Interlocked.Exchange(ref control.OutputReadSlot, 0);
            Interlocked.Increment(ref control.OutputReadAbandons);
            return false;
        }

        var content = control.OutputContentSequence(newest); // after the acquire above: the worker published it before releasing its claim
        if (content <= 0 || (control.OutputContentTag(newest) & 1) != 0)
        {
            Interlocked.Exchange(ref control.OutputReadSlot, 0);
            return false;
        }

        Volatile.Write(ref control.OutputReadSequence, content);
        (slot, sequence) = (newest, content);
        return true;
    }

    /// <summary>Reader: releases its claim once the copy of the claimed slot has finished on the GPU (its own queue's fence passed it).</summary>
    public static void ReleaseRead(ref ControlBlock control) => Interlocked.Exchange(ref control.OutputReadSlot, 0);
}

/// <summary>
/// The 3-tier raytracing ladder of the compositor's device (<see cref="ControlBlock.RenderTier"/>; Dx12Capabilities): what the raytraced
/// 2.5D effects (soft shadows, reflections, refraction, volumetric light) run as. Every tier draws them; lower tiers draw them cheaper.
/// </summary>
public enum GpuRenderTier
{
    /// <summary>No D3D12 device (a D3D11 worker, or not yet reported): raytraced effects are skipped.</summary>
    Unknown = 0,

    /// <summary>Pure DX12 compute fallback (screen-space marching): any D3D12 device, WARP and ARM64 Adreno included.</summary>
    Compute = 1,

    /// <summary>DXR 1.1 inline RayQuery from compute (D3D12_RAYTRACING_TIER_1_1, Shader Model 6.5+).</summary>
    RayQuery = 2,

    /// <summary>DXR 1.2: Opacity Micromaps on alpha-masked planes and Shader Execution Reordering (D3D12_RAYTRACING_TIER_1_2, Shader Model 6.9).</summary>
    Dxr12 = 3,
}

/// <summary>What the D3D12 worker's device supports (<see cref="ControlBlock.CapabilityFlags"/>, Dx12Capabilities.Flags).</summary>
[Flags]
public enum GpuCapabilityFlags : long
{
    None = 0,
    Native16BitShaderOps = 1L << 0,
    WaveOps = 1L << 1,

    /// <summary>Shader Model 6.6 ResourceDescriptorHeap indexing with resource binding tier 3: the bindless root signature is used.</summary>
    Bindless = 1L << 2,
    EnhancedBarriers = 1L << 3,

    /// <summary>D3D12_HEAP_TYPE_GPU_UPLOAD (Resizable BAR): constants, LUTs, curves, captions and masks are written straight into VRAM.</summary>
    GpuUploadHeap = 1L << 4,
    RenderPasses = 1L << 5,
    TileBasedRenderer = 1L << 6,
    UnifiedMemory = 1L << 7,
    CacheCoherentUnifiedMemory = 1L << 8,
    HighPriorityGraphicsQueue = 1L << 9,
    HighPriorityComputeQueue = 1L << 10,
    OpacityMicromaps = 1L << 11,
    ShaderExecutionReordering = 1L << 12,

    /// <summary>D3D12_FEATURE_DATA_D3D12_OPTIONS22: SER on this device really reorders threads (not merely accepted).</summary>
    SerReorders = 1L << 13,
    RayQuery = 1L << 14,
    Warp = 1L << 15,
    Arm64 = 1L << 16,
    PipelineLibrary = 1L << 17,

    /// <summary>DRED auto-breadcrumbs and page-fault capture are on for this device (GpuNativeBreadcrumbs.EnableDred).</summary>
    Dred = 1L << 18,

    /// <summary>The device runs on the program's own Agility SDK (D3D12\D3D12Core.dll), not the runtime in Windows.</summary>
    AgilitySdk = 1L << 19,
    AsyncCompute = 1L << 20,

    /// <summary>DirectStorage with GPU GDeflate decompression is available to the worker (set by the DirectStorage lane).</summary>
    DirectStorageGpuDecompression = 1L << 21,
    VideoDecode = 1L << 22,
}

/// <summary>What the worker is doing (<see cref="ControlBlock.WorkerState"/>).</summary>
public enum CompositorWorkerState
{
    Starting = 0,
    Ready = 1,
    DeviceLost = 2,
    Failed = 3,
    Exiting = 4,
    /// <summary>A standby process, waiting to take over.</summary>
    Standby = 5,

    /// <summary>Set by the client supervisor after it stops respawning (too many consecutive failures).</summary>
    GaveUp = 6,
}

/// <summary>Client-to-worker command (<see cref="ControlBlock.Command"/>), consumed with Interlocked.Exchange.</summary>
public enum CompositorCommand
{
    None = 0,
    /// <summary>Simulates a TDR: reports device lost and exits with <see cref="CompositorProtocol.DeviceLostExitCode"/>.</summary>
    SimulateDeviceLost = 1,
    /// <summary>Fall over (tests of the respawn).</summary>
    SimulateCrash = 2,
    Shutdown = 3,
    /// <summary>Re-renders the latest scene unchanged (after a respawn or a resource upload).</summary>
    Redraw = 4,

    /// <summary>
    /// Releases every frame in the Instant Seek cache. Legacy path for tools; the client uses <see cref="ControlBlock.ClearRequests"/>
    /// (a counter that a later command cannot overwrite).
    /// </summary>
    ClearCache = 5,
}

/// <summary>Layer pixel source (<see cref="GpuLayerDescriptor.SourceKind"/>).</summary>
public enum GpuSourceKind
{
    None = 0,
    /// <summary>Source-table video, GPU-decoded at <see cref="GpuLayerDescriptor.MediaSeconds"/>.</summary>
    Media = 1,
    /// <summary>A flat colour (<see cref="GpuLayerDescriptor.SolidR"/>…).</summary>
    SolidColor = 2,
    /// <summary>Shader-generated test pattern (<see cref="GpuLayerDescriptor.PatternKind"/>) for tests and benchmarks.</summary>
    TestPattern = 3,
    /// <summary>Resource-table still (<see cref="GpuLayerDescriptor.StillResourceId"/>).</summary>
    Still = 4,
}

/// <summary>The kinds of texture the client hands over (<see cref="ResourceEntry.Kind"/>).</summary>
public enum GpuResourceKind
{
    None = 0,
    /// <summary>A mask picture, BGRA8 (its luma, or its alpha where it has one, is the mask).</summary>
    Mask2D = 1,
    /// <summary>A 3D LUT, RGBA32F, Width = Height = Depth = the cube's size.</summary>
    Lut3D = 2,
    /// <summary>A tone curve, RGBA32F, 256 x 1: R, G, B per channel, A the master curve.</summary>
    Curve1D = 3,
    /// <summary>A still picture, BGRA8, straight alpha.</summary>
    Still2D = 4,
}

/// <summary>
/// Control block at offset 0 (4 KB). The client writes <see cref="ClientPid"/>, <see cref="Command"/> and scene state; the worker
/// writes the rest. Cross-process fields use Volatile / Interlocked access.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = CompositorProtocol.ControlBytes)]
public struct ControlBlock
{
    [FieldOffset(0)] public uint Magic;
    [FieldOffset(4)] public int Version;
    [FieldOffset(8)] public int ClientPid;
    [FieldOffset(12)] public int WorkerPid;

    /// <summary>Triple-buffer state word: bits 0-1 last published slot, bit 2 set until it is taken.</summary>
    [FieldOffset(16)] public int SceneState;

    /// <summary>Slot held by the worker (last rendered scene); a takeover worker resumes from it.</summary>
    [FieldOffset(20)] public int ReaderSlot;

    [FieldOffset(24)] public int WorkerState;
    [FieldOffset(28)] public int Command;

    /// <summary>Worker heartbeat, incremented each loop iteration (at least every 100 ms); a stalled value means hung.</summary>
    [FieldOffset(32)] public long Heartbeat;

    /// <summary>The <see cref="FrameSceneHeader.FrameSequenceNumber"/> of the frame presented last.</summary>
    [FieldOffset(40)] public long PresentedSequence;

    /// <summary>Which output texture holds it (0 to <see cref="CompositorProtocol.OutputRing"/> - 1).</summary>
    [FieldOffset(48)] public int PresentedIndex;

    /// <summary>Output ring generation; each new worker creates new textures (<see cref="CompositorProtocol.OutputTexture"/>).</summary>
    [FieldOffset(52)] public int OutputGeneration;

    /// <summary>
    /// Output ring texture size, published with its generation. A frame may be smaller than its texture (a resized player keeps the
    /// ring while it fits); the slot's frame is its top-left <see cref="OutputContentSize"/>.
    /// </summary>
    [FieldOffset(56)] public int OutputWidth;
    [FieldOffset(60)] public int OutputHeight;

    /// <summary>Render adapter LUID; readers must open the output on the same adapter.</summary>
    [FieldOffset(64)] public long AdapterLuid;

    /// <summary>The HRESULT behind the last failure, 0 if none.</summary>
    [FieldOffset(72)] public int LastError;
    [FieldOffset(76)] public float LastFrameGpuMs;
    [FieldOffset(80)] public float LastFrameCpuMs;
    [FieldOffset(84)] public int FramesRendered;

    /// <summary>Raised by the client after it changes the source table (the worker re-reads it).</summary>
    [FieldOffset(88)] public int SourcesVersion;

    /// <summary>Raised by the client after it changes the resource table.</summary>
    [FieldOffset(92)] public int ResourcesVersion;

    /// <summary>How long the worker took from its start (or take-over) to its first presented frame, in ms.</summary>
    [FieldOffset(96)] public float StartupMs;

    /// <summary>How many times a decoder was opened, sought, and decoded a frame (diagnostics).</summary>
    [FieldOffset(100)] public int DecoderOpens;
    [FieldOffset(104)] public int DecoderSeeks;
    [FieldOffset(108)] public int DecodedFrames;

    /// <summary>The adapter index (DXGI order) the worker created its device on.</summary>
    [FieldOffset(112)] public int AdapterIndex;

    /// <summary>1 when the device is WARP (no hardware): tests still run, decode goes through the processor.</summary>
    [FieldOffset(116)] public int IsSoftwareDevice;

    /// <summary>
    /// Diagnostics for tools and goldens: frames back-filled over a decoder-dropped gap, seeks that overshot and restarted earlier,
    /// and stream holes no frame covers (shown with the nearest frame; an export counts these as failures).
    /// </summary>
    [FieldOffset(120)] public int Stretches;
    [FieldOffset(124)] public int LateLandings;
    [FieldOffset(128)] public int MissingFrames;

    /// <summary>
    /// Client flags (VideoDecodePolicy): bit 0 forces CPU decode (hardware decoding disabled for drivers with corrupt output); bit 1 marks a
    /// background (strip) worker, which never owns a native D3D12 Video decoder.
    /// </summary>
    [FieldOffset(132)] public int SoftwareDecodeRequest;

    // ----- 136..287: Export Quality Preview (ExportLoopbackPreview), worker-written while a scene requests it -----

    /// <summary>Encode loopback state (<see cref="ExportLoopbackState"/>); Off while no scene requests it.</summary>
    [FieldOffset(136)] public int LoopbackState;

    /// <summary>The HRESULT behind <see cref="ExportLoopbackState.Failed"/> (or a missing transform's step), 0 if none.</summary>
    [FieldOffset(140)] public int LoopbackHResult;

    /// <summary>Last frame's encode-to-decode round trip (ms).</summary>
    [FieldOffset(144)] public float LoopbackRoundTripMs;

    /// <summary>Frames round-tripped since the loopback started, and how many returned too late for their slot.</summary>
    [FieldOffset(148)] public int LoopbackFramesEncoded;
    [FieldOffset(152)] public int LoopbackLateFrames;

    /// <summary>Requested codec once both encoder and decoder were found: bit 1 H.264, 2 HEVC, 4 AV1.</summary>
    [FieldOffset(156)] public int LoopbackCodecsAvailable;

    /// <summary>Encoder MFT friendly name (UTF-16, NUL-terminated) shown on the preview.</summary>
    [FieldOffset(160)] public LoopbackNameChars LoopbackEncoderName;

    /// <summary>
    /// 1 when the running encoder matches the export's encoder family and adapter (QSV on Intel, ...) or the requested software encoder;
    /// 0 for a substitute on another adapter. Second flag: 1 when only paused frames are encoded (software encoder via FFmpeg).
    /// </summary>
    [FieldOffset(288)] public int LoopbackOnAskedCard;
    [FieldOffset(292)] public int LoopbackPausedOnly;

    // ----- 296..319: per-output-slot scene number (Codex UGLY-07) -----
    // The FrameSceneHeader.FrameSequenceNumber of the frame in each slot, written with its content size while the worker holds the slot's
    // claim (OutputSlotGate.PublishWritten), so a reader holding its own claim gets the number of the picture it copies (never the global
    // PresentedSequence of a newer slot). It is also the output fence value that marks the slot whole.
    [FieldOffset(296)] public long OutputContentSequence0;
    [FieldOffset(304)] public long OutputContentSequence1;
    [FieldOffset(312)] public long OutputContentSequence2;

    /// <summary>Scene number of the frame in output slot <paramref name="index"/> (read while claimed); 0 if never drawn.</summary>
    public readonly long OutputContentSequence(int index) => index switch
    {
        0 => OutputContentSequence0,
        1 => OutputContentSequence1,
        _ => OutputContentSequence2,
    };

    /// <summary>What limits <see cref="CacheBudgetBytes"/> now (FrameCache.CapAuto, CapOff, CapDxgi, CapCommit, CapRam; FrameCache.CapName).</summary>
    [FieldOffset(320)] public int CacheBudgetCap;

    // ----- 324..415: Slice-Preview burst (Pass 5.7.1; SliceBurstSlot writes it, the worker answers SliceBurstDone) -----

    /// <summary>
    /// Client-written seqlock: odd while a burst (or its withdrawal) is being written, the next even number once it is whole; the worker
    /// takes only a burst read between two equal even versions (<see cref="SliceBurstSlot.TryRead"/>).
    /// </summary>
    [FieldOffset(324)] public int SliceBurstVersion;

    /// <summary>Client-written: valid entries of <see cref="SliceBurstMedia"/>, 0 to <see cref="CompositorProtocol.MaxSliceSlots"/> (0: withdrawn).</summary>
    [FieldOffset(328)] public int SliceBurstCount;

    /// <summary>Client-written: the source-table entry the slices are decoded from.</summary>
    [FieldOffset(332)] public int SliceBurstSourceId;

    /// <summary>Client-written: that entry's <see cref="SourceEntry.PathHash"/>; a burst for a since-changed entry is dropped, as hints are.</summary>
    [FieldOffset(336)] public long SliceBurstPathHash;

    /// <summary>
    /// Worker-written: the even <see cref="SliceBurstVersion"/> of the burst whose slices are all in the frame cache (0: none yet). A
    /// superseded burst is dropped unanswered, so only this exact version reads done (<see cref="SliceBurstSlot.IsDone"/>).
    /// </summary>
    [FieldOffset(344)] public int SliceBurstDone;

    /// <summary>Client-written: the thumbnails' short side in pixels (0: the worker's own size).</summary>
    [FieldOffset(348)] public int SliceBurstShortSide;

    /// <summary>Client-written: the slices' file seconds, left to right (<see cref="SliceBurstCount"/> valid).</summary>
    [FieldOffset(352)] public SliceBurstTimes SliceBurstMedia;

    /// <summary>
    /// Worker-written (review F13, Pass 6.0B3): the slices of the burst being decoded already in the frame cache, as (version &lt;&lt; 32) |
    /// mask (bit i: <see cref="SliceBurstMedia"/>[i]), so a progressive strip draws each cached cell without waiting for the burst's slowest
    /// slice. Only that exact version's mask counts (<see cref="SliceBurstSlot.ReadyOf"/>).
    /// </summary>
    [FieldOffset(416)] public long SliceBurstReady;

    // 424..511: free.

    // 512..1023: per-shader-slot GPU time of the last frame (ms), when the scene requests timing.
    [FieldOffset(512)] public SlotTimings SlotGpuMs;

    // 1024..1535: per-slot invocation count for that frame.
    [FieldOffset(1024)] public SlotCounts SlotRuns;

    // ----- 1536..1643: the D3D12 compositor's report (Pass 6.0A; worker-written once its device is made; all 0 from a D3D11 worker) -----

    /// <summary>The worker's graphics API (<see cref="GpuRenderBackend"/>); 0 until reported.</summary>
    [FieldOffset(1536)] public int RenderBackend;

    /// <summary>The device's raytracing ladder (<see cref="GpuRenderTier"/>), before the scene's <see cref="FrameSceneHeader.RaytracingRequest"/>.</summary>
    [FieldOffset(1540)] public int RenderTier;

    /// <summary>The highest shader model the device runs (D3D_SHADER_MODEL: 0x66 for 6.6, 0x69 for 6.9).</summary>
    [FieldOffset(1544)] public int ShaderModel;

    /// <summary>D3D12_RAYTRACING_TIER: 0 none, 10 DXR 1.0, 11 DXR 1.1, 12 DXR 1.2.</summary>
    [FieldOffset(1548)] public int RaytracingTier;

    /// <summary>The device's <see cref="GpuCapabilityFlags"/>.</summary>
    [FieldOffset(1552)] public long CapabilityFlags;

    /// <summary>The D3D12 SDK version the device runs (the Agility SDK's, e.g. 620); 0 when it is Windows' own runtime.</summary>
    [FieldOffset(1560)] public int AgilitySdkVersion;

    /// <summary>The device's highest D3D_FEATURE_LEVEL (0xc100 for 12_1).</summary>
    [FieldOffset(1564)] public int FeatureLevel;

    /// <summary>D3D12_FEATURE_DATA_D3D12_OPTIONS1 wave lane counts (the scopes' wave-intrinsic reductions size their groups by them).</summary>
    [FieldOffset(1568)] public int WaveLanesMin;
    [FieldOffset(1572)] public int WaveLanesMax;

    /// <summary>After a device removal: DRED's faulting GPU virtual address (0 none, or not captured).</summary>
    [FieldOffset(1576)] public long DredPageFaultAddress;

    /// <summary>After a device removal: D3D12_DRED_DEVICE_STATE (3 hung, 6 fault, 7 page fault; 0 unknown).</summary>
    [FieldOffset(1584)] public int DredDeviceState;

    /// <summary>After a device removal: the D3D12_AUTO_BREADCRUMB_OP the GPU completed last (-1 unknown); DRED's full trail is in the breadcrumbs.</summary>
    [FieldOffset(1588)] public int DredLastOp;

    /// <summary>Pipeline states the disk ID3D12PipelineLibrary returned, and those it had to compile, since the device was made.</summary>
    [FieldOffset(1592)] public int PipelineCacheHits;
    [FieldOffset(1596)] public int PipelineCacheMisses;

    /// <summary>The placed-resource scratch heap's size, and the upload ring's (GPU_UPLOAD or UPLOAD heap), in bytes.</summary>
    [FieldOffset(1600)] public long TransientHeapBytes;
    [FieldOffset(1608)] public long UploadRingBytes;

    /// <summary>AI bridge (6.0B): the <see cref="CompositorProtocol.AiOutputFence"/> value the worker consumed last.</summary>
    [FieldOffset(1616)] public long AiFenceValue;

    /// <summary>AI bridge (6.0B): the generation of the worker's <see cref="CompositorProtocol.AiRingHeap"/> (0 none made) and its slot count.</summary>
    [FieldOffset(1624)] public int AiRingGeneration;
    [FieldOffset(1628)] public int AiRingSlots;

    /// <summary>Dispatches the last frame ran on the async compute queue (blurs, optical flow, scopes).</summary>
    [FieldOffset(1632)] public int AsyncComputeDispatches;

    /// <summary>Resources the last frame pinned at D3D12_RESIDENCY_PRIORITY_HIGH (the active playhead's cache tiles).</summary>
    [FieldOffset(1636)] public int ResidencyPinned;

    /// <summary>
    /// How readers synchronize with the output slots (<see cref="GpuOutputSync"/>): 0 the keyed mutex (a worker from before Pass 6.0A3,
    /// retired); 1 <see cref="CompositorProtocol.OutputFence"/> waited for the slot's content sequence, with <see cref="OutputSlotGate"/>'s claims.
    /// </summary>
    [FieldOffset(1640)] public int OutputSyncKind;

    // ----- 1644..1679: the output ring's slot claims and fence (Pass 6.0A3, OutputSlotGate; append-only, so the protocol stays 9) -----

    /// <summary>Reader-written: the slot whose copy is in flight + 1 (0 none); set before it reads the slot, cleared once its copy finished.</summary>
    [FieldOffset(1644)] public int OutputReadSlot;

    /// <summary>Worker-written: the newest value signalled on <see cref="CompositorProtocol.OutputFence"/> (the last published slot's sequence).</summary>
    [FieldOffset(1648)] public long OutputFenceValue;

    /// <summary>Reader-written: the content sequence of the slot it claimed last (diagnostics: what its copy waits for).</summary>
    [FieldOffset(1656)] public long OutputReadSequence;

    /// <summary>Worker-written: the slot it is drawing into + 1 (0 none); set before its first command for the slot, cleared on publish.</summary>
    [FieldOffset(1664)] public int OutputWriteSlot;

    /// <summary>Reader-written: claims given up because the worker was drawing that slot (each a skipped frame).</summary>
    [FieldOffset(1668)] public int OutputReadAbandons;

    /// <summary>Worker-written: slots it passed over because a reader claimed them in the same instant.</summary>
    [FieldOffset(1672)] public int OutputWriteDetours;

    // Pass 6.1.2C: typed nested control blocks replacing raw Unsafe.AddByteOffset arithmetic (exact binary offsets preserved).
    [FieldOffset(1680)] public OutputSlotFencesBlock SlotFences;
    [FieldOffset(1712)] public NextGenControlBlock NextGen;
    [FieldOffset(1848)] public MultiGpuControlBlock MultiGpu;

    // (F12 takes the last int of the free control space, 2044, so the nested control blocks stay contiguous in 1680..2043.)

    /// <summary>
    /// Client-written (F12, Pass 6.0A4): nonzero once the Video Scopes asked for the worker's async-compute scopes; the request also wakes
    /// the worker, which makes Dx12Scopes on its next turn after Frame 1 (never before it, never without a request).
    /// </summary>
    [FieldOffset(2044)] public int ScopesRequested;

    // 2048..3071: last worker message (UTF-16, NUL-terminated).
    [FieldOffset(2048)] public MessageChars Message;

    // ----- 3072..4095: Instant Seek (protocol 2) -----

    /// <summary>Incremented by the client after rewriting <see cref="Hints"/>; the worker re-reads them without rendering.</summary>
    [FieldOffset(3072)] public int HintsVersion;
    [FieldOffset(3076)] public int HintCount;

    /// <summary>
    /// Client-requested frame cache cap (bytes): 0 automatic (grow on demand from baseline to the hardware ceiling, Compositor.MemoryTier),
    /// N = min(N, ceiling), -1 disables caching. The worker also stays within the OS-granted video memory budget.
    /// </summary>
    [FieldOffset(3080)] public long CacheBudgetRequest;

    /// <summary>Decode threads the client asks for: 0 automatic (two on a card, one on WARP), at most 4.</summary>
    [FieldOffset(3088)] public int DecodeThreadsRequest;

    /// <summary>1 when every media layer of the last presented frame was exact; 0 when any used the nearest available frame.</summary>
    [FieldOffset(3092)] public int PresentedExact;

    /// <summary>1 when, additionally, the next frames of every video are decoded (DecoderPool.NextFramesReady); updated every loop.</summary>
    [FieldOffset(3096)] public int PresentedAhead;

    /// <summary>
    /// Last-frame timing breakdown in ms (AvSync trace): keyed-mutex acquire, SceneRenderer.Render, flush. <see cref="LastFrameCpuMs"/>
    /// is the whole worker frame.
    /// </summary>
    [FieldOffset(3100)] public float LastAcquireMs;
    [FieldOffset(3104)] public float LastDrawMs;
    [FieldOffset(3108)] public float LastFlushMs;

    /// <summary>Decode-lane frames completed during the last draw (diagnostic for draw/decode contention).</summary>
    [FieldOffset(3112)] public int LastDrawDecodes;

    /// <summary>Textures created by the worker device since start (GpuDevice.TexturesMade; diagnostics and goldens).</summary>
    [FieldOffset(3116)] public int TexturesMade;

    // ----- 3120..3175: worker memory trim and adaptive cache -----
    // Requests are counters the client increments (Interlocked) and the worker echoes once served; unlike the single Command slot,
    // a counter is never overwritten. A starting worker (respawn, standby takeover) echoes pending counts immediately: it holds nothing.

    /// <summary>
    /// Client trim request (CompositorClient.TrimWorker, on tab deactivation): frees the cache free list, pooled and idle renderer
    /// textures, readback staging, driver allocations (IDXGIDevice3::Trim) and heap. On unified memory or cards of 4 GB or less the
    /// cached frames are freed too (CompositorWorker.TrimEmptiesCache).
    /// </summary>
    [FieldOffset(3120)] public int TrimRequests;

    /// <summary>
    /// <see cref="TrimRequests"/> count served, written after the trim completes and on start. Driver Trim and GC wait for 250 ms of
    /// idle with nothing playing, so rapid tab switches coalesce into one trim.
    /// </summary>
    [FieldOffset(3124)] public int TrimsDone;

    /// <summary>Worker private bytes (PrivateUsage, commit including video memory), updated every 2 s and after a trim.</summary>
    [FieldOffset(3128)] public long WorkerPrivateBytes;

    /// <summary>Cache free-list bytes (retired frames kept for reuse; excluded from <see cref="CacheBytes"/>).</summary>
    [FieldOffset(3136)] public long CacheFreeBytes;

    /// <summary>Client clear request (CompositorClient.ClearFrameCache): drops every frame and resets the budget to baseline.</summary>
    [FieldOffset(3144)] public int ClearRequests;

    /// <summary>The <see cref="ClearRequests"/> count the worker has served.</summary>
    [FieldOffset(3148)] public int ClearsDone;

    /// <summary>Current budget ceiling (bytes): hardware ceiling or the client maximum, whichever is lower.</summary>
    [FieldOffset(3152)] public long CacheMaximumBytes;

    /// <summary>The hardware's ceiling now (bytes): what Auto grows to at most.</summary>
    [FieldOffset(3160)] public long CacheCeilingBytes;

    /// <summary>1 GB growth steps above baseline since the cache was last cleared.</summary>
    [FieldOffset(3168)] public int CacheGrowSteps;

    /// <summary>Self-trims after 30 s idle while paused.</summary>
    [FieldOffset(3172)] public int IdleTrims;

    // ----- 3176..3199: per-output-slot content size -----
    // Size of the frame in a slot's top-left corner, written while the worker holds the slot's claim, so a reader holding its own claim
    // always sees the matching size (OutputSlotGate). 0 (never drawn) means the whole texture.
    [FieldOffset(3176)] public int OutputContentWidth0;
    [FieldOffset(3180)] public int OutputContentHeight0;
    [FieldOffset(3184)] public int OutputContentWidth1;
    [FieldOffset(3188)] public int OutputContentHeight1;
    [FieldOffset(3192)] public int OutputContentWidth2;
    [FieldOffset(3196)] public int OutputContentHeight2;

    /// <summary>
    /// Frame size in output slot <paramref name="index"/> (read while claimed), clamped to the ring
    /// (<see cref="OutputWidth"/> x <see cref="OutputHeight"/>); the whole ring when unwritten.
    /// </summary>
    public readonly (int Width, int Height) OutputContentSize(int index)
    {
        var (width, height) = index switch
        {
            0 => (OutputContentWidth0, OutputContentHeight0),
            1 => (OutputContentWidth1, OutputContentHeight1),
            _ => (OutputContentWidth2, OutputContentHeight2),
        };
        return width <= 0 || height <= 0 ? (OutputWidth, OutputHeight) : (Math.Min(width, OutputWidth), Math.Min(height, OutputHeight));
    }

    /// <summary>
    /// Worker side of <see cref="OutputContentSize"/> and <see cref="OutputContentTag"/> (<see cref="OutputSlotGate.PublishWritten"/>): written
    /// while it holds the slot's claim, with the ring generation, whether the frame was a readback, and its scene number (<see cref="OutputContentSequence"/>).
    /// </summary>
    public void SetOutputContentSize(int index, int width, int height, int generation, bool readback, long sequence)
    {
        var tag = generation * 2 + (readback ? 1 : 0);
        switch (index)
        {
            case 0: (OutputContentWidth0, OutputContentHeight0, OutputContentTag0, OutputContentSequence0) = (width, height, tag, sequence); break;
            case 1: (OutputContentWidth1, OutputContentHeight1, OutputContentTag1, OutputContentSequence1) = (width, height, tag, sequence); break;
            default: (OutputContentWidth2, OutputContentHeight2, OutputContentTag2, OutputContentSequence2) = (width, height, tag, sequence); break;
        }
    }

    // ----- 3200..3211: per-output-slot tag -----
    // Ring generation * 2, + 1 for a readback frame (capture, thumbnail, scopes; never presented). Written with the content size, so a
    // reader on an older ring can detect that the size belongs to another generation.
    [FieldOffset(3200)] public int OutputContentTag0;
    [FieldOffset(3204)] public int OutputContentTag1;
    [FieldOffset(3208)] public int OutputContentTag2;

    /// <summary>Raw size written for output slot <paramref name="index"/> (read while claimed); 0 x 0 if unwritten.</summary>
    public readonly (int Width, int Height) OutputContentWritten(int index) => index switch
    {
        0 => (OutputContentWidth0, OutputContentHeight0),
        1 => (OutputContentWidth1, OutputContentHeight1),
        _ => (OutputContentWidth2, OutputContentHeight2),
    };

    /// <summary>Tag of output slot <paramref name="index"/> (read while claimed): generation * 2, + 1 for a readback.</summary>
    public readonly int OutputContentTag(int index) => index switch
    {
        0 => OutputContentTag0,
        1 => OutputContentTag1,
        _ => OutputContentTag2,
    };

    // ----- 3212..3219: worker adapter memory model and parked-tab source policy -----
    /// <summary>
    /// Worker-written after device creation: 1 for unified memory (GpuDevice.UnifiedMemory: integrated or ARM64 GPU), else 0.
    /// The editor process never loads DXCore; it reads this (GpuPreviewEngine.UnifiedMemory).
    /// </summary>
    [FieldOffset(3212)] public int UnifiedMemory;

    /// <summary>
    /// Client-written parked-tab policy (CompositorClient.TabParking): 0 keep everything (strip, export, bench, test clients);
    /// 1 player: lean parking (playhead frame only) on unified memory or battery; 2 always lean (goldens).
    /// </summary>
    [FieldOffset(3216)] public int TabParkingRequest;

    /// <summary>
    /// Client-written FFmpeg video arguments for a software-encoder Live Encoded Preview ("-c:v libx264 -preset veryslow -crf 22"),
    /// UTF-8, NUL-terminated, max 255 bytes. Seqlock: the worker reads only between equal even <see cref="LoopbackArgumentsVersion"/> values.
    /// </summary>
    [FieldOffset(3220)] public int LoopbackArgumentsVersion;
    [FieldOffset(3224)] public LoopbackArgumentBytes LoopbackSoftwareArguments;

    // 3480..: cache counters for SeekBench: exact hits, misses, stand-in presents, frames/bytes held, active budget, last exact-frame
    // latency, and exact hits that were decoded ahead (hints, pre-roll, play-ahead).
    [FieldOffset(3480)] public long CacheHits;
    [FieldOffset(3488)] public long CacheMisses;
    [FieldOffset(3496)] public long ApproximatePresents;
    [FieldOffset(3504)] public long CacheBytes;
    [FieldOffset(3512)] public long CacheBudgetBytes;
    [FieldOffset(3520)] public int CachedFrames;
    [FieldOffset(3524)] public float LastExactLatencyMs;
    [FieldOffset(3528)] public float WorstExactLatencyMs;
    [FieldOffset(3532)] public int BusyDecodeThreads;
    [FieldOffset(3536)] public long PredictedHits;
    [FieldOffset(3544)] public long Evictions;

    // ----- 3552..3583: client readback frame (FlagReadback: GPU exports, filmstrips) -----

    /// <summary>The <see cref="FrameSceneHeader.FrameSequenceNumber"/> of the frame last written into the readback section.</summary>
    [FieldOffset(3552)] public long ReadbackSequence;

    /// <summary>The readback section's size in bytes (set by the client with <see cref="ReadbackGeneration"/>).</summary>
    [FieldOffset(3560)] public long ReadbackCapacity;

    /// <summary>Incremented by the client whenever it recreates the section (<see cref="CompositorProtocol.ReadbackSection"/>).</summary>
    [FieldOffset(3568)] public int ReadbackGeneration;

    /// <summary>The frame written: its size, and the bytes of one row (BGRA8, rows packed).</summary>
    [FieldOffset(3572)] public int ReadbackWidth;
    [FieldOffset(3576)] public int ReadbackHeight;
    [FieldOffset(3580)] public int ReadbackRowBytes;

    // ----- 3584..4095: seek hints (protocol 3) -----

    /// <summary>
    /// Up to 16 predicted times/ranges (scrub target, upcoming cuts, timeline hover); <see cref="HintCount"/> valid, re-read when
    /// <see cref="HintsVersion"/> changes.
    /// </summary>
    [FieldOffset(3584)] public SeekHints Hints;
}

/// <summary>Seek hint kind (<see cref="GpuSeekHint.Kind"/>), declared in urgency order.</summary>
public enum GpuSeekHintKind
{
    None = 0,
    /// <summary>Where a scrub is heading (its speed carried a little ahead).</summary>
    ScrubAhead = 1,
    /// <summary>The moment under the pointer while it rests on the timeline: a click there is likely.</summary>
    Pointer = 2,
    /// <summary>
    /// Upcoming cut within the lookahead horizon: pre-decode the first <see cref="GpuSeekHint.Span"/> (capped at clip length) of the
    /// clip starting at <see cref="GpuSeekHint.At"/>; pinned in cache until the hint is withdrawn.
    /// </summary>
    CutEntry = 3,
    /// <summary>The playhead itself: its neighbourhood decoded in idle time (frame steps, J/K/L).</summary>
    Playhead = 4,
    /// <summary>Timeline hover: short play-ahead (<see cref="GpuSeekHint.Span"/>) from the hovered time so click-and-play starts instantly.</summary>
    HoverRoll = 5,
    /// <summary>
    /// Likely next tab or pending drop: <see cref="HoverRoll"/>-style play-ahead decoded only when idle (never while the active tab
    /// plays, scrubs or awaits a frame).
    /// </summary>
    TabRoll = 6,
}

/// <summary>
/// Seek hint (32 bytes, protocol 3): source-table entry, file time, and optional range length.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
public struct GpuSeekHint
{
    [FieldOffset(0)] public int SourceId;
    [FieldOffset(4)] public int Kind;
    [FieldOffset(8)] public double MediaSeconds;

    /// <summary>Source path hash (<see cref="SourceEntry.PathHash"/>); hints for a since-changed entry are dropped.</summary>
    [FieldOffset(16)] public long PathHash;

    /// <summary>Range length past <see cref="MediaSeconds"/> in file seconds (0: single frame).</summary>
    [FieldOffset(24)] public float Span;

    /// <summary>Sequence time the frames are needed (e.g. a cut); earlier hints of the same kind decode first.</summary>
    [FieldOffset(28)] public float At;
}

[InlineArray(CompositorProtocol.MaxHints)]
public struct SeekHints
{
    private GpuSeekHint _first;
}

/// <summary>A Slice-Preview burst's file times (64 bytes at <see cref="ControlBlock.SliceBurstMedia"/>).</summary>
[InlineArray(CompositorProtocol.MaxSliceSlots)]
public struct SliceBurstTimes
{
    private double _first;
}

/// <summary>A whole Slice-Preview burst as <see cref="SliceBurstSlot.TryRead"/> saw it: a copy, so the control block may move on.</summary>
public struct SliceBurst
{
    /// <summary>The even <see cref="ControlBlock.SliceBurstVersion"/> it was read under (what the worker answers once it is decoded).</summary>
    public int Version;

    /// <summary>Valid entries of <see cref="Media"/> (0: no burst, or withdrawn).</summary>
    public int Count;

    public int SourceId;
    public long PathHash;
    public int ShortSide;
    public SliceBurstTimes Media;
}

/// <summary>
/// The Slice-Preview burst in the control block (Pass 5.7.1): the client posts one file's neighbour times around the playhead, the
/// worker decodes them into its frame cache ahead of background work (never ahead of the visible frame) and answers with
/// <see cref="ControlBlock.SliceBurstDone"/>. One writer per side: the client posts, the worker answers. A seqlock guards the payload
/// (<see cref="Post"/> makes the version odd before writing and the next even number after; <see cref="TryRead"/> takes only a payload
/// read between two equal even versions), and the worker drops a burst a newer one supersedes, unanswered.
/// </summary>
public static class SliceBurstSlot
{
    /// <summary>
    /// Writes a burst (at most <see cref="CompositorProtocol.MaxSliceSlots"/> times; non-finite or negative ones are dropped, the rest
    /// kept in order), or with no times withdraws it, under an odd version, then publishes the next even one. Returns the burst's
    /// (even) version, 0 when withdrawn.
    /// </summary>
    public static int Post(ref ControlBlock control, int sourceId, long pathHash, ReadOnlySpan<double> mediaSeconds, int shortSide)
    {
        // Odd before any payload field moves (Interlocked: a full fence, so no payload store is seen before it); an interrupted post
        // left it odd, so step on to the next odd number.
        var writing = Interlocked.Increment(ref control.SliceBurstVersion);
        if ((writing & 1) == 0)
            writing = Interlocked.Increment(ref control.SliceBurstVersion);

        var count = 0;
        foreach (var seconds in mediaSeconds)
        {
            if (count == CompositorProtocol.MaxSliceSlots)
                break;
            if (double.IsFinite(seconds) && seconds >= 0)
                control.SliceBurstMedia[count++] = seconds;
        }

        if (sourceId < 0)
            count = 0;
        control.SliceBurstSourceId = count > 0 ? sourceId : -1;
        control.SliceBurstPathHash = count > 0 ? pathHash : 0;
        control.SliceBurstShortSide = Math.Max(shortSide, 0);
        control.SliceBurstCount = count;

        // Release: every payload store is visible before the even version that publishes it.
        var version = writing + 1;
        Volatile.Write(ref control.SliceBurstVersion, version);
        return count > 0 ? version : 0;
    }

    /// <summary>
    /// The newest whole burst (the worker's side of the seqlock). False while a post is being written (odd version) or when one landed
    /// during the read (the version moved): read again next turn. Version 0 (never posted) reads as no burst.
    /// </summary>
    public static bool TryRead(ref ControlBlock control, out SliceBurst burst)
    {
        burst = default;
        var version = Volatile.Read(ref control.SliceBurstVersion);
        if ((version & 1) != 0)
            return false;

        burst.Count = Math.Clamp(control.SliceBurstCount, 0, CompositorProtocol.MaxSliceSlots);
        burst.SourceId = control.SliceBurstSourceId;
        burst.PathHash = control.SliceBurstPathHash;
        burst.ShortSide = control.SliceBurstShortSide;
        burst.Media = control.SliceBurstMedia;

        // Every payload load completes before the version is read again.
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref control.SliceBurstVersion) != version)
        {
            burst = default;
            return false;
        }

        burst.Version = version;
        return true;
    }

    /// <summary>
    /// The worker has decoded every slice of burst <paramref name="version"/>: that exact (even) version, so a burst superseded before it
    /// was decoded never reads done, even once the newer one is. Never for 0 or an odd version.
    /// </summary>
    public static bool IsDone(ref ControlBlock control, int version) =>
        version > 0 && (version & 1) == 0 && Volatile.Read(ref control.SliceBurstDone) == version;

    /// <summary>The worker's side (review F13): the slices of burst <paramref name="version"/> in the frame cache now (bit i: slice i), in one store.</summary>
    public static void PublishReady(ref ControlBlock control, int version, int mask) =>
        Volatile.Write(ref control.SliceBurstReady, ((long)version << 32) | (uint)(mask & ((1 << CompositorProtocol.MaxSliceSlots) - 1)));

    /// <summary>The slices of burst <paramref name="version"/> the worker last published cached (bit i: slice i); 0 for another burst's, 0 or an odd version.</summary>
    public static int ReadyOf(ref ControlBlock control, int version)
    {
        if (version <= 0 || (version & 1) != 0)
            return 0;
        var ready = Volatile.Read(ref control.SliceBurstReady);
        return (int)(ready >> 32) == version ? (int)(uint)ready : 0;
    }
}

/// <summary>One float per shader slot number, 0 to 127.</summary>
[InlineArray(128)]
public struct SlotTimings
{
    private float _first;
}

[InlineArray(128)]
public struct SlotCounts
{
    private int _first;
}

[InlineArray(512)]
public struct MessageChars
{
    private char _first;
}

/// <summary>The encoder's name in the control block (64 UTF-16 characters, 128 bytes).</summary>
[InlineArray(64)]
public struct LoopbackNameChars
{
    private char _first;
}

/// <summary>Software-encoder FFmpeg video arguments in the control block: 256 bytes UTF-8, NUL-terminated.</summary>
[InlineArray(256)]
public struct LoopbackArgumentBytes
{
    private byte _first;
}

/// <summary>Export Quality Preview loopback state (<see cref="ControlBlock.LoopbackState"/>).</summary>
public enum ExportLoopbackState
{
    Off = 0,

    /// <summary>Encoder and decoder being created (first frame after enable or a settings change).</summary>
    Starting = 1,

    /// <summary>Frames go through the encoder and the decoder and the player shows them.</summary>
    Running = 2,

    /// <summary>No hardware encoder of the codec on this PC: the plain picture is shown.</summary>
    NoEncoder = 3,

    /// <summary>Encoder found but no decoder (HEVC/AV1 need Store extensions); the source picture is shown.</summary>
    NoDecoder = 4,

    /// <summary>The export's codec has no Media Foundation loopback (VP9, ProRes, DNxHR, GIF, a stream copy).</summary>
    Unsupported = 5,

    /// <summary>Encoder or decoder failed (<see cref="ControlBlock.LoopbackHResult"/>); the source picture is shown.</summary>
    Failed = 6,

    /// <summary>Not in this view (the 3D exploded view, a clip's source shown alone).</summary>
    Unavailable = 7,
}

/// <summary>
/// Per-frame scene header of a 64 KB slot: canvas, clock, camera. Layers follow bottom-first at <see cref="FrameScene.LayersOffset"/>.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = FrameScene.HeaderBytes)]
public struct FrameSceneHeader
{
    /// <summary>Incremented per published scene; echoed by the worker in <see cref="ControlBlock.PresentedSequence"/>.</summary>
    [FieldOffset(0)] public long FrameSequenceNumber;
    [FieldOffset(8)] public double PlayheadSeconds;
    [FieldOffset(16)] public int IsPlaying;

    /// <summary>Canvas size in pixels (1920 x 1080, 1080 x 1920, ...); layer boxes use this space.</summary>
    [FieldOffset(20)] public int CanvasWidth;
    [FieldOffset(24)] public int CanvasHeight;

    /// <summary>0 flat composite; 1 3D Exploded View layer stack.</summary>
    [FieldOffset(28)] public int ViewMode;
    [FieldOffset(32)] public float CameraYaw;
    [FieldOffset(36)] public float CameraPitch;
    [FieldOffset(40)] public float CameraZoom;
    [FieldOffset(44)] public float ExplodedZSpread;
    [FieldOffset(48)] public int ActiveLayerCount;

    /// <summary>
    /// Bit 0: time every pass (<see cref="ControlBlock.SlotGpuMs"/>); bit 1: wait for timings before presenting; bit 2: present the
    /// raw premultiplied canvas with alpha and no background (goldens).
    /// </summary>
    [FieldOffset(52)] public int Flags;

    /// <summary>What shows where no layer covers the frame (straight RGB, 0 to 1).</summary>
    [FieldOffset(56)] public float BackgroundR;
    [FieldOffset(60)] public float BackgroundG;
    [FieldOffset(64)] public float BackgroundB;

    /// <summary>The size rendered, in pixels (the player's size); 0 for the canvas's own size.</summary>
    [FieldOffset(72)] public int OutputWidth;
    [FieldOffset(76)] public int OutputHeight;

    /// <summary>
    /// With <see cref="FlagLetterbox"/>: player zoom (1 = fit) and pan as fractions of the fitted picture (centre offset = pan x size x zoom).
    /// </summary>
    [FieldOffset(80)] public float ViewScale;
    [FieldOffset(84)] public float ViewPanX;
    [FieldOffset(88)] public float ViewPanY;

    /// <summary>
    /// Edge loupe: while an edge slider is held, the clip's layer (<see cref="GpuLayerDescriptor.ClipKey"/>; 0 none) is redrawn alone
    /// at <see cref="LoupeZoom"/> x player scale around a GPU-found edge point, over a checkerboard, in a corner inset.
    /// <see cref="LoupeKind"/>: 1 feather, 2 mask, 3 matte, 4 key.
    /// </summary>
    [FieldOffset(96)] public long LoupeClipKey;
    [FieldOffset(104)] public int LoupeKind;
    [FieldOffset(108)] public float LoupeZoom;

    /// <summary>
    /// 3D Exploded View depth in plan slots (one per track, GpuScenePlan.PlaceLayers), independent of active layers so the camera
    /// centre (ExplodedCamera) stays fixed. 0 uses <see cref="ActiveLayerCount"/> (tests).
    /// </summary>
    [FieldOffset(112)] public int ExplodedDepth;

    /// <summary>
    /// Audio-reactive bus (AudioReactive.cs): band envelopes 0-1 at this frame (Bass 20-160 Hz, Mid 160 Hz-2 kHz, High 2-10 kHz;
    /// 5 ms attack, 120 ms release) driving Audio Reactive Pulse effects (SceneRenderer.Fx.cs). Uses reserved header bytes.
    /// </summary>
    [FieldOffset(116)] public float AudioBass;
    [FieldOffset(120)] public float AudioMid;
    [FieldOffset(124)] public float AudioHigh;

    /// <summary>
    /// Export Quality Preview (<see cref="FlagLoopback"/>): codec (1 H.264, 2 HEVC, 3 AV1), rate control (eAVEncCommonRateControlMode:
    /// 0 CBR, 2 unconstrained VBR, 3 quality), bitrate (kbps), quality 1-100, and quality-vs-speed 0-100. Reserved header bytes; read only with the flag.
    /// </summary>
    [FieldOffset(128)] public int LoopbackCodec;
    [FieldOffset(132)] public int LoopbackRateControl;
    [FieldOffset(136)] public int LoopbackBitrateKbps;
    [FieldOffset(140)] public int LoopbackQuality;
    [FieldOffset(144)] public int LoopbackQualityVsSpeed;

    /// <summary>Display mode: 0 encoded, 1 split wipe (source left of <see cref="LoopbackWipeX"/>), 2 difference x <see cref="LoopbackHeatGain"/>.</summary>
    [FieldOffset(148)] public int LoopbackMode;

    /// <summary>Where the wipe stands, 0..1 of the picture's width.</summary>
    [FieldOffset(152)] public float LoopbackWipeX;

    /// <summary>The export's frame rate: the rate control's budget per frame, and the samples' clock.</summary>
    [FieldOffset(156)] public float LoopbackFrameRate;

    /// <summary>Incremented when the picture may have changed; wipe/mode changes alone do not re-encode the paused frame.</summary>
    [FieldOffset(160)] public long LoopbackContentStamp;

    /// <summary>How much the difference is magnified (10 by default).</summary>
    [FieldOffset(168)] public float LoopbackHeatGain;

    /// <summary>Bit 0: bypass the codec (decoded = source NV12) so goldens can test the compare pass on any machine.</summary>
    [FieldOffset(172)] public int LoopbackTestFlags;

    /// <summary>
    /// Export Quality Preview magnifier point (<see cref="FlagLoopbackLoupe"/>) as output fractions, so DIPs and pixels never mix.
    /// The loupe magnifies the compare at <see cref="LoupeZoom"/>; an active edge loupe (<see cref="LoupeClipKey"/>) takes precedence.
    /// </summary>
    [FieldOffset(176)] public float LoopbackLoupeX;
    [FieldOffset(180)] public float LoopbackLoupeY;

    /// <summary>
    /// Dynamic Preview Scaling: fraction of the output a flat player frame renders at, upscaled by the final pass (0 or 1 = full).
    /// Ignored for readbacks, exact frames, 3D view and the loupe (SceneRenderer.DrawScale).
    /// </summary>
    [FieldOffset(184)] public float PreviewScale;

    /// <summary>
    /// Loopback encoder (<see cref="FlagLoopback"/>): family (ExportLoopbackSettings.Family: 0 MF on the compositor GPU, 1 QSV on Intel,
    /// 2 AMF on AMD, 3 NVENC on NVIDIA, 4 FFmpeg software via <see cref="ControlBlock.LoopbackSoftwareArguments"/>), export frame size
    /// (0 = canvas), 10-bit (P010/Main10), CRF, and a settings stamp; a stamp change re-encodes the paused frame without redrawing layers.
    /// </summary>
    [FieldOffset(188)] public int LoopbackFamily;
    [FieldOffset(192)] public int LoopbackEncodedWidth;
    [FieldOffset(196)] public int LoopbackEncodedHeight;
    [FieldOffset(200)] public int LoopbackTenBit;
    [FieldOffset(204)] public int LoopbackCrf;
    [FieldOffset(208)] public long LoopbackSettingsStamp;

    /// <summary>
    /// Raytraced 2.5D effects (Pass 6.0A): 0 Auto (the device's <see cref="ControlBlock.RenderTier"/>), 1 Off (drawn without the raytraced
    /// lighting), 2 the compute fallback only, 3 at most DXR 1.1 RayQuery (GpuRenderTiers.Effective).
    /// </summary>
    [FieldOffset(216)] public int RaytracingRequest;

    // 220..255: free.

    /// <summary>
    /// Bit 3 (<see cref="FlagExactFrames"/>): render only when every media layer has its exact frame (exports, filmstrips, tests);
    /// otherwise the nearest frame is shown and the frame re-renders when the exact one arrives (Instant Seek).
    /// </summary>
    /// <summary>
    /// Bit 4 (<see cref="FlagLetterbox"/>): fit the canvas into the output as the player does (centred, black bars, <see cref="ViewScale"/>,
    /// <see cref="ViewPanX"/> / <see cref="ViewPanY"/>, clipped to the picture); otherwise stretch to the output (tests, exports, filmstrips).
    /// </summary>
    /// <summary>
    /// Bit 5 (<see cref="FlagReadback"/>): also copy the frame to the client readback section (BGRA8, output size) and set
    /// <see cref="ControlBlock.ReadbackSequence"/> (GPU exports, filmstrips; never on the player path).
    /// Bit 6 (<see cref="FlagReadbackNv12"/>, with bit 5): read back GPU-converted NV12 (62 % fewer bytes); <see cref="ControlBlock.ReadbackRowBytes"/>
    /// then equals the width.
    /// </summary>
    /// <summary>
    /// Bit 8 (<see cref="FlagLoopback"/>): Export Quality Preview. Render once at canvas size, round-trip through the export codec's
    /// encoder and decoder (<see cref="LoopbackCodec"/>, ...), letterbox the compare (ExportLoopbackPreview); status in
    /// <see cref="ControlBlock.LoopbackState"/>. Requires <see cref="FlagLetterbox"/> and the flat view; never with a readback.
    /// Bit 9 (<see cref="FlagReadbackP010"/>, with bit 5): HDR readback as P010: 16-bit float target, BT.2020 NCL limited range, 10 bits
    /// MSB-aligned in 16; <see cref="ControlBlock.ReadbackRowBytes"/> is then twice the width.
    /// Bit 10 (<see cref="FlagLoopbackLoupe"/>, with bit 8): magnifier at <see cref="LoopbackLoupeX"/> / <see cref="LoopbackLoupeY"/>.
    /// </summary>
    /// <summary>
    /// Bit 7 (<see cref="FlagDepthRails"/>): draw 3D depth rails (four hairlines from the canvas corners back through the stack);
    /// always set by the editor, omitted by plane-only tests.
    /// </summary>
    public const int FlagTimePasses = 1, FlagWaitForTimings = 2, FlagRawOutput = 4, FlagExactFrames = 8, FlagLetterbox = 16, FlagReadback = 32, FlagReadbackNv12 = 64,
        FlagDepthRails = 128, FlagLoopback = 256, FlagReadbackP010 = 512, FlagLoopbackLoupe = 1024;

    /// <summary>
    /// Bit 11: the editor holds a paused playhead drag (ScrubGate): DecoderPool dwells longer on landing key frames and runs no pre-roll
    /// or scrub-ahead reads; cleared on release, whose frame chases the exact frame at once. Ignored with <see cref="FlagExactFrames"/>.
    /// </summary>
    public const int FlagScrubbing = 2048;

    /// <summary>
    /// Bit 12 (with <see cref="FlagScrubbing"/>): the held drag ghost-pauses a playing transport (play-scrub), so DecoderPool dwells only
    /// GhostScrubDwellMs on landing key frames and the exact frame is chased before GhostResume (GpuPreviewEngine.GhostDwell).
    /// </summary>
    public const int FlagGhostScrub = 4096;

    /// <summary>
    /// Bit 13 (with <see cref="FlagReadback"/>; B4, Pass 6.0A5): the client reads this frame through the readback ring (CompositorClient
    /// TryReadback finds its slot and acknowledges it), so the worker copies it into a ring slot without a GPU drain. Unset, or where the
    /// ring cannot take it, the serial readback (<see cref="ControlBlock.ReadbackSequence"/>). Set by exports.
    /// </summary>
    public const int FlagReadbackRing = 8192;

    /// <summary>
    /// Bit 14 (with <see cref="FlagExactFrames"/>; Pass 6.0B): an export's frame (GpuExport only), whose Smooth Slow-Mo RIFE in-betweens
    /// wait as an export's do (FrameGenMode.Export, FrameGeneration.ExportCeilingMilliseconds). Filmstrips, strips and other exact renders
    /// leave it unset and keep a paused frame's bounds.
    /// </summary>
    public const int FlagExport = 16384;
}

/// <summary>
/// One layer: source, source crop, canvas box, blend, and up to 16 ordered effect packets (<see cref="GpuEffectPacket"/>, from
/// <c>EffectInstance.EvaluateGpuPacket</c> and <c>TransitionStyles.GpuPacket</c>). Composite-stage packets (TransformComposite,
/// DropShadow, BlendMode, transitions 64-68) apply at composite time regardless of list position.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = FrameScene.LayerBytes)]
public struct GpuLayerDescriptor
{
    /// <summary>A hash of the clip's id (diagnostics and per-clip history such as decode position).</summary>
    [FieldOffset(0)] public long ClipKey;

    /// <summary>Source path hash (<see cref="SourceEntry.PathHash"/>), guarding against a changed source-table entry.</summary>
    [FieldOffset(8)] public long SourcePathHash;
    [FieldOffset(16)] public int SourceId;
    [FieldOffset(20)] public int SourceKind;

    /// <summary>Source time to show, in file seconds (first frame = 0).</summary>
    [FieldOffset(24)] public double MediaSeconds;

    /// <summary>The part of the source shown, as fractions of its width and height: left, top, right and bottom edges.</summary>
    [FieldOffset(32)] public float CropLeft;
    [FieldOffset(36)] public float CropTop;
    [FieldOffset(40)] public float CropRight;
    [FieldOffset(44)] public float CropBottom;

    /// <summary>The layer's box on the canvas in canvas pixels (before rotation): its top left corner and size.</summary>
    [FieldOffset(48)] public float X;
    [FieldOffset(52)] public float Y;
    [FieldOffset(56)] public float Width;
    [FieldOffset(60)] public float Height;

    /// <summary>Degrees clockwise about the anchor.</summary>
    [FieldOffset(64)] public float Rotation;

    /// <summary>The point it turns about, as fractions of the box (0.5, 0.5 its middle).</summary>
    [FieldOffset(68)] public float AnchorX;
    [FieldOffset(72)] public float AnchorY;

    /// <summary>0 to 1, multiplied with the TransformComposite packet's opacity when there is one.</summary>
    [FieldOffset(76)] public float Opacity;

    /// <summary>0 normal, 1 multiply, 2 screen, 3 add, 4 overlay, 5 soft light, 6 hard light, 7 difference (the Blend Mode card's choices).</summary>
    [FieldOffset(80)] public int BlendMode;

    /// <summary>Blur-fill background radius in canvas pixels (0 off).</summary>
    [FieldOffset(84)] public float BlurFillRadius;
    [FieldOffset(88)] public int BlurFillPasses;

    /// <summary>The blurred background's brightness change, -0.5 to 0 (eq's brightness).</summary>
    [FieldOffset(92)] public float BlurFillDim;

    /// <summary>The mask (a <see cref="GpuResourceKind.Mask2D"/> resource) for the LayerMask packet; -1 none.</summary>
    [FieldOffset(96)] public int MaskResourceId;

    /// <summary>The LUT (a <see cref="GpuResourceKind.Lut3D"/> resource) for the Lut3D packet; -1 none.</summary>
    [FieldOffset(100)] public int LutResourceId;

    /// <summary>The curve (a <see cref="GpuResourceKind.Curve1D"/> resource) for the ToneCurve packet; -1 none.</summary>
    [FieldOffset(104)] public int CurveResourceId;

    /// <summary>The picture of a <see cref="GpuSourceKind.Still"/> layer; -1 none.</summary>
    [FieldOffset(108)] public int StillResourceId;

    /// <summary>A <see cref="GpuSourceKind.SolidColor"/> layer's colour, or a pattern's tint (straight RGBA, 0 to 1).</summary>
    [FieldOffset(112)] public float SolidR;
    [FieldOffset(116)] public float SolidG;
    [FieldOffset(120)] public float SolidB;
    [FieldOffset(124)] public float SolidA;

    /// <summary>A <see cref="GpuSourceKind.TestPattern"/>: 0 colour bars, 1 gradient ramp, 2 checkerboard, 3 radial target.</summary>
    [FieldOffset(128)] public int PatternKind;

    /// <summary>Bit 0 visible (else skipped); bit 1 adjustment layer (effects apply to the canvas under its box); other bits below.</summary>
    [FieldOffset(132)] public int Flags;

    /// <summary>3D Exploded View stack slot.</summary>
    [FieldOffset(136)] public float ZDepth;
    [FieldOffset(140)] public int EffectCount;
    [FieldOffset(144)] public EffectPackets Effects;

    // ----- Motion Blur shutter: layer placement at shutter open/close and the previous source time -----

    /// <summary>Box and rotation at shutter open (<see cref="FlagShutterPlace"/>); sub-frames interpolate toward the closing placement.</summary>
    [FieldOffset(720)] public float ShutterFromX;
    [FieldOffset(724)] public float ShutterFromY;
    [FieldOffset(728)] public float ShutterFromWidth;
    [FieldOffset(732)] public float ShutterFromHeight;
    [FieldOffset(736)] public float ShutterFromRotation;
    [FieldOffset(740)] public float ShutterToX;
    [FieldOffset(744)] public float ShutterToY;
    [FieldOffset(748)] public float ShutterToWidth;
    [FieldOffset(752)] public float ShutterToHeight;
    [FieldOffset(756)] public float ShutterToRotation;

    /// <summary>
    /// With <see cref="FlagPreviousMoment"/>: file time one sequence frame earlier (media layers, so speed ramps blur correctly), or
    /// sequence time one frame earlier (adjustment layers, to detect jumps).
    /// </summary>
    [FieldOffset(760)] public double PreviousMoment;

    /// <summary>
    /// True 3D tilt in degrees about the anchor: Pitch (top away) and Yaw (right edge away), applied after <see cref="Rotation"/> (Roll)
    /// and drawn in perspective (Matrix4.Box). Both 0 renders flat.
    /// </summary>
    [FieldOffset(768)] public float TiltX;
    [FieldOffset(772)] public float TiltY;

    /// <summary>
    /// The layer's reserved bindless SRV slots the AI worker fills (Pass 6.0A seam, 6.0B producer): bit 0 Depth, bit 1 MotionVectors,
    /// bit 2 AiMatte (<see cref="AiDepth"/>...). The D3D12 worker writes the AI ring's matching outputs into the layer's slots of the
    /// bindless heap (Dx12Bindless.LayerSlot) and a null view where a bit is clear or no result is ready, so shaders sample 0, never junk.
    /// </summary>
    [FieldOffset(776)] public int AiInputs;

    /// <summary>
    /// Which AI ring frame the layer reads (a <see cref="CompositorProtocol.AiOutputFence"/> value); 0 the newest result for the layer's
    /// source at <see cref="MediaSeconds"/>.
    /// </summary>
    [FieldOffset(780)] public int AiFrameTag;

    public const int AiDepth = 1, AiMotionVectors = 2, AiMatte = 4;

    /// <summary>
    /// Bit 2 (<see cref="FlagBlurFillOnly"/>): draw only the full-frame blurred background. Bit 3 (<see cref="FlagSelected"/>): selected
    /// clip (outlined in 3D view). Bit 4 (<see cref="FlagSelectedTrack"/>): another clip on the selected track (fainter outline so the
    /// plane never blinks across cuts). Bits 5-6: shutter fields valid (<see cref="FlagShutterPlace"/>, <see cref="FlagPreviousMoment"/>).
    /// </summary>
    public const int FlagVisible = 1, FlagAdjustment = 2, FlagBlurFillOnly = 4, FlagSelected = 8, FlagSelectedTrack = 16, FlagShutterPlace = 32, FlagPreviousMoment = 64;

    /// <summary>
    /// Deinterlace: top field only, line-doubled, to remove combing (PSYuvSource).
    /// </summary>
    public const int FlagDeinterlace = 128;

    /// <summary>
    /// Tone-map PQ/HLG to BT.709 SDR with the Hable curve, matching FFmpeg zscale+tonemap (PSYuvSource); SDR sources pass through.
    /// </summary>
    public const int FlagToneMapSdr = 256;

    /// <summary>
    /// Smooth Slow-Mo: below 1x speed, synthesize in-between frames by optical flow (SceneRenderer.Interpolate.cs) instead of repeating.
    /// </summary>
    public const int FlagInterpolate = 512;

    /// <summary>
    /// Liquid Glass active-word caption highlight (Pass 6.0A): the layer's <see cref="GpuLayerExtension"/> entry carries the spring pill
    /// (<see cref="CompositorSharedMemory.LayerExtension"/>). Without this bit the worker never reads the entry, so a stale one is harmless.
    /// </summary>
    public const int FlagLiquidGlass = 1024;

    /// <summary>
    /// Pass 6.0.3 striping (bits 12-13): the cross-adapter decode lane that decodes this layer, plus one (0: the Compositor GPU's own), written
    /// by the editor before the scene is published (DecodeStriping.WithLane, DecodeStripeAssigner); the primary skips its local decode while
    /// that lane is healthy (RemoteDecode).
    /// </summary>
    public const int CrossAdapterLaneShift = 12, CrossAdapterLaneMask = 3 << CrossAdapterLaneShift;
}

/// <summary>
/// A layer's extension (128 bytes, the same index as its <see cref="GpuLayerDescriptor"/>), in the scene slot after the 64 layers
/// (<see cref="FrameScene.ExtensionsOffset"/>; Pass 6.0A, append-only: the layer stride stays 784 bytes and
/// <see cref="CompositorProtocol.Version"/> is unchanged). Read only for a layer with <see cref="GpuLayerDescriptor.FlagLiquidGlass"/>.
/// <para>
/// Liquid Glass: a rounded pill (a signed-distance field) that glides and morphs across the spoken word (cue.WordAt(t)) and refracts the
/// video beneath it through Snell's law at its rim, with RGB dispersion, a Fresnel rim highlight and backdrop-luma adaptive tint. The
/// client evaluates the spring analytically at the frame's time (so preview and GpuExport draw the same pill); the worker only draws.
/// Geometry is in canvas pixels, as the layer's own box.
/// </para>
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = FrameScene.ExtensionBytes)]
public struct GpuLayerExtension
{
    /// <summary>0 none, 1 a Liquid Glass pill (<see cref="KindLiquidGlass"/>).</summary>
    [FieldOffset(0)] public int Kind;

    /// <summary>Bit 0 RGB dispersion, bit 1 backdrop-luma adaptive tint, bit 2 squash and stretch along the spring's velocity.</summary>
    [FieldOffset(4)] public int GlassFlags;

    /// <summary>The pill's centre and half size on the canvas, in canvas pixels, and its corner radius (clamped to the smaller half size).</summary>
    [FieldOffset(8)] public float PillCenterX;
    [FieldOffset(12)] public float PillCenterY;
    [FieldOffset(16)] public float PillHalfWidth;
    [FieldOffset(20)] public float PillHalfHeight;
    [FieldOffset(24)] public float PillCornerRadius;

    /// <summary>The spring's velocity, canvas pixels per second (the pill stretches along it with <see cref="GlassFlagStretch"/>).</summary>
    [FieldOffset(28)] public float PillVelocityX;
    [FieldOffset(32)] public float PillVelocityY;

    /// <summary>The glass's refractive index (1 no bend; window glass 1.5) and the depth of its rim bevel, in canvas pixels.</summary>
    [FieldOffset(36)] public float RefractiveIndex;
    [FieldOffset(40)] public float LensDepth;

    /// <summary>0 to 1: the spread of the red and blue indices about green at the rim (chromatic dispersion).</summary>
    [FieldOffset(44)] public float Dispersion;

    /// <summary>0 to 1: the Fresnel rim highlight and the top-lit specular; the light's angle in radians (0 from the top).</summary>
    [FieldOffset(48)] public float FresnelRim;
    [FieldOffset(52)] public float Specular;
    [FieldOffset(56)] public float LightAngle;

    /// <summary>The backdrop's linear-FP16 SPD mip level sampled under the glass (0 sharp; fractional levels blend): the frost.</summary>
    [FieldOffset(60)] public float FrostMip;

    /// <summary>The tint (straight linear RGB) and its strength, 0 to 1.</summary>
    [FieldOffset(64)] public float TintR;
    [FieldOffset(68)] public float TintG;
    [FieldOffset(72)] public float TintB;
    [FieldOffset(76)] public float TintStrength;

    /// <summary>0 to 1: how far the tint darkens over a bright backdrop and lightens over a dark one, so the word stays legible.</summary>
    [FieldOffset(80)] public float LumaAdapt;

    /// <summary>0 to 1: the whole pill's opacity (its fade in and out at the cue's ends).</summary>
    [FieldOffset(84)] public float Opacity;

    /// <summary>The cue's active word (-1 between words) and how far through it the frame is, 0 to 1.</summary>
    [FieldOffset(88)] public int WordIndex;
    [FieldOffset(92)] public float WordProgress;

    // 96..127: free.

    public const int KindNone = 0, KindLiquidGlass = 1;

    public const int GlassFlagDispersion = 1, GlassFlagAdaptiveTint = 2, GlassFlagStretch = 4;
}

/// <summary>The 16 packets of a layer, 36 bytes each (<see cref="GpuEffectPacket.SizeInBytes"/>), back to back.</summary>
[InlineArray(CompositorProtocol.MaxEffectsPerLayer)]
public struct EffectPackets
{
    private GpuEffectPacket _first;
}

/// <summary>The sizes and offsets of a scene slot.</summary>
public static class FrameScene
{
    public const int HeaderBytes = 256;
    public const int LayerBytes = 784;
    public const int LayersOffset = HeaderBytes;

    /// <summary>The layer extensions (<see cref="GpuLayerExtension"/>), one per layer slot, after the 64 layers (Pass 6.0A).</summary>
    public const int ExtensionsOffset = LayersOffset + CompositorProtocol.MaxLayers * LayerBytes;
    public const int ExtensionBytes = 128;

    /// <summary>Compile-time check that the extensions start 16-byte aligned (a misaligned table fails the build here: CS0020).</summary>
    internal const int ExtensionsAligned = 1 / (ExtensionsOffset % 16 == 0 ? 1 : 0);
}

/// <summary>A media file the layers can draw from: an entry of the source table (1 KB).</summary>
[StructLayout(LayoutKind.Explicit, Size = CompositorProtocol.SourceEntryBytes)]
public struct SourceEntry
{
    /// <summary>Raised by the client whenever the entry changes; 0 an empty entry.</summary>
    [FieldOffset(0)] public int Generation;
    [FieldOffset(4)] public int Kind;

    /// <summary>Which video stream of the file (0 the first).</summary>
    [FieldOffset(8)] public int StreamIndex;

    /// <summary>I-frame time count in the source's section (<see cref="CompositorProtocol.IFrameSection"/>); 0 none.</summary>
    [FieldOffset(12)] public int IFrameCount;
    [FieldOffset(16)] public long PathHash;

    /// <summary>Where the file's own time 0 lies in its container (its first video frame's time), seconds.</summary>
    [FieldOffset(24)] public double VideoStart;

    [FieldOffset(32)] public PathChars Path;
}

[InlineArray(CompositorProtocol.MaxPathChars)]
public struct PathChars
{
    private char _first;
}

/// <summary>Resource-table entry (128 B) for a client-supplied texture; pixels live in a separate section.</summary>
[StructLayout(LayoutKind.Explicit, Size = CompositorProtocol.ResourceEntryBytes)]
public struct ResourceEntry
{
    [FieldOffset(0)] public int Generation;
    [FieldOffset(4)] public int Kind;
    [FieldOffset(8)] public int Width;
    [FieldOffset(12)] public int Height;
    [FieldOffset(16)] public int Depth;

    /// <summary>The section's size in bytes (the pixels, rows packed with no padding).</summary>
    [FieldOffset(20)] public int Bytes;
    [FieldOffset(24)] public long ContentHash;
}

/// <summary>
/// Layout guard: verifies each shared struct fits its stride/slot (an inline array can grow past an explicit Size, which is only a
/// minimum, and overwrite its neighbour).
/// </summary>
public static class SharedLayout
{
    private static bool _verified;

    /// <summary>Throws <see cref="InvalidOperationException"/> when a shared struct does not fit the layout's constants.</summary>
    public static void Verify()
    {
        if (_verified)
            return;

        var problems = new List<string>();
        void Fits(string name, int size, int room, bool exact)
        {
            if (exact ? size != room : size > room)
                problems.Add(string.Create(CultureInfo.InvariantCulture, $"{name} is {size} bytes, its room {room}{(exact ? " (must match)" : "")}"));
        }

        Fits(nameof(ControlBlock), Unsafe.SizeOf<ControlBlock>(), CompositorProtocol.ControlBytes, exact: false);
        Fits(nameof(FrameSceneHeader), Unsafe.SizeOf<FrameSceneHeader>(), FrameScene.HeaderBytes, exact: false);
        Fits(nameof(GpuLayerDescriptor), Unsafe.SizeOf<GpuLayerDescriptor>(), FrameScene.LayerBytes, exact: true);
        Fits("a scene slot's layers", FrameScene.LayersOffset + CompositorProtocol.MaxLayers * FrameScene.LayerBytes, CompositorProtocol.SceneBytes, exact: false);
        Fits(nameof(GpuLayerExtension), Unsafe.SizeOf<GpuLayerExtension>(), FrameScene.ExtensionBytes, exact: true);
        Fits("a scene slot's layers and their extensions", FrameScene.ExtensionsOffset + CompositorProtocol.MaxLayers * FrameScene.ExtensionBytes, CompositorProtocol.SceneBytes, exact: false);
        Fits(nameof(SourceEntry), Unsafe.SizeOf<SourceEntry>(), CompositorProtocol.SourceEntryBytes, exact: true);
        Fits(nameof(ResourceEntry), Unsafe.SizeOf<ResourceEntry>(), CompositorProtocol.ResourceEntryBytes, exact: true);
        ControlBlockLayout.Verify(problems);
        if (problems.Count > 0)
            throw new InvalidOperationException("The compositor's shared layout does not fit its structs: " + string.Join("; ", problems));
        _verified = true;
    }
}

/// <summary>
/// Shared mapping as held by either process: typed views plus the lock-free scene triple buffer. The client owns the writer slot,
/// the worker the reader slot; neither side ever blocks.
/// </summary>
public sealed unsafe class CompositorSharedMemory : IDisposable
{
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _base;
    private int _writerSlot;

    public string BaseName { get; }

    private CompositorSharedMemory(string baseName, MemoryMappedFile file)
    {
        SharedLayout.Verify();
        BaseName = baseName;
        _file = file;
        _view = file.CreateViewAccessor(0, CompositorProtocol.TotalBytes, MemoryMappedFileAccess.ReadWrite);
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        _base = pointer + _view.PointerOffset;
    }

    /// <summary>Creates a zeroed control plane (client side) with the triple buffer initialized.</summary>
    public static CompositorSharedMemory Create(string baseName)
    {
        var memory = new CompositorSharedMemory(baseName, MemoryMappedFile.CreateNew(baseName, CompositorProtocol.TotalBytes, MemoryMappedFileAccess.ReadWrite));
        new Span<byte>(memory._base, CompositorProtocol.TotalBytes).Clear();
        ref var control = ref memory.Control;
        control.Magic = CompositorProtocol.Magic;
        control.Version = CompositorProtocol.Version;
        control.ClientPid = Environment.ProcessId;

        // Writer in slot 0, the last published 1 (not new), the reader in 2.
        memory._writerSlot = 0;
        control.SceneState = 1;
        control.ReaderSlot = 2;
        return memory;
    }

    /// <summary>Opens the client's control plane (worker side); null when missing or of another protocol version.</summary>
    public static CompositorSharedMemory? Open(string baseName)
    {
        try
        {
            var memory = new CompositorSharedMemory(baseName, MemoryMappedFile.OpenExisting(baseName, MemoryMappedFileRights.ReadWrite));
            if (memory.Control.Magic == CompositorProtocol.Magic && memory.Control.Version == CompositorProtocol.Version)
                return memory;
            memory.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    public byte* Base => _base;

    public ref ControlBlock Control => ref Unsafe.AsRef<ControlBlock>(_base + CompositorProtocol.ControlOffset);

    /// <summary>A scene slot's 64 KB.</summary>
    public Span<byte> Scene(int slot) => new(_base + CompositorProtocol.SceneOffset + slot * CompositorProtocol.SceneBytes, CompositorProtocol.SceneBytes);

    public ref FrameSceneHeader SceneHeader(int slot) => ref Unsafe.AsRef<FrameSceneHeader>(_base + CompositorProtocol.SceneOffset + slot * CompositorProtocol.SceneBytes);

    public ref GpuLayerDescriptor Layer(int slot, int index) =>
        ref Unsafe.AsRef<GpuLayerDescriptor>(_base + CompositorProtocol.SceneOffset + slot * CompositorProtocol.SceneBytes + FrameScene.LayersOffset + index * FrameScene.LayerBytes);

    /// <summary>A layer's extension (<see cref="GpuLayerExtension"/>; read only for a layer with <see cref="GpuLayerDescriptor.FlagLiquidGlass"/>).</summary>
    public ref GpuLayerExtension LayerExtension(int slot, int index) =>
        ref Unsafe.AsRef<GpuLayerExtension>(_base + CompositorProtocol.SceneOffset + slot * CompositorProtocol.SceneBytes + FrameScene.ExtensionsOffset + index * FrameScene.ExtensionBytes);

    public ref SourceEntry Source(int id) => ref Unsafe.AsRef<SourceEntry>(_base + CompositorProtocol.SourceTableOffset + id * CompositorProtocol.SourceEntryBytes);

    public ref ResourceEntry Resource(int id) => ref Unsafe.AsRef<ResourceEntry>(_base + CompositorProtocol.ResourceTableOffset + id * CompositorProtocol.ResourceEntryBytes);

    private ref int State => ref Control.SceneState;

    // ----- Writer (client) -----

    /// <summary>The slot the client writes its next scene into (its own until <see cref="Publish"/>).</summary>
    public int WriterSlot => _writerSlot;

    /// <summary>Publishes the writer slot; the client receives the previously published or worker-released slot.</summary>
    public void Publish()
    {
        Thread.MemoryBarrier();
        var previous = Interlocked.Exchange(ref State, _writerSlot | 4);
        _writerSlot = previous & 3;
    }

    // ----- Reader (worker) -----

    /// <summary>
    /// Slot with the newest scene: a newly published one (taken so the client cannot overwrite it), else the last taken;
    /// <paramref name="isNew"/> reports which.
    /// </summary>
    public int TakeLatest(out bool isNew)
    {
        ref var control = ref Control;
        var reader = Volatile.Read(ref control.ReaderSlot);
        if ((Volatile.Read(ref State) & 4) == 0)
        {
            isNew = false;
            return reader;
        }

        var previous = Interlocked.Exchange(ref State, reader);
        Thread.MemoryBarrier();
        reader = previous & 3;
        Volatile.Write(ref control.ReaderSlot, reader);
        isNew = true;
        return reader;
    }

    // ----- Strings in fixed fields -----

    public static void WriteString(Span<char> field, string text)
    {
        var length = Math.Min(text.Length, field.Length - 1);
        text.AsSpan(0, length).CopyTo(field);
        field[length] = '\0';
    }

    public static string ReadString(ReadOnlySpan<char> field)
    {
        var end = field.IndexOf('\0');
        return new string(end >= 0 ? field[..end] : field);
    }

    /// <summary>The 64-bit FNV-1a hash of a path, case-folded (paths on Windows are compared without case).</summary>
    public static long PathHash(string path)
    {
        var hash = 0xcbf29ce484222325UL;
        foreach (var c in path)
        {
            hash ^= char.ToUpperInvariant(c);
            hash *= 0x100000001b3UL;
        }

        return (long)hash;
    }

    public void Dispose()
    {
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _file.Dispose();
    }
}

