using System.Globalization;
using System.Runtime.InteropServices;

namespace HandPegApp.Compositor.AiBridge;

// ----- HandPeg.AiWorker.exe: the process contract (Pass 6.0B Wave 0 spine) -----
//
// Every AI model (ONNX Runtime with DirectML or QNN; the processor last) runs in HandPeg.AiWorker.exe, never in HandPeg.exe: the editor's
// idle memory (Law 2) and its stability never depend on a model. The editor owns the worker: it starts it on first use (never before
// Frame 1, never with AppSettings.AiWorkerEnabled off), puts it in a job object capped at AiWorkerPolicy.MemoryCapBytes, and respawns it
// after a crash until AiWorkerRespawn gives up (then every feature keeps its native path for the session). Frames never cross by copy:
// the worker opens the compositor's rings by name on the same adapter (AiWorkerEndpoint.Open, the RIFE ring), waits on their input
// fences GPU-side and signals their output fences. Jobs travel through one named control mapping (AiControlLayout): a header the worker
// keeps current (state, heartbeat, memory), job slots each requester fills and publishes (Sequence last), and a payload window per slot
// for small CPU inputs and outputs (prompts, masks, PCM, words). Audio streams through lock-free rings (Audio.VoiceRingLayout).

/// <summary>The worker's lifecycle as the editor sees it.</summary>
internal enum AiWorkerState
{
    /// <summary>AI features are off (AppSettings.AiWorkerEnabled false): nothing starts.</summary>
    Off = 0,

    /// <summary>Not started yet (lazy: the first AI use starts it).</summary>
    Idle = 1,

    Starting = 2,
    Ready = 3,
    Busy = 4,

    /// <summary>Crashed, killed or hung: in-flight jobs finished <see cref="AiJobStatus.WorkerLost"/>; the next use respawns it.</summary>
    Lost = 5,

    /// <summary>Crashed too often (<see cref="AiWorkerRespawn"/>): native paths only until the settings change or HandPeg restarts.</summary>
    Fallback = 6,
}

/// <summary>What a job asks of the worker (<see cref="AiJobSlot.Kind"/>).</summary>
internal enum AiJobKind
{
    None = 0,

    /// <summary>A round trip without a model: spawn checks and the AiWorker golden.</summary>
    Ping = 1,

    /// <summary>Loads <see cref="AiJobSlot.Model"/> (the editor downloads models; the worker only loads files present).</summary>
    Prepare = 2,

    /// <summary>
    /// Runs the shared AI ring's frame <see cref="AiJobSlot.RingFrame"/> (a CompositorProtocol.AiInputFence value): the worker GPU-waits for
    /// the input fence, writes the slot's outputs, signals the output fence (the AiWorker golden's shared-ring round trip). Flags: the
    /// ring's generation (ControlBlock.AiRingGeneration) captured when the frame was packed; Width x Height: its AiRingLayout.
    /// </summary>
    RingFrame = 3,

    /// <summary>
    /// The segmentation image encoder (EdgeSAM / SAM-2); the embedding stays cached in the worker under <see cref="AiJobSlot.FrameKey"/>
    /// so refinement clicks only decode. The picture: with a zero-copy placement the shared AI ring's frame <see cref="AiJobSlot.RingFrame"/>
    /// (Flags: the ring's generation), else NV12 in the payload (Width x Height, even sides, the longest at most
    /// <see cref="AiControlLayout.SegmentSide"/>; <see cref="AiControlLayout.Nv12Bytes"/>: 1.5 MB at 1024 x 1024).
    /// </summary>
    SegmentEmbed = 4,

    /// <summary>
    /// The segmentation mask decoder: the prompt in the payload (<see cref="AiSegmentPrompt"/> points, then the lasso polygon) against
    /// FrameKey's cached embedding; the mask (8-bit, Width x Height) comes back in the payload. Without that embedding (evicted, a
    /// respawned worker) it finishes <see cref="AiJobStatus.NoEmbedding"/> and the requester posts SegmentEmbed first, then the decode again.
    /// </summary>
    SegmentDecode = 5,

