using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;

namespace HandPegApp.Services.Audio;

// ----- Resampling and time stretch -----
//
// Voices resample from the file rate to the device rate through a polyphase windowed-sinc resampler (64 taps, Kaiser window, 512 phases,
// adjacent phases blended) and change tempo without changing pitch via WSOLA (Hann overlap-add, each frame shifted within 10 ms to best
// continue the previous). Both pull from the previous stage and never block: when upstream has nothing yet they return what they have.

/// <summary>Pull-based planar stereo source.</summary>
internal interface IStereoSource
{
    /// <summary>Fills as much of both equal-length spans as possible now; returns fewer only when upstream has nothing more yet.</summary>
    int Read(Span<float> left, Span<float> right);
}

/// <summary>
/// A varying tempo for <see cref="WsolaStretcher"/> and <see cref="AudioPhaseVocoder"/> (a keyframed speed ramp): the input samples behind
/// each output sample since the stretcher's reset, the integral of the tempo, strictly increasing. A constant tempo t is j x t.
/// </summary>
internal interface ITempoMap
{
    /// <summary>Input position (samples at the input rate since the reset) of output sample <paramref name="output"/>.</summary>
    double InputAt(double output);
}

/// <summary>
/// The tempo map of a ramped voice (AudioVoice.Ramp) positioned at sequence time <c>sound</c> with its input read from file time
/// <c>seekAt</c>: output sample s (at the input rate, before the pitch resampler's step) is heard at sequence time
/// sound + (s - s0) x lineRate / (inputRate x pitch), where s0 is the pre-roll ahead of it, and reads the input where
/// <see cref="AudioVoice.MediaAt"/> puts that time. The pre-roll before s0 runs at the start tempo. Immutable; allocation-free lookups.
/// </summary>
internal sealed class RampTempoMap : ITempoMap
{
    private readonly AudioVoice _voice;
    private readonly double _sound, _seekAt, _secondsPerOutput, _media, _lead;
    private readonly int _rate;

    /// <param name="voice">A voice with a <see cref="AudioVoice.Ramp"/>.</param>
    /// <param name="sound">Sequence time of the stretcher's first heard output sample.</param>
    /// <param name="lineRate">Transport rate (1 = normal play).</param>
    /// <param name="pitch">The voice's pitch factor (the resampler's step carries it).</param>
    /// <param name="seekAt">File time the stretcher's input starts at (pre-roll included).</param>
    /// <param name="inputRate">Decoder sample rate.</param>
    public RampTempoMap(AudioVoice voice, double sound, double lineRate, double pitch, double seekAt, int inputRate)
    {
        (_voice, _sound, _seekAt, _rate) = (voice, sound, seekAt, Math.Max(inputRate, 1));
        var line = double.IsFinite(lineRate) && lineRate > 0 ? lineRate : 1;
        var held = Math.Clamp(double.IsFinite(pitch) ? pitch : 1, 0.25, 4);
        _secondsPerOutput = line / (_rate * held);
        StartTempo = TempoAt(voice, sound, line, held);
        _media = voice.MediaAt(sound);
        _lead = Math.Max((_media - seekAt) * _rate / StartTempo, 0);
    }

    /// <summary>Tempo (input samples per output sample) of a ramped voice at a sequence time, held to the stretchers' 0.05..64.</summary>
    public static double TempoAt(AudioVoice voice, double sound, double lineRate, double pitch) =>
        Math.Clamp((voice.Ramp?.RateAt(sound - voice.SequenceStart) ?? voice.Rate) * lineRate / pitch, 0.05, 64);

    /// <summary>The tempo where the stretcher starts (the pre-roll's, and the resampler's start offset: lead x tempo).</summary>
    public double StartTempo { get; }

    /// <summary>Output samples of pre-roll before the first heard one (s0).</summary>
    public double Lead => _lead;

    public double InputAt(double output) =>
        output <= _lead ? output * StartTempo : (_voice.MediaAt(_sound + (output - _lead) * _secondsPerOutput) - _seekAt) * _rate;
}

/// <summary>
/// Arbitrary-ratio resampler reading <see cref="Step"/> input samples per output sample from a fractional start. A step of exactly 1 with
/// an integer start copies, so device-rate files pass through bit-exact.
/// </summary>
internal sealed class PolyphaseResampler : IStereoSource
{
    public const int Taps = 64;
    public const int HalfTaps = Taps / 2;
    private const int Phases = 512;
    private const int Capacity = 16384;

