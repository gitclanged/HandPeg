using System.Numerics;

namespace HandPegApp.Services.Audio;

// ----- Lock-free voice rings: Studio Voice's DeepFilterNet3 ahead of the mixer (Pass 6.0B Wave 0 spine) -----
//
// The mixer thread never blocks, waits or allocates (IVoiceModel). An IAheadVoiceModel writes each block of a channel's band audio into
// that channel's input ring and takes back the block cleaned Latency samples ago from its output ring; HandPeg.AiWorker.exe reads the
// input rings and writes the output rings ahead of the mixer (AiJobKind.VoiceStart). A block that has not come back is the native spectral
// stage's for that block. Each ring is single-producer single-consumer over shared memory (AiWorkerProtocol.VoiceRings): two 64-bit
// counters on their own cache lines, published with release stores and read with acquire loads.

/// <summary>
/// A single-producer single-consumer ring of floats over <see cref="BytesFor"/> bytes of (shared) memory: the writer's counter at 0, the
/// reader's at 64, the samples from <see cref="HeaderBytes"/>. Transfers are whole or nothing and never wait.
/// </summary>
internal readonly unsafe struct VoiceRing
{
    /// <summary>The two counters, each on its own cache line.</summary>
    public const int HeaderBytes = 128;

    private const int ReadAt = 64;

    private readonly byte* _base;

    /// <summary>Wraps a region of <see cref="BytesFor"/>(<paramref name="capacity"/>) bytes (a power of two samples), zeroed when new.</summary>
    public VoiceRing(void* region, int capacity)
    {
        if (region is null)
            throw new ArgumentNullException(nameof(region));
        if (capacity <= 0 || !BitOperations.IsPow2(capacity))
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "A power of two.");
        _base = (byte*)region;
        Capacity = capacity;
    }

    public int Capacity { get; }

    public static long BytesFor(int capacity) => HeaderBytes + (long)capacity * sizeof(float);

    private float* Samples => (float*)(_base + HeaderBytes);

    /// <summary>Samples written and read since the ring was made (only their difference matters).</summary>
    public long Written => Volatile.Read(ref *(long*)_base);

    public long Read => Volatile.Read(ref *(long*)(_base + ReadAt));

    /// <summary>Samples waiting to be read, and room to write (each a snapshot; exact for its own side).</summary>
    public int Available => (int)Math.Clamp(Written - Read, 0, Capacity);

    public int Space => Capacity - Available;

    /// <summary>Producer only: appends every sample, or none (false) when there is not room for them all.</summary>
    public bool TryWrite(ReadOnlySpan<float> samples)
    {
        var written = *(long*)_base;
        if (samples.Length > Capacity - (written - Volatile.Read(ref *(long*)(_base + ReadAt))))
            return false;
        var at = (int)(written & (Capacity - 1));
        var first = Math.Min(samples.Length, Capacity - at);
        samples[..first].CopyTo(new Span<float>(Samples + at, first));
        samples[first..].CopyTo(new Span<float>(Samples, samples.Length - first));
        Volatile.Write(ref *(long*)_base, written + samples.Length);
        return true;
    }

    /// <summary>Consumer only: takes exactly <paramref name="samples"/>.Length samples, or none (false) when fewer are waiting.</summary>
    public bool TryRead(Span<float> samples)
    {
        var read = *(long*)(_base + ReadAt);
        if (Volatile.Read(ref *(long*)_base) - read < samples.Length)
            return false;
        var at = (int)(read & (Capacity - 1));
        var first = Math.Min(samples.Length, Capacity - at);
        new ReadOnlySpan<float>(Samples + at, first).CopyTo(samples);
        new ReadOnlySpan<float>(Samples, samples.Length - first).CopyTo(samples[first..]);
        Volatile.Write(ref *(long*)(_base + ReadAt), read + samples.Length);
        return true;
    }
}

/// <summary>The voice rings' mapping: per channel (0 left, 1 right) an input ring (mixer to worker) then an output ring (worker to mixer).</summary>
internal static class VoiceRingLayout
{
    /// <summary>Samples per ring: about 341 ms at 48 kHz, far beyond Studio Voice's latency.</summary>
    public const int Capacity = 16384, Channels = 2;

    public static long RingBytes => VoiceRing.BytesFor(Capacity);

    public static long InputOffset(int channel) => (long)(channel & 1) * 2 * RingBytes;

    public static long OutputOffset(int channel) => InputOffset(channel) + RingBytes;

    public static long MappingBytes => Channels * 2 * RingBytes;
}

/// <summary>
/// A voice model that runs ahead of the mixer (DeepFilterNet3 in HandPeg.AiWorker.exe): <see cref="TryClean"/> hands a block over and takes
/// back the block cleaned <see cref="IVoiceModel.Latency"/> samples ago, without blocking; false when that block has not come back yet,
/// and the caller uses the native spectral stage's result for it (the native stage keeps running, so the switch is seamless).
/// </summary>
internal interface IAheadVoiceModel : IVoiceModel
{
    bool TryClean(ReadOnlySpan<float> input, Span<float> output, int channel);

    /// <summary>True while the worker keeps up (the mixer's meter and the AiWorker golden read it).</summary>
    bool Streaming { get; }
}