    /// <summary>Drops cached embeddings: FrameKey's, or all with FrameKey 0 (the scrub moved on, Cutout Studio closed).</summary>
    EvictEmbeddings = 6,

    /// <summary>
    /// RIFE between the RIFE ring slot's FrameA and FrameB (<see cref="AiJobSlot.RingFrame"/>: the RifeInputFence value) at timestep Param0
    /// (also in the slot's Timestep plane). Flags: the ring's generation (AiWorkerProtocol.RifeRingHeap) captured when the frames were
    /// packed; Width x Height: its RifeRingLayout.
    /// </summary>
    Interpolate = 7,

    /// <summary>Starts DeepFilterNet3 streaming over the voice rings (Param0: sample rate); VoiceStop ends it (a seek restarts it).</summary>
    VoiceStart = 8,

    VoiceStop = 9,

    /// <summary>Whisper over 16 kHz mono PCM16 in the payload (Param0: the clip time of its first sample); words come back as UTF-8 lines "start end text".</summary>
    Transcribe = 10,

    /// <summary>Releases idle sessions, arenas and embeddings (tab deactivated, Settings Clear).</summary>
    Trim = 11,

    /// <summary>
    /// Pass 6.0.4 VOD chapterizer: MobileCLIP-S0 image embeddings of Param0 frames packed BGRA in the payload (Width x Height each, at most
    /// <see cref="AiControlLayout.VodFramesPerJob"/>); <see cref="VodEmbedding.Dimensions"/> float32 per frame come back, L2-normalized.
    /// ModelMissing until the model is downloaded: the editor's scanner then uses its deterministic descriptor (VodFeatures.Describe).
    /// 12, 13 and 20-21 are claimed by the keyer and Demucs handlers.
    /// </summary>
    VodEmbed = 30,
}

/// <summary>A job slot's status: the requester writes Pending, the worker Running and then a final one (<see cref="AiJobs.IsFinal"/>).</summary>
internal enum AiJobStatus
{
    Free = 0,
    Pending = 1,
    Running = 2,
    Done = 3,
    Failed = 4,
    Unsupported = 5,
    ModelMissing = 6,
    OutOfMemory = 7,

    /// <summary>The worker died with the job in flight (crash, memory cap, kill); the requester falls back.</summary>
    WorkerLost = 8,

    Cancelled = 9,
    TimedOut = 10,

    /// <summary>The job named a ring generation (Flags) the worker does not have open: the ring was remade since (a resize, a new compositor).</summary>
    StaleRing = 11,

    /// <summary>SegmentDecode found no cached embedding for its FrameKey: post SegmentEmbed again.</summary>
    NoEmbedding = 12,
}

/// <summary>The processes that post jobs: each owns its own job slots (one producer per slot range, no cross-process lock).</summary>
internal enum AiRequester
{
    Editor = 0,
    Compositor = 1,
}

internal static class AiJobs
{
    public static bool IsFinal(this AiJobStatus status) => status >= AiJobStatus.Done;
}

/// <summary>A Smart Lasso prompt point in the payload, in mask pixels: Label 1 subject, 0 background (SAM's point labels).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly record struct AiSegmentPrompt(float X, float Y, int Label);

/// <summary>Executable, arguments and the names of every shared object (all derived from a base name and a generation).</summary>
internal static class AiWorkerProtocol
{
    public const string ExecutableName = "HandPeg.AiWorker.exe";

    public const string Argument = "--ai-worker";

    /// <summary><see cref="AiControlHeader.Magic"/> ("HPAI") and the protocol version both sides check.</summary>
    public const int Magic = 0x49415048, Version = 1;

    /// <summary>The worker refreshes its heartbeat this often; the editor treats it as hung (Lost) after <see cref="HungAfterMilliseconds"/>.</summary>
    public const int HeartbeatMilliseconds = 250, HungAfterMilliseconds = 5000;