    // Kernel tables keyed by cutoff in thousandths of the input rate; only a few ever exist (44.1->48, 48->48 shifted, 96->48).
    private static readonly ConcurrentDictionary<int, float[]> Tables = new();

    private readonly float[] _left = new float[Capacity], _right = new float[Capacity];
    private float[] _table = [];
    private IStereoSource? _source;
    private int _count;
    private double _position;
    private double _step = 1;
    private long _skip;
    private bool _copy;

    public double Step => _step;

    /// <summary>
    /// Restarts on <paramref name="source"/>: the first output sample is source sample <paramref name="start"/> (fractional; the source's
    /// first sample is 0). Input before start minus half the kernel is read and discarded.
    /// </summary>
    public void Reset(IStereoSource source, double step, double start)
    {
        (_source, _step, _count) = (source, step, 0);
        _copy = Math.Abs(step - 1) < 1e-9 && Math.Abs(start - Math.Round(start)) < 1e-6;
        if (_copy)
        {
            _skip = Math.Max((long)Math.Round(start), 0);
            _position = 0;
            return;
        }

        // The kernel reaches half its width back; positions before the source's first sample are silence.
        var first = (long)Math.Floor(start) - HalfTaps + 1;
        if (first >= 0)
        {
            (_skip, _position) = (first, start - first);
        }
        else
        {
            _count = (int)Math.Min(-first, Capacity / 2);
            _left.AsSpan(0, _count).Clear();
            _right.AsSpan(0, _count).Clear();
            (_skip, _position) = (0, start + _count);
        }

        var cutoff = 0.46 * Math.Min(1, 1 / step);
        _table = Tables.GetOrAdd((int)Math.Round(cutoff * 1000), Build);
    }

    public int Read(Span<float> left, Span<float> right)
    {
        if (_source is null)
            return 0;
        if (!Skipped())
            return 0;

        var produced = 0;
        while (produced < left.Length)
        {
            if (_copy)
            {
                var at = (int)_position;
                if (at >= _count && !Refill())
                    break;
                at = (int)_position;
                var take = Math.Min(left.Length - produced, _count - at);
                _left.AsSpan(at, take).CopyTo(left[produced..]);
                _right.AsSpan(at, take).CopyTo(right[produced..]);
                (_position, produced) = (_position + take, produced + take);
                continue;
            }

            var i0 = (int)_position;
            if (i0 + HalfTaps >= _count && !Refill())
                break;
            if (i0 + HalfTaps >= _count)
                continue;

            var fraction = _position - i0;
            var phase = fraction * Phases;
            var p = Math.Min((int)phase, Phases - 1);
            var blend = (float)(phase - p);
            var row0 = _table.AsSpan(p * Taps, Taps);
            var row1 = _table.AsSpan((p + 1) * Taps, Taps);
            var start = i0 - HalfTaps + 1;
            (left[produced], right[produced]) = Dot(row0, row1, blend, _left.AsSpan(start, Taps), _right.AsSpan(start, Taps));
            _position += _step;
            produced++;
        }

        return produced;
    }

    private static (float Left, float Right) Dot(ReadOnlySpan<float> row0, ReadOnlySpan<float> row1, float blend, ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        var r0 = MemoryMarshal.Cast<float, Vector<float>>(row0);
        var r1 = MemoryMarshal.Cast<float, Vector<float>>(row1);
        var l = MemoryMarshal.Cast<float, Vector<float>>(left);
        var r = MemoryMarshal.Cast<float, Vector<float>>(right);
        var b = new Vector<float>(blend);
        Vector<float> accL = default, accR = default;
        for (var k = 0; k < r0.Length; k++)
        {
            var h = r0[k] + (r1[k] - r0[k]) * b;
            accL += h * l[k];
            accR += h * r[k];
        }

        var (sumL, sumR) = (Vector.Sum(accL), Vector.Sum(accR));
        for (var k = r0.Length * Vector<float>.Count; k < row0.Length; k++)
        {
            var h = row0[k] + (row1[k] - row0[k]) * blend;
            (sumL, sumR) = (sumL + h * left[k], sumR + h * right[k]);
        }

        return (sumL, sumR);
    }

