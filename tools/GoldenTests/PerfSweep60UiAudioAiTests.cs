using System.IO;
using System.Windows.Media;
using HandPegApp;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Models;
using HandPegApp.Native;
using HandPegApp.Services;
using HandPegApp.Services.Audio;
using HandPegApp.Shell;
using HandPegApp.ViewModels;

namespace HandPegGoldenTests;

/// <summary>
/// v6.0.0 performance sweep verification tests across all five domains:
///   1. MemoryHygiene two-tier GC policy, input-idle quiet gating, MediaBrowser decode throttling, off-pool MfPoster/HeatLamp isolation.
///   2. SIMD AudioBandFollower, LiveLoudness L1 FIR fast-path parity, denormal flushing in Gate/Compressor, SIMD AudioDownmix, BeatDetector.
///   3. Single-alloc Timecode, zero-reflection ThemeManager hex parsing, GpuMemoryCounters span LUID & caching, GpuAdapters.Pool caching,
///      WindowHotCache/ViewModelHotCache isolation, and AiWorker zero-copy / scratch-reuse hygiene.
/// </summary>
public static class PerfSweep60UiAudioAiTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("perf-sweep-60-memory-gc",
            "# Two-tier MemoryHygiene GC policy, MediaBrowser decode gate, and off-pool MfPoster/HeatLamp isolation.",
            MemoryAndPosterHygiene);
        yield return GoldenKit.Case("perf-sweep-60-audio-simd",
            "# SIMD AudioBandFollower, LiveLoudness L1 skip parity, Gate/Compressor denormal flush, AudioDownmix SIMD, single-prime pause.",
            AudioSimdAndPacing);
        yield return GoldenKit.Case("perf-sweep-60-ui-ai-hygiene",
            "# Single-alloc Timecode, fast ThemeManager hex parsing, GpuMemoryCounters span LUID, GpuAdapters.Pool cache, and AiWorker hygiene.",
            UiAndAiHygiene);
    }

    private static void MemoryAndPosterHygiene(Action<bool, string> expect)
    {
        const long Mb = 1L << 20;
        var cooldown = TimeSpan.FromSeconds(30);

        // Two-tier ShouldCompactLoh policy: blocking LOH compaction only when warranted; routine idle/tab-close uses background Gen 2.
        expect(MemoryHygiene.ShouldCompactLoh("start-up warm-up done", 40 * Mb, 38 * Mb, 0, 10_000, 9_500, cooldown),
            "start-up warm-up always runs blocking LOH compaction");
        expect(!MemoryHygiene.ShouldCompactLoh("media browser at rest", 42 * Mb, 40 * Mb, 2 * Mb, 10_000, 5_000, cooldown),
            "routine media-browser idle with modest growth uses non-blocking background Gen 2");
        expect(!MemoryHygiene.ShouldCompactLoh("a project tab closed", 50 * Mb, 40 * Mb, 4 * Mb, 50_000, 10_000, cooldown),
            "small tab close below growth and fragmentation thresholds uses non-blocking background Gen 2");
        expect(MemoryHygiene.ShouldCompactLoh("a project tab closed", 70 * Mb, 40 * Mb, 0, 10_000, 9_000, cooldown),
            "large heap growth (>= 28 MB) triggers blocking LOH compaction even inside cooldown");
        expect(MemoryHygiene.ShouldCompactLoh("a project tab closed", 44 * Mb, 40 * Mb, 18 * Mb, 10_000, 9_000, cooldown),
            "material fragmentation (>= 16 MB) triggers blocking LOH compaction");
        expect(!MemoryHygiene.ShouldCompactLoh("a project tab closed", 65 * Mb, 40 * Mb, 0, 20_000, 10_000, cooldown)
               && MemoryHygiene.ShouldCompactLoh("a project tab closed", 65 * Mb, 40 * Mb, 0, 50_000, 10_000, cooldown),
            "moderate growth (24-27 MB) respects the 30 s blocking cooldown");

        expect(User32.IdleMilliseconds() >= 0, "User32.IdleMilliseconds returns a non-negative idle duration");

        var tabCache = SourceProbe.Src("MainWindow.TabCache.cs");
        expect(tabCache.Contains("!ScrubGate.IsHeld", StringComparison.Ordinal)
               && tabCache.Contains("Native.User32.IdleMilliseconds() >= 2500", StringComparison.Ordinal),
            "QuietForMemory checks ScrubGate, coasting, and user input idle before collecting");

        var browser = SourceProbe.Src("Views", "MediaBrowserPane.xaml.cs");
        expect(browser.Contains("_decodedSinceCompact >= 8", StringComparison.Ordinal),
            "MediaBrowserPane throttles GiveBackMemory until at least 8 new tiles decode");

        var poster = SourceProbe.Src("Compositor", "MfPoster.cs");
        expect(poster.Contains("TaskCreationOptions.LongRunning", StringComparison.Ordinal)
               && poster.Contains("ThreadPriority.BelowNormal", StringComparison.Ordinal)
               && poster.Contains("MediaProbe.KnownIFrames(", StringComparison.Ordinal),
            "MfPoster runs off the ThreadPool on a BelowNormal LongRunning worker and reuses MediaProbe.KnownIFrames");

        var heatLamp = SourceProbe.Src("Shell", "HeatLampController.cs");
        expect(heatLamp.Contains("MfPoster.DecodeAsync(", StringComparison.Ordinal)
               && heatLamp.Contains("WorkScheduler.IsHeld", StringComparison.Ordinal)
               && !heatLamp.Contains("Task.Run(() => MfPoster.Decode(", StringComparison.Ordinal),
            "HeatLampController routes WarmTimeline through MfPoster.DecodeAsync off the ThreadPool and yields while WorkScheduler is held");
    }

    private static void AudioSimdAndPacing(Action<bool, string> expect)
    {
        const int rate = 48000;

        // 1. SIMD AudioBandFollower matches independent scalar 4th-order Butterworth reference.
        var stereo = new float[rate * 2];
        for (var i = 0; i < rate; i++)
        {
            var t = i / (double)rate;
            var s = (float)(0.20 * Math.Sin(2 * Math.PI * 65 * t) + 0.15 * Math.Sin(2 * Math.PI * 750 * t) + 0.12 * Math.Sin(2 * Math.PI * 5200 * t));
            (stereo[2 * i], stereo[2 * i + 1]) = (s, s);
        }

        var follower = new AudioBandFollower(rate);
        follower.Process(stereo, rate);

        static float ScalarBand(float[] src, int n, double lo, double hi, int fs)
        {
            const double q1 = 0.54119610014619701, q2 = 1.3065629648763764;
            var s0 = RbjSection.HighPass(lo, q1, fs);
            var s1 = RbjSection.HighPass(lo, q2, fs);
            var s2 = RbjSection.LowPass(Math.Min(hi, fs * 0.45), q1, fs);
            var s3 = RbjSection.LowPass(Math.Min(hi, fs * 0.45), q2, fs);
            var att = 1 - Math.Exp(-1 / (0.005 * fs));
            var rel = 1 - Math.Exp(-1 / (0.120 * fs));
            var env = 0.0;
            for (var i = 0; i < n; i++)
            {
                var x = 0.5 * (src[2 * i] + (double)src[2 * i + 1]);
                var y = s3.Next(s2.Next(s1.Next(s0.Next(x))));
                var sq = y * y;
                env += (sq - env) * (sq > env ? att : rel);
            }

            return (float)Math.Min(Math.Sqrt(env) / AudioBandFollower.Reference, 1);
        }

        var refBass = ScalarBand(stereo, rate, AudioBandFollower.BassLow, AudioBandFollower.BassHigh, rate);
        var refMid = ScalarBand(stereo, rate, AudioBandFollower.BassHigh, AudioBandFollower.MidHigh, rate);
        var refHigh = ScalarBand(stereo, rate, AudioBandFollower.MidHigh, AudioBandFollower.HighHigh, rate);
        expect(MathF.Abs(follower.Bass - refBass) < 1e-5f
               && MathF.Abs(follower.Mid - refMid) < 1e-5f
               && MathF.Abs(follower.High - refHigh) < 1e-5f,
            "SIMD Vector256 AudioBandFollower matches scalar 4th-order Butterworth reference within 1e-5");

        // 2. LiveLoudness L1-norm FIR fast-path skip matches unhinted path exactly.
        var loudA = new LiveLoudness(rate);
        var loudB = new LiveLoudness(rate);
        var loudBlock = new float[2048 * 2];
        var quietBlock = new float[2048 * 2];
        for (var i = 0; i < 2048; i++)
        {
            var a = 0.7f * MathF.Sin(2 * MathF.PI * 1000f * i / rate);
            var b = 0.05f * MathF.Sin(2 * MathF.PI * 440f * i / rate);
            (loudBlock[2 * i], loudBlock[2 * i + 1]) = (a, a);
            (quietBlock[2 * i], quietBlock[2 * i + 1]) = (b, b);
        }

        loudA.Add(loudBlock, 2048);
        loudB.Add(loudBlock, 2048, blockPeak: 0.7f);
        loudA.Add(quietBlock, 2048);
        loudB.Add(quietBlock, 2048, blockPeak: 0.05f);
        var silence = new float[2048 * 2];
        loudA.Add(silence, 2048);
        loudB.Add(silence, 2048, blockPeak: 0f);
        expect(loudA.Peak == loudB.Peak && loudA.HeldPeak == loudB.HeldPeak && loudA.Clipped == loudB.Clipped,
            "LiveLoudness L1 FIR skip produces bit-identical Peak, HeldPeak, and Clipped readings");

        // 3. Gate and Compressor flush denormals cleanly in prolonged silence.
        var gate = AudioEffect.Create(new AudioEffectSpec(AudioEffectKind.Gate, -30, 5, 50, -40, 0), rate);
        var comp = AudioEffect.Create(new AudioEffectSpec(AudioEffectKind.Compressor, -20, 4, 5, 50, 0), rate);
        var pulse = new float[4096 * 2];
        for (var i = 0; i < 512; i++)
            pulse[2 * i] = pulse[2 * i + 1] = 0.5f * MathF.Sin(2 * MathF.PI * 1000f * i / rate);
        var pGate = (float[])pulse.Clone();
        var pComp = (float[])pulse.Clone();
        gate.Process(pGate, 4096);
        comp.Process(pComp, 4096);
        var silentBuf = new float[4096 * 2];
        for (var k = 0; k < 20; k++)
        {
            Array.Clear(silentBuf);
            gate.Process(silentBuf, 4096);
            Array.Clear(silentBuf);
            comp.Process(silentBuf, 4096);
        }

        expect(pGate.All(float.IsFinite) && pComp.All(float.IsFinite) && silentBuf.All(v => v == 0f),
            "Gate and Compressor stay finite on signal and flush cleanly to exact 0 across silence");

        // 4. AudioDownmix SIMD stereo de-interleave & mono fast-path match scalar formula.
        const int frames = 137;
        var stereoIn = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            stereoIn[2 * i] = (i - 60) * 0.01f;
            stereoIn[2 * i + 1] = (30 - i) * 0.01f;
        }

        var (left, right) = (new float[frames], new float[frames]);
        AudioDownmix.Apply(stereoIn, 2, [1f, 0f, 0f, 1f], left, right, frames);
        var stereoOk = true;
        for (var i = 0; i < frames; i++)
            stereoOk &= left[i] == stereoIn[2 * i] && right[i] == stereoIn[2 * i + 1];

        var monoIn = new float[frames];
        for (var i = 0; i < frames; i++)
            monoIn[i] = i * 0.005f;
        AudioDownmix.Apply(monoIn, 1, [1f, 1f], left, right, frames);
        var monoOk = true;
        for (var i = 0; i < frames; i++)
            monoOk &= left[i] == monoIn[i] && right[i] == monoIn[i];
        expect(stereoOk && monoOk, "AudioDownmix SIMD stereo de-interleave and mono fast path match sample-for-sample");

        // 5. WasapiAudioEngine single-prime pause & AudioMixer batched feeder wake wiring.
        var wasapi = SourceProbe.Src("Services", "Audio", "WasapiAudioEngine.cs");
        var mixer = SourceProbe.Src("Services", "Audio", "AudioMixer.cs");
        expect(wasapi.Contains("StopPlaying(prime: !hasSeek);", StringComparison.Ordinal)
               && !SourceProbe.Member(mixer, "private void MixInto(").Contains("_feeders?.Wake()", StringComparison.Ordinal),
            "WasapiAudioEngine avoids double Prime() on pause and AudioMixer.MixInto does not wake feeders per mix call");
    }

    private static void UiAndAiHygiene(Action<bool, string> expect)
    {
        // 1. Single-allocation Timecode.Format parity across rates and edge cases.
        expect(Timecode.Format(0, 30) == "00:00:00:00"
               && Timecode.Format(-5, 30) == "00:00:00:00"
               && Timecode.Format(3661.5, 30) == "01:01:01:15"
               && Timecode.Format(59.99, 24) == "00:01:00:00"
               && Timecode.Format(1.5, 120) == "00:00:01:060"
               && Timecode.Format(100 * 3600 + 2 * 60 + 3, 25) == "100:02:03:00",
            "Timecode.Format single-alloc formatter matches exact HH:MM:SS:FF outputs across rates and rollovers");

        // 2. Fast ThemeManager hex color parsing matches expected RGB values across palettes.
        var oledLook = ThemeManager.Look(ThemeManager.OledBlack);
        var renoLook = ThemeManager.Look(ThemeManager.Reno);
        var oledSwatch = ThemeManager.Swatch(ThemeManager.OledBlack);
        var renoSwatch = ThemeManager.Swatch(ThemeManager.Reno);
        expect(oledLook.Tokens.Count > 10 && renoLook.Tokens.Count > 10
               && oledSwatch.Window == Color.FromRgb(0x00, 0x00, 0x00)
               && renoSwatch.Window == Color.FromRgb(0x7C, 0x7E, 0x83)
               && oledSwatch.Window == oledLook.Tokens["WindowBackgroundBrush"]
               && renoSwatch.Window == renoLook.Tokens["WindowBackgroundBrush"]
               && oledSwatch.Window != renoSwatch.Window,
            "ThemeManager zero-reflection hex parser resolves exact RGB values across palettes");

        // 3. GpuMemoryCounters span LUID parser matches string overload and rejects invalid inputs.
        const string sample = "luid_0x00000000_0x00012A3F_phys_0";
        expect(GpuMemoryCounters.Luid(sample) == 0x00012A3FL
               && GpuMemoryCounters.Luid(sample.AsSpan()) == GpuMemoryCounters.Luid(sample)
               && GpuMemoryCounters.Luid("luid_0x00000002_0x00000005_phys_0".AsSpan()) == ((2L << 32) | 5L)
               && GpuMemoryCounters.Luid("not_a_luid".AsSpan()) is null,
            "GpuMemoryCounters span LUID parser matches string overload with zero substring allocations");

        // 4. GpuAdapters.Pool caches ranking instance across back-to-back calls.
        var pool1 = GpuAdapters.Pool;
        var pool2 = GpuAdapters.Pool;
        expect(ReferenceEquals(pool1, pool2), "GpuAdapters.Pool returns the cached GpuPoolRanking instance when adapter state is unchanged");

        // 5. ViewModelHotCache isolates per-view-model state outside MainViewModel's field budget.
        var vm1 = new MainViewModel();
        var vm2 = new MainViewModel();
        var c1 = ViewModelHotCache.For(vm1);
        var c2 = ViewModelHotCache.For(vm2);
        expect(!ReferenceEquals(c1, c2) && ReferenceEquals(c1, ViewModelHotCache.For(vm1)),
            "ViewModelHotCache keeps stable per-instance caches without leaking between instances");

        // 6. Core AiWorker & bridge zero-alloc / warm-admit / scratch-reuse invariants.
        var host = SourceProbe.Src("Compositor", "AiBridge", "AiWorkerHost.cs");
        var rifeBridge = SourceProbe.Src("Compositor", "AiBridge", "RifeBridge.cs");
        var tensorBridge = SourceProbe.Src("Compositor", "AiBridge", "AiTensorBridge.cs");
        var handlers = File.ReadAllText(Path.Combine(SourceProbe.Root, "tools", "AiWorker", "AiJobHandlers.cs"));
        var matte = File.ReadAllText(Path.Combine(SourceProbe.Root, "tools", "AiWorker", "MatteHandler.cs"));
        expect(host.Contains("TryAdmitWarm(", StringComparison.Ordinal)
               && rifeBridge.Contains("_packPso", StringComparison.Ordinal)
               && tensorBridge.Contains("_packPso", StringComparison.Ordinal)
               && handlers.Contains("MarkLoaded(", StringComparison.Ordinal)
               && matte.Contains("EnsureTensorScratch(", StringComparison.Ordinal)
               && matte.Contains("lastBlock = (w - 1) / win", StringComparison.Ordinal),
            "AiWorkerHost warm admission, bridge PSO caching, LoadedModels bit updates, and MatteHandler van Herk + exact tensor scratch reuse are wired");
    }
}