    /// <summary>Worker exit codes the editor reports (any other is a crash).</summary>
    public const int ExitParentGone = 2, ExitNoDevice = 3, ExitNoRuntime = 4, ExitOutOfMemory = 5, ExitBadArguments = 6;

    private static string Name(string baseName, string part, int generation) =>
        string.Create(CultureInfo.InvariantCulture, $"{baseName}.{part}{generation}");

    /// <summary>The control mapping (<see cref="AiControlLayout.MappingBytes"/>).</summary>
    public static string Control(string baseName, int generation) => Name(baseName, "AiCtl", generation);

    /// <summary>Auto-reset event a requester sets after publishing a job (the worker, its only waiter, scans every slot on each wake).</summary>
    public static string JobEvent(string baseName, int generation) => Name(baseName, "AiJob", generation);

    /// <summary>
    /// Auto-reset event the worker sets after finishing a job in <paramref name="requester"/>'s slots: one per requester, so neither takes
    /// the other's wake-up. Wakes coalesce: on each, the requester drains every finished slot of AiControlLayout.SlotsOf(requester).
    /// </summary>
    public static string DoneEvent(string baseName, int generation, AiRequester requester) =>
        Name(baseName, requester == AiRequester.Editor ? "AiDoneEditor" : "AiDoneCompositor", generation);

    /// <summary>The voice rings' mapping (Audio.VoiceRingLayout.MappingBytes).</summary>
    public static string VoiceRings(string baseName, int generation) => Name(baseName, "AiVoice", generation);

    /// <summary>The RIFE ring's shared heap (<see cref="RifeRingLayout"/>), made by the compositor worker on its adapter.</summary>
    public static string RifeRingHeap(string compositorBaseName, int generation) => Name(compositorBaseName, "RifeRing", generation);

    /// <summary>The RIFE ring's timeline fences: compositor to worker once a slot's frames are packed, worker to compositor once its output is written.</summary>
    public static string RifeInputFence(string compositorBaseName, int generation) => Name(compositorBaseName, "RifeIn", generation);

    public static string RifeOutputFence(string compositorBaseName, int generation) => Name(compositorBaseName, "RifeOut", generation);
}

/// <summary>The worker's command line: <c>--ai-worker base generation --parent pid --compositor name --provider p --adapter i --luid x --memory-cap bytes</c>.</summary>
internal sealed record AiWorkerArguments(string BaseName, int Generation, int ParentProcessId, string CompositorBaseName, AiExecutionProvider Provider,
    int AdapterIndex, long Luid, long MemoryCapBytes)
{
    private const string Parent = "--parent", Compositor = "--compositor", ProviderOption = "--provider", Adapter = "--adapter", LuidOption = "--luid",
        Cap = "--memory-cap";

    /// <summary>The arguments after the program path (names are single tokens: no spaces or quotes).</summary>
    public string Format()
    {
        if (!IsToken(BaseName) || !IsToken(CompositorBaseName))
            throw new ArgumentException("Shared-object names are single tokens.");
        return string.Create(CultureInfo.InvariantCulture,
            $"{AiWorkerProtocol.Argument} {BaseName} {Generation} {Parent} {ParentProcessId} {Compositor} {CompositorBaseName} {ProviderOption} {Provider} {Adapter} {AdapterIndex} {LuidOption} {Luid:X} {Cap} {MemoryCapBytes}");
    }

    /// <summary>The arguments <see cref="Format"/> wrote; null when anything is missing or malformed (the worker exits ExitBadArguments).</summary>
    public static AiWorkerArguments? Parse(IReadOnlyList<string> args)
    {
        var at = -1;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == AiWorkerProtocol.Argument)
            {
                at = i;
                break;
            }
        }

        if (at < 0 || at + 2 >= args.Count || !IsToken(args[at + 1]) || !int.TryParse(args[at + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation))
            return null;
        string? Value(string option)
        {
            for (var i = at + 3; i + 1 < args.Count; i++)
            {
                if (args[i] == option)
                    return args[i + 1];
            }

            return null;
        }

        if (!int.TryParse(Value(Parent), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parent) || Value(Compositor) is not { } compositor || !IsToken(compositor)
            || !Enum.TryParse<AiExecutionProvider>(Value(ProviderOption), ignoreCase: false, out var provider) || !Enum.IsDefined(provider)
            || !int.TryParse(Value(Adapter), NumberStyles.Integer, CultureInfo.InvariantCulture, out var adapter)
            || !long.TryParse(Value(LuidOption), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var luid)
            || !long.TryParse(Value(Cap), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cap) || cap <= 0)
        {
            return null;
        }

        return new AiWorkerArguments(args[at + 1], generation, parent, compositor, provider, adapter, luid, cap);
    }

    private static bool IsToken(string? text) => !string.IsNullOrEmpty(text) && text.AsSpan().IndexOfAny(" \t\r\n\"") < 0 && text[0] != '-';
}