    // Reads and discards input before the start (little: callers seek to just before it).
    private bool Skipped()
    {
        while (_skip > 0)
        {
            var take = (int)Math.Min(_skip, Capacity);
            var got = _source!.Read(_left.AsSpan(0, take), _right.AsSpan(0, take));
            if (got == 0)
                return false;
            _skip -= got;
        }

        return true;
    }

    // Reads more input after compacting to what the kernel still reaches back to.
    private bool Refill()
    {
        var keep = Math.Max((int)Math.Floor(_position) - HalfTaps + 1, 0);
        if (keep > 0)
        {
            var left = _count - keep;
            if (left > 0)
            {
                _left.AsSpan(keep, left).CopyTo(_left);
                _right.AsSpan(keep, left).CopyTo(_right);
            }

            _count = Math.Max(left, 0);
            _position -= keep;
        }

        if (_count >= Capacity)
            return false;
        var got = _source!.Read(_left.AsSpan(_count), _right.AsSpan(_count));
        _count += got;
        return got > 0;
    }

    /// <summary>
    /// Kernel table of Phases + 1 rows (the last for blending past the final phase): row p holds the 64 tap weights for a point p / Phases
    /// past a sample, a Kaiser-windowed sinc (beta 9, ~-90 dB) at the cutoff, each row normalized to sum 1 so no phase changes the level.
    /// </summary>
    private static float[] Build(int thousandths)
    {
        var cutoff = thousandths / 1000.0;
        const double beta = 9;
        var table = new float[(Phases + 1) * Taps];
        var denominator = BesselI0(beta);
        for (var p = 0; p <= Phases; p++)
        {
            var phi = (double)p / Phases;
            var sum = 0.0;
            var row = new double[Taps];
            for (var k = 0; k < Taps; k++)
            {
                var t = phi + HalfTaps - 1 - k;
                var x = 2 * cutoff * t;
                var sinc = Math.Abs(x) < 1e-12 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
                var u = t / HalfTaps;
                var window = Math.Abs(u) >= 1 ? 0 : BesselI0(beta * Math.Sqrt(1 - u * u)) / denominator;
                row[k] = 2 * cutoff * sinc * window;
                sum += row[k];
            }

            for (var k = 0; k < Taps; k++)
                table[p * Taps + k] = (float)(row[k] / sum);
        }

        return table;
    }

    private static double BesselI0(double x)
    {
        var (sum, term) = (1.0, 1.0);
        var half = x / 2;
        for (var k = 1; k < 64; k++)
        {
            term *= half / k;
            var squared = term * term;
            sum += squared;
            if (squared < sum * 1e-17)
                break;
        }

        return sum;
    }
}

/// <summary>
/// WSOLA time stretch at <see cref="Tempo"/> with pitch preserved. 40 ms Hann frames at 50 % overlap; each frame is read at its nominal
/// time, shifted within 10 ms to where its first half best matches the previous frame's natural continuation (coarse search on the channel
/// sum at half rate, then refined to the sample). Output sample j maps to input around j x tempo with frame centres on that line, so timing
/// never drifts. Match score 2 c.t / (|c|^2 + |t|^2) (= 1 - |c - t|^2 / (|c|^2 + |t|^2)) distinguishes loud from quiet, unlike a correlation
/// normalized by the candidate alone. After a sound stops, silence continues from silence, so a burst at half speed is heard once.
/// </summary>
internal sealed class WsolaStretcher : IStereoSource
{
    private const int Capacity = 1 << 17;

    // Keeps the match defined when both sides are digital silence (they then match perfectly).
    private const double Silence = 1e-9;

    private IStereoSource? _source;
    private int _window, _hop, _search;
    private float[] _hann = [];
    private readonly float[] _inL = new float[Capacity], _inR = new float[Capacity];
    private long _inBase;
    private int _inCount;
    private float[] _accL = [], _accR = [];
    private float[] _mono = [], _template = [];
    private int _ready, _readyAt;
    private long _frame;
    private long _previous = -1;
    private bool _ended;
    private ITempoMap? _map;

    public double Tempo { get; private set; } = 1;

