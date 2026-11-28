using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Text;
using HandPegApp.Compositor.AiBridge;

namespace HandPegApp.Services.Audio;

// ----- DeepFilterNet3 ahead of the mixer (Pass 6.0B) -----
//
// The editor's half of Studio Voice's AI model: the voice rings (VoiceRingLayout over a mapping named AiWorkerProtocol.VoiceRings), one
// input and one output ring per channel, and the VoiceStart job that hands their name to HandPeg.AiWorker.exe. On the mixer thread
// TryClean only moves samples: it hands each block of band audio to the input ring and takes back the cleaned samples for the same
// moment one Latency earlier (the dry path's delay), skipping any that came back too late; whatever is not there in time is the native
// stage's (StudioVoiceEffect keeps it running). Nothing on the mixer thread blocks, waits or allocates. A worker that falls a ring behind,
// goes away or is replaced retires the model (VoiceModels.Retire): the native chain runs and the next Studio Voice use starts afresh.

/// <summary>DeepFilterNet3 in the AI worker, streamed through lock-free rings: an <see cref="IAheadVoiceModel"/> of Studio Voice's latency.</summary>
internal sealed class AiVoiceModel : IAheadVoiceModel, IDisposable
{
    /// <summary>The voice rings' base name; each model is a generation of its own.</summary>
    public const string RingsBase = "HandPegVoice";

    /// <summary>Misses in a row after which <see cref="Streaming"/> reads false.</summary>
    public const int MostMisses = 8;

    private static int _made;
    private readonly string _name;
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private readonly VoiceRing[] _inputs = new VoiceRing[2], _outputs = new VoiceRing[2];
    private readonly long[] _written = new long[2], _taken = new long[2], _from = new long[2];
    private readonly float[] _skipped = new float[StudioVoiceEffect.Latency];
    private readonly Timer _watch;
    private int _generation, _misses, _retired;

    private unsafe AiVoiceModel()
    {
        _name = AiWorkerProtocol.VoiceRings(RingsBase + Environment.ProcessId.ToString(CultureInfo.InvariantCulture), Interlocked.Increment(ref _made));
        _mapping = MemoryMappedFile.CreateNew(_name, VoiceRingLayout.MappingBytes);
        _view = _mapping.CreateViewAccessor(0, VoiceRingLayout.MappingBytes);
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        pointer += _view.PointerOffset;
        for (var c = 0; c < VoiceRingLayout.Channels; c++)
        {
            _inputs[c] = new VoiceRing(pointer + VoiceRingLayout.InputOffset(c), VoiceRingLayout.Capacity);
            _outputs[c] = new VoiceRing(pointer + VoiceRingLayout.OutputOffset(c), VoiceRingLayout.Capacity);
        }

        _watch = new Timer(_ => Watch(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public string Name => "DeepFilterNet3";

    public int Latency => StudioVoiceEffect.Latency;

    public bool Streaming => Volatile.Read(ref _retired) == 0 && Volatile.Read(ref _misses) < MostMisses;

    /// <summary>Makes the rings and asks the AI worker to stream DeepFilterNet3 over them; null (logged) when it does not.</summary>
    public static async Task<AiVoiceModel?> StartAsync()
    {
        var model = new AiVoiceModel();
        var host = AiWorkerHost.Shared;
        var started = await host.RunAsync(new AiJobRequest(AiJobKind.VoiceStart, AiModelId.DeepFilterNet3, Param0: 48_000, Input: Encoding.UTF8.GetBytes(model._name)),
            TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        if (started.Status != AiJobStatus.Done)
        {
            AppLog.Write($"Studio Voice: DeepFilterNet3 does not run in the AI worker ({started.Status}: {started.Message}); the native chain runs.");
            model.Dispose();
            return null;
        }

        Volatile.Write(ref model._generation, host.Generation);
        model._watch.Change(1000, 1000);
        return model;
    }

    // Mixer thread only: the block in, the block for the same moment one Latency ago out (see the file's summary).
    public bool TryClean(ReadOnlySpan<float> input, Span<float> output, int channel)
    {
        if (Volatile.Read(ref _retired) != 0 || output.Length < input.Length)
            return false;
        var c = channel & 1;
        if (!_inputs[c].TryWrite(input))
        {
            // A whole ring behind: the worker cannot keep up.
            Retire();
            return false;
        }

        var start = _written[c];
        _written[c] = start + input.Length;
        var wanted = start - Latency;
        if (wanted < _from[c])
            return false;
        while (_taken[c] < wanted)
        {
            var skip = (int)Math.Min(wanted - _taken[c], _skipped.Length);
            if (!_outputs[c].TryRead(_skipped.AsSpan(0, skip)))
                return Missed();
            _taken[c] += skip;
        }

        if (!_outputs[c].TryRead(output[..input.Length]))
            return Missed();
        _taken[c] += input.Length;
        Volatile.Write(ref _misses, 0);
        return true;
    }

    private bool Missed()
    {
        Interlocked.Increment(ref _misses);
        return false;
    }

    // Unused: TryClean is the path (IVoiceModel's synchronous Clean would have to wait for the worker).
    public void Clean(ReadOnlySpan<float> input, Span<float> output, int channel)
    {
        if (!TryClean(input, output, channel))
            input.CopyTo(output);
    }

    /// <summary>A seek: cleaned samples from before it are skipped, and the next Latency samples are the native stage's (mixer thread).</summary>
    public void Reset()
    {
        for (var c = 0; c < _written.Length; c++)
            _from[c] = _written[c];
    }

    // Every second (timer thread): retires the model when its worker went away or was replaced; a retired model logs once and lets go of
    // its rings a few seconds later, when no TryClean can still be running on them.
    private void Watch()
    {
        if (Volatile.Read(ref _retired) != 0)
        {
            if (_retiredFor++ == 0)
                AppLog.Write("Studio Voice: DeepFilterNet3 stopped keeping up or its worker went away; the native chain runs.");
            else if (_retiredFor > 5)
                Dispose();
            return;
        }

        var host = AiWorkerHost.Shared;
        if (host.State is not (AiWorkerState.Ready or AiWorkerState.Busy) || host.Generation != Volatile.Read(ref _generation))
            Retire();
    }

    // The native chain from now on (lock-free: the mixer thread may call it).
    private void Retire()
    {
        if (Interlocked.Exchange(ref _retired, 1) == 0)
            VoiceModels.Retire(this);
    }

    private int _retiredFor, _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _watch.Dispose();
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _mapping.Dispose();
    }
}