/// <summary>The control mapping's header: the worker writes every field after <see cref="Version"/>, the editor only reads them.</summary>
[StructLayout(LayoutKind.Explicit, Size = AiControlLayout.HeaderBytes)]
internal unsafe struct AiControlHeader
{
    /// <summary><see cref="AiWorkerProtocol.Magic"/> and <see cref="AiWorkerProtocol.Version"/>, written by the editor when it makes the mapping.</summary>
    [FieldOffset(0)] public int Magic;
    [FieldOffset(4)] public int Version;

    [FieldOffset(8)] public int WorkerProcessId;

    /// <summary>The worker's <see cref="AiWorkerState"/> (Starting, Ready, Busy).</summary>
    [FieldOffset(12)] public int State;

    /// <summary>The worker's Environment.TickCount64, refreshed every <see cref="AiWorkerProtocol.HeartbeatMilliseconds"/>.</summary>
    [FieldOffset(16)] public long Heartbeat;

    /// <summary>The device the worker made (0 on the processor) and its <see cref="AiExecutionProvider"/>.</summary>
    [FieldOffset(24)] public long AdapterLuid;
    [FieldOffset(32)] public int Provider;

    /// <summary>Bit (1 &lt;&lt; <see cref="AiModelId"/>) per loaded model.</summary>
    [FieldOffset(36)] public int LoadedModels;

    /// <summary>The worker's private commit and the job object's cap on it.</summary>
    [FieldOffset(40)] public long PrivateBytes;
    [FieldOffset(48)] public long MemoryCapBytes;

    /// <summary>Jobs the worker finished since it started.</summary>
    [FieldOffset(56)] public long JobsDone;

    /// <summary>Segmentation embeddings cached in the worker and the newest one's FrameKey.</summary>
    [FieldOffset(64)] public int EmbeddingsCached;
    [FieldOffset(72)] public long NewestEmbedding;

    /// <summary>The RIFE ring the worker has open (0 none) and the RifeOutputFence value it signalled last.</summary>
    [FieldOffset(80)] public int RifeRingGeneration;
    [FieldOffset(88)] public long RifeFenceValue;

    /// <summary>The worker's last failure (an HRESULT or ONNX Runtime status code; 0 none).</summary>
    [FieldOffset(96)] public int LastError;

    /// <summary>
    /// Pass 6.0B2 (A1-3), editor-written: 1 while the host moves the worker to another GPU. A compositor requester posts no job while it
    /// reads 1: it writes its slot Pending, fences, reads this again and withdraws the slot when it is 1 (the host sets it, fences, then
    /// finds both slot ranges empty before it stops the worker, else reopens admission).
    /// </summary>
    [FieldOffset(100)] public int AdmissionClosed;