    /// <summary>Restarts at a varying tempo (a speed ramp: frame centres follow <paramref name="map"/>); null keeps <paramref name="tempo"/>.</summary>
    public void Reset(IStereoSource source, double tempo, int sampleRate, ITempoMap? map)
    {
        Reset(source, tempo, sampleRate);
        _map = map;
    }

    // Input position of an output position: the map's (a ramp), else the constant tempo line.
    private double InputAt(double output) => _map is { } map ? map.InputAt(output) : output * Tempo;

    public void Reset(IStereoSource source, double tempo, int sampleRate)
    {
        (_source, Tempo, _map) = (source, Math.Clamp(tempo, 0.05, 64), null);
        var window = Math.Max((int)(sampleRate * 0.040) & ~1, 64);
        if (window != _window)
        {
            (_window, _hop, _search) = (window, window / 2, Math.Max(sampleRate / 100, 8));
            _hann = new float[_window];
            for (var n = 0; n < _window; n++)
                _hann[n] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * n / _window));
            _accL = new float[_window];
            _accR = new float[_window];
            _mono = new float[(2 * _search + _hop) / 2 + 2];
            _template = new float[_hop / 2 + 1];
        }

        Array.Clear(_accL);
        Array.Clear(_accR);
        (_inBase, _inCount, _ready, _readyAt, _frame, _previous, _ended) = (0, 0, 0, 0, 0, -1, false);
    }

    public int Read(Span<float> left, Span<float> right)
    {
        var produced = 0;
        while (produced < left.Length)
        {
            if (_ready > 0)
            {
                var take = Math.Min(_ready, left.Length - produced);
                _accL.AsSpan(_readyAt, take).CopyTo(left[produced..]);
                _accR.AsSpan(_readyAt, take).CopyTo(right[produced..]);
                (produced, _ready, _readyAt) = (produced + take, _ready - take, _readyAt + take);
                if (_ready == 0)
                    Shift();
                continue;
            }

            if (!NextFrame())
                break;
        }

        return produced;
    }

    // After the ready half is read, slide the accumulator by one hop.
    private void Shift()
    {
        _accL.AsSpan(_hop).CopyTo(_accL);
        _accR.AsSpan(_hop).CopyTo(_accR);
        _accL.AsSpan(_hop).Clear();
        _accR.AsSpan(_hop).Clear();
        _readyAt = 0;
    }

    private bool NextFrame()
    {
        // Frame k's centre (output k * hop + hop) lies on the input tempo line (a ramp's map: its integral).
        var nominal = (long)Math.Round(InputAt(_frame * _hop + _hop) - _hop);
        var lowest = _previous < 0 ? Math.Max(nominal, 0) : Math.Max(nominal - _search, 0);
        // At slow tempos the first frames' centres fall before the input's start, so the
        // window can end below zero; it is then the one candidate at the start.
        var highest = _previous < 0 ? lowest : Math.Max(nominal + _search, lowest);
        var needed = Math.Max(highest + _window, _previous + _hop + _hop);
        if (!Have(needed))
            return false;

        var at = _previous < 0 ? lowest : Best(nominal, lowest, highest);
        var offset = (int)(at - _inBase);
        var inL = _inL.AsSpan(offset, _window);
        var inR = _inR.AsSpan(offset, _window);
        var accL = _accL.AsSpan(0, _window);
        var accR = _accR.AsSpan(0, _window);
        var hann = _hann.AsSpan(0, _window);
        var vLen = _window / Vector<float>.Count;
        var vInL = MemoryMarshal.Cast<float, Vector<float>>(inL);
        var vInR = MemoryMarshal.Cast<float, Vector<float>>(inR);
        var vAccL = MemoryMarshal.Cast<float, Vector<float>>(accL);
        var vAccR = MemoryMarshal.Cast<float, Vector<float>>(accR);
        var vHann = MemoryMarshal.Cast<float, Vector<float>>(hann);
        for (var k = 0; k < vLen; k++)
        {
            var h = vHann[k];
            vAccL[k] += vInL[k] * h;
            vAccR[k] += vInR[k] * h;
        }

        for (var n = vLen * Vector<float>.Count; n < _window; n++)
        {
            accL[n] += inL[n] * hann[n];
            accR[n] += inR[n] * hann[n];
        }

        (_previous, _frame, _ready, _readyAt) = (at, _frame + 1, _hop, 0);
        Drop(Math.Min(at, Math.Max(nominal - _search, 0)));
        return true;
    }

    // Input offset of the frame that best continues the previous one.
    private long Best(long nominal, long lowest, long highest)
    {
        if (highest <= lowest)
            return lowest;

        var templateAt = (int)(_previous + _hop - _inBase);
        var half = _hop / 2;
        var templateEnergy = 0.0;
        for (var j = 0; j < half; j++)
        {
            var m = _template[j] = _inL[templateAt + 2 * j] + _inR[templateAt + 2 * j];
            templateEnergy += m * m;
        }

        var regionAt = (int)(lowest - _inBase);
        var span = (int)(highest - lowest);
        var monoCount = Math.Min((span + _hop) / 2 + 1, _mono.Length);
        for (var j = 0; j < monoCount; j++)
        {
            var i = regionAt + 2 * j;
            _mono[j] = i < _inCount ? _inL[i] + _inR[i] : 0;
        }

        // O(1) sliding window energy over _mono halves per-candidate search math (dot product alone via SIMD).
        var slidingEnergy = 0.0;
        var init = Math.Min(half, monoCount);
        for (var j = 0; j < init; j++)
            slidingEnergy += (double)_mono[j] * _mono[j];

        var (best, bestScore) = (lowest, double.NegativeInfinity);
        var template = _template.AsSpan(0, half);
        for (var c = 0; 2 * c <= span && c + half <= monoCount; c++)
        {
            if (c > 0)
            {
                double prev = _mono[c - 1], next = _mono[c + half - 1];
                slidingEnergy = Math.Max(0.0, slidingEnergy - prev * prev + next * next);
            }

            var candidate = _mono.AsSpan(c, half);
            var dot = Dot(candidate, template);
            var score = (2 * dot + Silence) / (slidingEnergy + templateEnergy + Silence);
            if (score > bestScore)
                (bestScore, best) = (score, lowest + 2 * c);
        }

        // Refine to the sample around the coarse best, at full rate.
        var refined = best;
        var refinedScore = double.NegativeInfinity;
        for (var d = -1; d <= 1; d++)
        {
            var start = best + d;
            if (start < lowest || start > highest)
                continue;
            var (dot, energy) = (0.0, 0.0);
            var s = (int)(start - _inBase);
            for (var j = 0; j < half; j++)
            {
                var m = _inL[s + 2 * j] + _inR[s + 2 * j];
                (dot, energy) = (dot + m * _template[j], energy + m * m);
            }

            var score = (2 * dot + Silence) / (energy + templateEnergy + Silence);
            if (score > refinedScore)
                (refinedScore, refined) = (score, start);
        }

        return Math.Clamp(refined, lowest, highest);
    }

    private static double Dot(ReadOnlySpan<float> candidate, ReadOnlySpan<float> template)
    {
        var c = MemoryMarshal.Cast<float, Vector<float>>(candidate);
        var t = MemoryMarshal.Cast<float, Vector<float>>(template);
        Vector<float> dot = default;
        for (var i = 0; i < c.Length; i++)
            dot += c[i] * t[i];

        double d = Vector.Sum(dot);
        for (var i = c.Length * Vector<float>.Count; i < candidate.Length; i++)
            d += candidate[i] * template[i];
        return d;
    }

    // True when the input reaches the absolute sample index (exclusive), reading more from the source as needed.
    private bool Have(long end)
    {
        while (_inBase + _inCount < end)
        {
            if (_ended || _inCount >= Capacity)
                return _inBase + _inCount >= end;
            var got = _source!.Read(_inL.AsSpan(_inCount), _inR.AsSpan(_inCount));
            if (got == 0)
                return false;
            _inCount += got;
        }

        return true;
    }

    // Releases input no later frame can reach.
    private void Drop(long before)
    {
        var drop = (int)Math.Min(before - _inBase, _inCount);
        if (drop < Capacity / 4)
            return;
        _inL.AsSpan(drop, _inCount - drop).CopyTo(_inL);
        _inR.AsSpan(drop, _inCount - drop).CopyTo(_inR);
        (_inBase, _inCount) = (_inBase + drop, _inCount - drop);
    }
}