    /// <summary>The worker's last message (UTF-16, NUL-terminated).</summary>
    [FieldOffset(128)] public fixed char Message[AiControlLayout.MessageChars];
}

/// <summary>
/// One job. The requester fills it while <see cref="Sequence"/> is 0, writes Status Pending, then publishes Sequence (Volatile.Write) and
/// sets the job event; the worker writes Running, the outputs, the final Status (Volatile.Write) and sets the done event of the slot's
/// requester (<see cref="AiControlLayout.RequesterOf"/>); the requester reads the outputs and frees the slot (Sequence 0). Inputs and
/// outputs beyond these fields live in the slot's payload window.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = AiControlLayout.JobSlotBytes)]
internal struct AiJobSlot
{
    /// <summary>The requester's job number (grows per slot); 0 a free slot.</summary>
    [FieldOffset(0)] public long Sequence;

    /// <summary><see cref="AiJobKind"/>, <see cref="AiJobStatus"/>, <see cref="AiModelId"/>; Flags: the generation of the ring <see cref="RingFrame"/> is on.</summary>
    [FieldOffset(8)] public int Kind;
    [FieldOffset(12)] public int Status;
    [FieldOffset(16)] public int Model;
    [FieldOffset(20)] public int Flags;

    /// <summary>The frame's identity: the embedding key (source hash ^ frame) for segmentation.</summary>
    [FieldOffset(24)] public long FrameKey;

    /// <summary>Bytes of input the requester put in the payload window, and of output the worker wrote back.</summary>
    [FieldOffset(32)] public int InputBytes;
    [FieldOffset(36)] public int OutputBytes;

    /// <summary>The image or mask size the payload holds.</summary>
    [FieldOffset(40)] public int Width;
    [FieldOffset(44)] public int Height;

    /// <summary>Per kind: Interpolate's timestep, VoiceStart's sample rate, Transcribe's start time, SegmentDecode's mask threshold.</summary>
    [FieldOffset(48)] public float Param0;
    [FieldOffset(52)] public float Param1;
    [FieldOffset(56)] public float Param2;
    [FieldOffset(60)] public float Param3;

    /// <summary>The requester's Environment.TickCount64 at posting, and the worker's run time for the job in microseconds.</summary>
    [FieldOffset(64)] public long PostedAt;
    [FieldOffset(72)] public int ElapsedMicroseconds;

    /// <summary>The failure behind a Failed / OutOfMemory status (HRESULT or ONNX Runtime code).</summary>
    [FieldOffset(76)] public int Error;

    /// <summary>
    /// The ring frame the job reads its picture from (an AiInputFence value, or RifeInputFence for Interpolate; 0 none), on the ring
    /// generation in <see cref="Flags"/>: the worker answers <see cref="AiJobStatus.StaleRing"/> for a generation it does not have open.
    /// </summary>
    [FieldOffset(80)] public long RingFrame;
}

/// <summary>Byte layout of the control mapping: header, job slots, then one payload window per slot (page aligned).</summary>
internal static class AiControlLayout
{
    public const int HeaderBytes = 512, JobSlots = 8, JobSlotBytes = 128, MessageChars = 128;

    /// <summary>The editor's slots come first, then the compositor worker's (<see cref="SlotsOf"/>).</summary>
    public const int EditorSlots = 6;

    /// <summary>Each slot's payload: a 1024 x 1024 8-bit mask, a 1024 x 1024 NV12 picture, or 60 s of 16 kHz PCM16 (1,920,000 bytes), fits.</summary>
    public const int PayloadWindowBytes = 2 << 20;

    /// <summary>VodEmbed frames per job: 320 x 180 BGRA (230,400 bytes) eight times fits a payload window.</summary>
    public const int VodFramesPerJob = 8;

    /// <summary>The longest side of a segmentation picture sent in the payload (SAM's input side).</summary>
    public const int SegmentSide = 1024;

    /// <summary>Bytes of an NV12 picture: the luma plane, then the interleaved chroma plane at half size each way.</summary>
    public static long Nv12Bytes(int width, int height) => (long)width * height + (long)((width + 1) / 2) * 2 * ((height + 1) / 2);

    public const int PageBytes = 4096;

    public static long PayloadOffset => ((HeaderBytes + (long)JobSlots * JobSlotBytes) + PageBytes - 1) / PageBytes * PageBytes;

    public static long MappingBytes => PayloadOffset + (long)JobSlots * PayloadWindowBytes;

    public static long JobSlotOffset(int slot) => HeaderBytes + (long)Wrap(slot) * JobSlotBytes;

    public static long PayloadWindowOffset(int slot) => PayloadOffset + (long)Wrap(slot) * PayloadWindowBytes;

    /// <summary>The slot range a requester posts into: [Start, Start + Count).</summary>
    public static (int Start, int Count) SlotsOf(AiRequester requester) =>
        requester == AiRequester.Editor ? (0, EditorSlots) : (EditorSlots, JobSlots - EditorSlots);

    /// <summary>The requester whose range holds <paramref name="slot"/>: the worker sets that requester's done event.</summary>
    public static AiRequester RequesterOf(int slot) => Wrap(slot) < EditorSlots ? AiRequester.Editor : AiRequester.Compositor;

    private static int Wrap(int slot) => ((slot % JobSlots) + JobSlots) % JobSlots;
}

/// <summary>
/// A job as a requester posts it; the host copies each field to its <see cref="AiJobSlot"/> namesake. A job that reads a ring picture
/// carries the ring frame and, in <see cref="Flags"/>, the ring's generation captured when the frame was packed, so after the ring is
/// remade (a resize, a new compositor) it finishes <see cref="AiJobStatus.StaleRing"/> instead of reading the replacement heap.
/// </summary>
internal sealed record AiJobRequest(AiJobKind Kind, AiModelId Model = AiModelId.None, long FrameKey = 0, int Width = 0, int Height = 0,
    float Param0 = 0, float Param1 = 0, ReadOnlyMemory<byte> Input = default, int Flags = 0, long RingFrame = 0);

/// <summary>A finished job: its final status, the payload the worker wrote back, and the worker's run time.</summary>
internal sealed record AiJobResult(AiJobStatus Status, ReadOnlyMemory<byte> Output, int Width, int Height, double InferenceMilliseconds, string Message)
{
    public static AiJobResult Of(AiJobStatus status, string message) => new(status, ReadOnlyMemory<byte>.Empty, 0, 0, 0, message);
}

/// <summary>
/// The editor's handle on HandPeg.AiWorker.exe (Wave 1 implements it). Nothing here blocks the caller's thread: jobs complete on the
/// editor's done event, a dead or hung worker completes them <see cref="AiJobStatus.WorkerLost"/>, and every caller has a native fallback.
/// </summary>
internal interface IAiWorkerHost : IDisposable
{
    AiWorkerState State { get; }

    /// <summary>The current spawn's generation (names every shared object; 0 before the first start).</summary>
    int Generation { get; }

    /// <summary>Where the worker runs (or will run at its next start).</summary>
    AiPlacement Placement { get; }

    /// <summary>
    /// Starts the worker if it is not running (<see cref="AiWorkerPolicy.MayStart"/>: never before Frame 1, never Off or in Fallback, and
    /// after a crash only once <see cref="AiWorkerRespawn"/> allows); false when it cannot start now.
    /// </summary>
    bool EnsureStarted();

    /// <summary>Posts a job and completes when the worker finished it, it died (WorkerLost) or <paramref name="timeout"/> passed (TimedOut).</summary>
    Task<AiJobResult> RunAsync(AiJobRequest request, TimeSpan timeout, CancellationToken cancel = default);

    /// <summary>Ends the worker now (settings changes; the AiWorker golden's mid-inference kill): in-flight jobs finish WorkerLost.</summary>
    void Kill();
}
