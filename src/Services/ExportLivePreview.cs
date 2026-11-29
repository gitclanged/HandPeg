using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using HandPegApp.Models;

namespace HandPegApp.Services;

/// <summary>Packed frame pixel layout handed to <see cref="ExportLivePreviewTap.TryCapture"/>.</summary>
public enum ExportPreviewFormat
{
    Bgra8 = 0,
    Nv12 = 1,
    P010 = 2,
}

/// <summary>Live telemetry snapshot computed during an export (timecode, frame count, encode FPS, real-time speed, ETA, output file size).</summary>
public readonly record struct ExportTelemetrySnapshot(
    TimeSpan Position,
    TimeSpan TotalDuration,
    long FramesDone,
    long TotalFrames,
    double OutputFps,
    double EncodeFps,
    double SpeedFactor,
    TimeSpan? Eta,
    long? OutputBytes,
    double ProgressPercent,
    bool IsIndeterminate);

/// <summary>
/// Pure, deterministic telemetry calculator for active exports: smoothed encode FPS, real-time speed factor (Nx), ETA, progress percentage,
/// and human-readable formatting for timecode, frames, speed, ETA and live file size.
/// </summary>
public sealed class ExportTelemetryCalculator
{
    private readonly long _totalFrames;
    private readonly double _outputFps;
    private readonly TimeSpan _totalDuration;
    private readonly long _frequency;
    private long _startTicks;
    private long _lastTicks;
    private long _lastFrames;
    private double _lastSeconds;
    private double _ewmaFps;
    private double _ewmaSpeed;

    public ExportTelemetryCalculator(long totalFrames, double outputFps, TimeSpan totalDuration, long startTicks = 0, long? frequency = null)
    {
        _totalFrames = Math.Max(totalFrames, 0);
        _outputFps = double.IsFinite(outputFps) && outputFps > 0 ? outputFps : 30;
        _totalDuration = totalDuration > TimeSpan.Zero ? totalDuration : TimeSpan.Zero;
        _frequency = frequency is > 0 ? frequency.Value : Stopwatch.Frequency;
        _startTicks = startTicks;
        _lastTicks = startTicks;
    }

    /// <summary>Updates telemetry from a frame/time sample at <paramref name="nowTicks"/> and returns the formatted snapshot.</summary>
    public ExportTelemetrySnapshot Sample(long framesDone, TimeSpan position, long? outputBytes, long nowTicks)
    {
        framesDone = Math.Max(framesDone, 0);
        if (position < TimeSpan.Zero)
            position = TimeSpan.Zero;

        if (_startTicks == 0)
        {
            _startTicks = nowTicks;
            _lastTicks = nowTicks;
            _lastFrames = framesDone;
            _lastSeconds = position.TotalSeconds;
        }

        var elapsed = Math.Max((nowTicks - _startTicks) / (double)_frequency, 0);
        var dt = Math.Max((nowTicks - _lastTicks) / (double)_frequency, 0);

        double encodeFps = 0;
        double speed = 0;
        if (framesDone > 0 && elapsed > 0.01)
        {
            var overallFps = framesDone / elapsed;
            if (dt >= 0.05 && framesDone > _lastFrames)
            {
                var instantFps = (framesDone - _lastFrames) / dt;
                _ewmaFps = _ewmaFps > 0 ? 0.65 * _ewmaFps + 0.35 * instantFps : instantFps;
            }

            encodeFps = _ewmaFps > 0 ? _ewmaFps : overallFps;
            speed = encodeFps / _outputFps;
        }
        else if (position > TimeSpan.Zero && elapsed > 0.01)
        {
            var overallSpeed = position.TotalSeconds / elapsed;
            if (dt >= 0.05 && position.TotalSeconds > _lastSeconds)
            {
                var instantSpeed = (position.TotalSeconds - _lastSeconds) / dt;
                _ewmaSpeed = _ewmaSpeed > 0 ? 0.65 * _ewmaSpeed + 0.35 * instantSpeed : instantSpeed;
            }

            speed = _ewmaSpeed > 0 ? _ewmaSpeed : overallSpeed;
            encodeFps = speed * _outputFps;
        }

        if (dt >= 0.05)
        {
            _lastTicks = nowTicks;
            _lastFrames = framesDone;
            _lastSeconds = position.TotalSeconds;
        }

        var hasProgress = _totalFrames > 0 && framesDone > 0 || _totalDuration > TimeSpan.Zero && position > TimeSpan.Zero;
        var percent = _totalFrames > 0 && framesDone > 0
            ? Math.Clamp(framesDone * 100.0 / _totalFrames, 0, 100)
            : _totalDuration > TimeSpan.Zero
                ? Math.Clamp(position.TotalSeconds * 100.0 / _totalDuration.TotalSeconds, 0, 100)
                : 0;

        TimeSpan? eta = null;
        if (_totalFrames > 0 && framesDone > 0 && encodeFps > 0.01)
        {
            var remaining = Math.Max(_totalFrames - framesDone, 0);
            eta = TimeSpan.FromSeconds(remaining / encodeFps);
        }
        else if (_totalDuration > TimeSpan.Zero && position > TimeSpan.Zero && speed > 0.001)
        {
            var remainingSeconds = Math.Max((_totalDuration - position).TotalSeconds, 0);
            eta = TimeSpan.FromSeconds(remainingSeconds / speed);
        }

        return new ExportTelemetrySnapshot(position, _totalDuration, framesDone, _totalFrames, _outputFps, encodeFps, speed, eta, outputBytes, percent, !hasProgress);
    }

    public static string FormatTimecode(TimeSpan position, double fps) =>
        Timecode.Format(Math.Max(position.TotalSeconds, 0), fps > 0 && double.IsFinite(fps) ? fps : 30);

    public static string FormatFrames(long done, long total) => total > 0
        ? string.Create(CultureInfo.InvariantCulture, $"{done:N0} / {total:N0}")
        : done > 0 ? string.Create(CultureInfo.InvariantCulture, $"{done:N0}") : "—";

    public static string FormatEncodeFps(double fps) => fps >= 0.1
        ? string.Create(CultureInfo.InvariantCulture, $"{fps:0.0} fps")
        : "—";

    public static string FormatSpeed(double speed) => speed >= 0.01
        ? string.Create(CultureInfo.InvariantCulture, $"{speed:0.00}x")
        : "—";

    public static string FormatEta(TimeSpan? eta)
    {
        if (eta is not { } value || value < TimeSpan.Zero || double.IsNaN(value.TotalSeconds) || double.IsInfinity(value.TotalSeconds))
            return "—";
        var totalSeconds = (long)Math.Ceiling(value.TotalSeconds);
        if (totalSeconds >= 3600)
            return string.Create(CultureInfo.InvariantCulture, $"{totalSeconds / 3600}h {totalSeconds / 60 % 60:00}m");
        if (totalSeconds >= 60)
            return string.Create(CultureInfo.InvariantCulture, $"{totalSeconds / 60:00}:{totalSeconds % 60:00}");
        return string.Create(CultureInfo.InvariantCulture, $"00:{totalSeconds:00}");
    }

    public static string FormatFileSize(long? bytes)
    {
        if (bytes is not { } size || size <= 0)
            return "—";
        if (size >= 1L << 30)
            return string.Create(CultureInfo.InvariantCulture, $"{size / (double)(1L << 30):0.00} GB");
        if (size >= 1L << 20)
            return string.Create(CultureInfo.InvariantCulture, $"{size / (double)(1L << 20):0.0} MB");
        if (size >= 1L << 10)
            return string.Create(CultureInfo.InvariantCulture, $"{size / (double)(1L << 10):0} KB");
        return string.Create(CultureInfo.InvariantCulture, $"{size} B");
    }

    /// <summary>Reads current output file length safely without throwing on missing/locked files.</summary>
    public static long? TryFileSize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            var cleaned = path.Trim().Trim('"');
            var info = new FileInfo(cleaned);
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>
/// Non-blocking, throttled (~4 fps / 250 ms), drop-if-busy live preview tap for <see cref="GpuExport"/>.
/// Subsamples only the downscaled preview pixels (~320x180, &lt;0.05 ms once per 250 ms) into a reusable buffer and performs YUV-&gt;BGRA
/// conversion plus frozen <see cref="BitmapSource"/> creation asynchronously on the thread pool so the GPU/FFmpeg encoder pipe never waits.
/// </summary>
public sealed class ExportLivePreviewTap
{
    public const int DefaultIntervalMs = 250;
    public const int MaxPreviewWidth = 320;
    public const int MaxPreviewHeight = 180;

    private readonly Action<BitmapSource>? _onFrame;
    private readonly Action<ExportTelemetrySnapshot>? _onTelemetry;
    private readonly ExportTelemetryCalculator? _telemetry;
    private readonly long _intervalTicks;
    private readonly Func<long> _clock;
    private readonly int _maxWidth;
    private readonly int _maxHeight;

    private int _busy;
    private int _stopped;
    private long _nextTick;
    private long _captured;
    private long _droppedBusy;
    private long _throttled;

    // Reusable buffers owned exclusively while _busy == 1 (never shared concurrently).
    private byte[] _stage = [];
    private byte[] _bgra = [];
    private int[] _mapX = [];
    private int[] _mapCx = [];
    private int _mapSrcW, _mapDstW;

    // Pending async work parameters written while _busy == 1 before queuing onto ThreadPool.
    private int _jobW, _jobH;
    private ExportPreviewFormat _jobFormat;
    private string? _jobHdr;

    /// <summary>Whether frame capture is active. Toggled lock-free from the UI; when false, <see cref="TryCapture"/> returns immediately.</summary>
    public volatile bool Enabled = true;

    public ExportLivePreviewTap(
        Action<BitmapSource>? onFrame,
        Action<ExportTelemetrySnapshot>? onTelemetry = null,
        ExportTelemetryCalculator? telemetry = null,
        int intervalMs = DefaultIntervalMs,
        int maxWidth = MaxPreviewWidth,
        int maxHeight = MaxPreviewHeight,
        Func<long>? clock = null)
    {
        _onFrame = onFrame;
        _onTelemetry = onTelemetry;
        _telemetry = telemetry;
        _intervalTicks = Math.Max(intervalMs, 0) * Stopwatch.Frequency / 1000;
        _maxWidth = Math.Max(maxWidth, 2);
        _maxHeight = Math.Max(maxHeight, 2);
        _clock = clock ?? Stopwatch.GetTimestamp;
    }

    public long CapturedCount => Interlocked.Read(ref _captured);
    public long DroppedBusyCount => Interlocked.Read(ref _droppedBusy);
    public long ThrottledCount => Interlocked.Read(ref _throttled);
    public bool IsStopped => Volatile.Read(ref _stopped) != 0;

    /// <summary>Aspect-preserving even preview dimensions fitting within <paramref name="maxWidth"/> x <paramref name="maxHeight"/> without upscaling.</summary>
    public static (int Width, int Height) PreviewSize(int sourceWidth, int sourceHeight, int maxWidth = MaxPreviewWidth, int maxHeight = MaxPreviewHeight)
    {
        sourceWidth = Math.Max(sourceWidth, 2);
        sourceHeight = Math.Max(sourceHeight, 2);
        var scale = Math.Min(1.0, Math.Min(maxWidth / (double)sourceWidth, maxHeight / (double)sourceHeight));
        var w = Math.Max(2, (int)Math.Round(sourceWidth * scale) & ~1);
        var h = Math.Max(2, (int)Math.Round(sourceHeight * scale) & ~1);
        return (Math.Min(w, sourceWidth), Math.Min(h, sourceHeight));
    }

    /// <summary>
    /// Attempts to sample one downscaled preview frame from <paramref name="frame"/> without blocking.
    /// Returns false immediately when disabled, stopped, inside the throttle window, or while the previous frame is still converting.
    /// </summary>
    public bool TryCapture(ReadOnlySpan<byte> frame, int width, int height, ExportPreviewFormat format, string? hdrTransfer = null)
    {
        if (!Enabled || _onFrame is null || Volatile.Read(ref _stopped) != 0 || width < 2 || height < 2)
            return false;

        var now = _clock();
        if (now < Volatile.Read(ref _nextTick))
        {
            Interlocked.Increment(ref _throttled);
            return false;
        }

        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            Interlocked.Increment(ref _droppedBusy);
            return false;
        }

        var queued = false;
        try
        {
            if (Volatile.Read(ref _stopped) != 0 || !Enabled)
                return false;

            var (pw, ph) = PreviewSize(width, height, _maxWidth, _maxHeight);
            if (!SampleIntoStage(frame, width, height, pw, ph, format))
                return false;

            Volatile.Write(ref _nextTick, now + _intervalTicks);
            (_jobW, _jobH, _jobFormat, _jobHdr) = (pw, ph, format, hdrTransfer);
            Interlocked.Increment(ref _captured);
            queued = ThreadPool.UnsafeQueueUserWorkItem(static state => ((ExportLivePreviewTap)state!).ProcessStagedFrame(), this, preferLocal: false);
            return queued;
        }
        finally
        {
            if (!queued)
                Volatile.Write(ref _busy, 0);
        }
    }

    /// <summary>Computes and reports telemetry (including live output file size) off the UI thread.</summary>
    public void ReportProgress(long framesDone, long totalFrames, TimeSpan position, double outputFps, string outputPath)
    {
        if (_onTelemetry is null || _telemetry is null || Volatile.Read(ref _stopped) != 0)
            return;
        var bytes = ExportTelemetryCalculator.TryFileSize(outputPath);
        var snapshot = _telemetry.Sample(framesDone, position, bytes, _clock());
        _onTelemetry(snapshot);
    }

    /// <summary>Stops accepting or delivering frames (called when an export ends, fails or cancels).</summary>
    public void Stop() => Volatile.Write(ref _stopped, 1);

    private bool SampleIntoStage(ReadOnlySpan<byte> frame, int srcW, int srcH, int dstW, int dstH, ExportPreviewFormat format)
    {
        EnsureMaps(srcW, dstW);
        if (format == ExportPreviewFormat.Bgra8)
        {
            var neededSrc = (long)srcW * srcH * 4;
            if (frame.Length < neededSrc)
                return false;
            var stageBytes = dstW * dstH * 4;
            if (_stage.Length < stageBytes)
                _stage = GC.AllocateUninitializedArray<byte>(stageBytes);

            var srcPixels = MemoryMarshal.Cast<byte, uint>(frame[..(int)neededSrc]);
            var dstPixels = MemoryMarshal.Cast<byte, uint>(_stage.AsSpan(0, stageBytes));
            var mapX = _mapX;
            for (var y = 0; y < dstH; y++)
            {
                var sy = (int)((long)y * srcH / dstH);
                var srcRow = srcPixels.Slice(sy * srcW, srcW);
                var dstRow = dstPixels.Slice(y * dstW, dstW);
                for (var x = 0; x < dstW; x++)
                    dstRow[x] = srcRow[mapX[x]] | 0xFF00_0000u;
            }

            return true;
        }

        var stageYuv = dstW * dstH * 3;
        if (_stage.Length < stageYuv)
            _stage = GC.AllocateUninitializedArray<byte>(stageYuv);

        var mapX2 = _mapX;
        var mapCx = _mapCx;
        if (format == ExportPreviewFormat.Nv12)
        {
            var lumaBytes = (long)srcW * srcH;
            var chromaRowBytes = (srcW + 1) / 2 * 2;
            var chromaRows = (srcH + 1) / 2;
            if (frame.Length < lumaBytes + (long)chromaRowBytes * chromaRows)
                return false;

            var yPlane = frame[..(int)lumaBytes];
            var uvPlane = frame[(int)lumaBytes..];
            var dst = _stage.AsSpan(0, stageYuv);
            for (var y = 0; y < dstH; y++)
            {
                var sy = (int)((long)y * srcH / dstH);
                var yRow = yPlane.Slice(sy * srcW, srcW);
                var uvRow = uvPlane.Slice((sy >> 1) * chromaRowBytes, chromaRowBytes);
                var d = y * dstW * 3;
                for (var x = 0; x < dstW; x++, d += 3)
                {
                    dst[d] = yRow[mapX2[x]];
                    var cx = mapCx[x];
                    dst[d + 1] = uvRow[cx];
                    dst[d + 2] = uvRow[cx + 1];
                }
            }

            return true;
        }
        else
        {
            // P010: 16-bit little-endian samples with 10-bit data in top bits; the high byte (index * 2 + 1) carries the 8-bit MSB directly.
            var lumaRowBytes = srcW * 2;
            var lumaBytes = (long)lumaRowBytes * srcH;
            var chromaRowBytes = (srcW + 1) / 2 * 4;
            var chromaRows = (srcH + 1) / 2;
            if (frame.Length < lumaBytes + (long)chromaRowBytes * chromaRows)
                return false;

            var yPlane = frame[..(int)lumaBytes];
            var uvPlane = frame[(int)lumaBytes..];
            var dst = _stage.AsSpan(0, stageYuv);
            for (var y = 0; y < dstH; y++)
            {
                var sy = (int)((long)y * srcH / dstH);
                var yRow = yPlane.Slice(sy * lumaRowBytes, lumaRowBytes);
                var uvRow = uvPlane.Slice((sy >> 1) * chromaRowBytes, chromaRowBytes);
                var d = y * dstW * 3;
                for (var x = 0; x < dstW; x++, d += 3)
                {
                    dst[d] = yRow[(mapX2[x] << 1) + 1];
                    var cx = mapCx[x] << 1;
                    dst[d + 1] = uvRow[cx + 1];
                    dst[d + 2] = uvRow[cx + 3];
                }
            }

            return true;
        }
    }

    private void EnsureMaps(int srcW, int dstW)
    {
        if (_mapSrcW == srcW && _mapDstW == dstW)
            return;
        if (_mapX.Length < dstW)
        {
            _mapX = new int[dstW];
            _mapCx = new int[dstW];
        }

        for (var x = 0; x < dstW; x++)
        {
            var sx = (int)((long)x * srcW / dstW);
            _mapX[x] = sx;
            _mapCx[x] = (sx >> 1) << 1;
        }

        (_mapSrcW, _mapDstW) = (srcW, dstW);
    }

    private void ProcessStagedFrame()
    {
        try
        {
            if (Volatile.Read(ref _stopped) != 0 || !Enabled || _onFrame is null)
                return;

            var (w, h, format, hdr) = (_jobW, _jobH, _jobFormat, _jobHdr);
            var bgraBytes = w * h * 4;
            if (_bgra.Length < bgraBytes)
                _bgra = GC.AllocateUninitializedArray<byte>(bgraBytes);

            if (format == ExportPreviewFormat.Bgra8)
                Buffer.BlockCopy(_stage, 0, _bgra, 0, bgraBytes);
            else if (format == ExportPreviewFormat.Nv12)
                ConvertYuv709LimitedToBgra(_stage.AsSpan(0, w * h * 3), _bgra.AsSpan(0, bgraBytes));
            else
                ConvertYuv2020LimitedToBgra(_stage.AsSpan(0, w * h * 3), _bgra.AsSpan(0, bgraBytes), hdr);

            var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, _bgra, w * 4);
            bitmap.Freeze();
            if (Volatile.Read(ref _stopped) == 0 && Enabled)
                _onFrame(bitmap);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.WriteOnce("export-live-preview", "Live export preview frame conversion failed", ex);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    /// <summary>Converts packed 8-bit limited-range BT.709 (Y, U, V) triplets matching Core.hlsl PSRgbToNv12 into opaque BGRA32.</summary>
    internal static void ConvertYuv709LimitedToBgra(ReadOnlySpan<byte> yuv, Span<byte> bgra)
    {
        var pixels = Math.Min(yuv.Length / 3, bgra.Length / 4);
        for (int i = 0, s = 0, d = 0; i < pixels; i++, s += 3, d += 4)
        {
            // Limited-range BT.709 fixed-point (scaled by 65536):
            // Y' = (Y - 16) * (255 / 219), Cb = (U - 128) * (255 / 224), Cr = (V - 128) * (255 / 224)
            // R = Y' + 1.5748 * Cr, G = Y' - 0.187324 * Cb - 0.468124 * Cr, B = Y' + 1.8556 * Cb
            var y = (yuv[s] - 16) * 76309;
            var u = yuv[s + 1] - 128;
            var v = yuv[s + 2] - 128;
            var r = (y + 117489 * v + 32768) >> 16;
            var g = (y - 13975 * u - 34925 * v + 32768) >> 16;
            var b = (y + 138438 * u + 32768) >> 16;
            bgra[d] = (byte)Math.Clamp(b, 0, 255);
            bgra[d + 1] = (byte)Math.Clamp(g, 0, 255);
            bgra[d + 2] = (byte)Math.Clamp(r, 0, 255);
            bgra[d + 3] = 255;
        }
    }

    /// <summary>Converts packed 8-bit MSB limited-range BT.2020 (Y, U, V) triplets matching Core.hlsl PSRgbToP010 into opaque BGRA32.</summary>
    internal static void ConvertYuv2020LimitedToBgra(ReadOnlySpan<byte> yuv, Span<byte> bgra, string? hdrTransfer)
    {
        var pixels = Math.Min(yuv.Length / 3, bgra.Length / 4);
        var pqLift = string.Equals(hdrTransfer, "smpte2084", StringComparison.OrdinalIgnoreCase);
        for (int i = 0, s = 0, d = 0; i < pixels; i++, s += 3, d += 4)
        {
            // Limited-range BT.2020 NCL fixed-point (scaled by 65536):
            // R = Y' + 1.4746 * Cr, G = Y' - 0.164553 * Cb - 0.571353 * Cr, B = Y' + 1.8814 * Cb
            var y = (yuv[s] - 16) * 76309;
            var u = yuv[s + 1] - 128;
            var v = yuv[s + 2] - 128;
            var r = Math.Clamp((y + 110014 * v + 32768) >> 16, 0, 255);
            var g = Math.Clamp((y - 12277 * u - 42626 * v + 32768) >> 16, 0, 255);
            var b = Math.Clamp((y + 140363 * u + 32768) >> 16, 0, 255);
            if (pqLift)
            {
                // PQ mid-grey sits lower in code space than sRGB: gentle gain lift for readable SDR preview thumbnails.
                r = Math.Min((r * 340) >> 8, 255);
                g = Math.Min((g * 340) >> 8, 255);
                b = Math.Min((b * 340) >> 8, 255);
            }

            bgra[d] = (byte)b;
            bgra[d + 1] = (byte)g;
            bgra[d + 2] = (byte)r;
            bgra[d + 3] = 255;
        }
    }
}

/// <summary>
/// Shared observable state for the active export's Live Export Preview and telemetry card (bound by ExportProgressCard; zero fields on MainWindow/MainViewModel).
/// </summary>
public sealed partial class ExportProgressState : ObservableObject
{
    public static ExportProgressState Current { get; } = new();

    private ExportLivePreviewTap? _activeTap;
    private ExportTelemetryCalculator? _fallbackTelemetry;
    private Action? _cancel;
    private long _sessionId;
    private long _nextStatusSizeTick;
    private BitmapSource? _pendingFrame;
    private int _frameScheduled;
    private readonly Lock _telemetryGate = new();
    private ExportTelemetrySnapshot _pendingTelemetry;
    private int _telemetryScheduled;

    [ObservableProperty] private bool _isExporting;
    [ObservableProperty] private bool _hasVideoPreview;
    [ObservableProperty] private bool _isLivePreviewEnabled = true;
    [ObservableProperty] private BitmapSource? _previewFrame;
    [ObservableProperty] private string _outputName = "";
    [ObservableProperty] private string _phaseText = "";
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private bool _isIndeterminate = true;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private string _timecodeText = "00:00:00:00";
    [ObservableProperty] private string _frameText = "—";
    [ObservableProperty] private string _encodeFpsText = "—";
    [ObservableProperty] private string _speedText = "—";
    [ObservableProperty] private string _etaText = "—";
    [ObservableProperty] private string _fileSizeText = "—";
    [ObservableProperty] private bool _canCancel;

    public bool ShowPreviewImage => HasVideoPreview && IsLivePreviewEnabled;

    partial void OnHasVideoPreviewChanged(bool value) => OnPropertyChanged(nameof(ShowPreviewImage));

    partial void OnIsLivePreviewEnabledChanged(bool value)
    {
        if (_activeTap is { } tap)
            tap.Enabled = value;
        if (!value)
        {
            Interlocked.Exchange(ref _pendingFrame, null);
            PreviewFrame = null;
        }

        OnPropertyChanged(nameof(ShowPreviewImage));
    }

    /// <summary>Starts tracking an active export and returns a scope that ends tracking on dispose (plus the optional GPU preview tap).</summary>
    public IDisposable Begin(
        string outputPath,
        long totalFrames,
        double outputFps,
        TimeSpan expectedDuration,
        bool hasVideoPreview,
        Action? cancel,
        out ExportLivePreviewTap? tap)
    {
        var session = Interlocked.Increment(ref _sessionId);
        _activeTap?.Stop();

        var calc = new ExportTelemetryCalculator(totalFrames, outputFps, expectedDuration, Stopwatch.GetTimestamp());
        _fallbackTelemetry = calc;
        _cancel = cancel;
        _nextStatusSizeTick = 0;

        ExportLivePreviewTap? created = null;
        if (hasVideoPreview)
        {
            created = new ExportLivePreviewTap(
                frame => PostFrame(session, frame),
                snapshot => PostTelemetry(session, snapshot),
                calc)
            {
                Enabled = IsLivePreviewEnabled,
            };
        }

        _activeTap = created;
        tap = created;

        var name = string.IsNullOrWhiteSpace(outputPath) ? "Export" : Path.GetFileName(outputPath.Trim().Trim('"'));
        RunOnUi(() =>
        {
            if (Volatile.Read(ref _sessionId) != session)
                return;
            OutputName = name;
            PhaseText = "Starting export...";
            HasVideoPreview = hasVideoPreview;
            PreviewFrame = null;
            ProgressPercent = 0;
            IsIndeterminate = true;
            ProgressText = "";
            TimecodeText = ExportTelemetryCalculator.FormatTimecode(TimeSpan.Zero, outputFps);
            FrameText = totalFrames > 0 ? ExportTelemetryCalculator.FormatFrames(0, totalFrames) : "—";
            EncodeFpsText = "—";
            SpeedText = "—";
            EtaText = "—";
            FileSizeText = "—";
            CanCancel = cancel is not null;
            IsExporting = true;
        });

        return new Scope(this, session);
    }

    /// <summary>Updates phase/status text and (for Copy / Audio-Only exports without a GPU pipe tap) telemetry from FFmpeg progress.</summary>
    public void ReportFfmpegProgress(FfmpegProgress report, string outputPath, bool usesGpuPipe)
    {
        var session = Volatile.Read(ref _sessionId);
        if (!usesGpuPipe && report.Position is { } pos && _fallbackTelemetry is { } calc)
        {
            var now = Stopwatch.GetTimestamp();
            if (now >= Volatile.Read(ref _nextStatusSizeTick))
            {
                Volatile.Write(ref _nextStatusSizeTick, now + 250 * Stopwatch.Frequency / 1000);
                var bytes = ExportTelemetryCalculator.TryFileSize(outputPath);
                PostTelemetry(session, calc.Sample(0, pos, bytes, now));
            }
        }

        if (report.Line.Length > 0 && !report.Line.StartsWith("frame=", StringComparison.Ordinal))
        {
            var line = report.Line;
            RunOnUi(() =>
            {
                if (Volatile.Read(ref _sessionId) == session && IsExporting)
                    PhaseText = line;
            });
        }
    }

    /// <summary>Cancels the active export, if any.</summary>
    public void CancelExport() => _cancel?.Invoke();

    private void End(long session)
    {
        if (Volatile.Read(ref _sessionId) != session)
            return;
        _activeTap?.Stop();
        _activeTap = null;
        _fallbackTelemetry = null;
        _cancel = null;
        Interlocked.Exchange(ref _pendingFrame, null);

        RunOnUi(() =>
        {
            if (Volatile.Read(ref _sessionId) != session)
                return;
            IsExporting = false;
            HasVideoPreview = false;
            PreviewFrame = null;
            CanCancel = false;
            PhaseText = "";
        });
    }

    private void PostFrame(long session, BitmapSource frozenFrame)
    {
        if (Volatile.Read(ref _sessionId) != session || !IsLivePreviewEnabled)
            return;
        Interlocked.Exchange(ref _pendingFrame, frozenFrame);
        if (Interlocked.Exchange(ref _frameScheduled, 1) != 0)
            return;
        RunOnUi(() =>
        {
            Volatile.Write(ref _frameScheduled, 0);
            var latest = Interlocked.Exchange(ref _pendingFrame, null);
            if (latest is not null && Volatile.Read(ref _sessionId) == session && IsExporting && IsLivePreviewEnabled)
                PreviewFrame = latest;
        }, DispatcherPriority.Render);
    }

    private void PostTelemetry(long session, ExportTelemetrySnapshot snapshot)
    {
        if (Volatile.Read(ref _sessionId) != session)
            return;
        lock (_telemetryGate)
            _pendingTelemetry = snapshot;
        if (Interlocked.Exchange(ref _telemetryScheduled, 1) != 0)
            return;
        RunOnUi(() =>
        {
            Volatile.Write(ref _telemetryScheduled, 0);
            if (Volatile.Read(ref _sessionId) != session || !IsExporting)
                return;
            ExportTelemetrySnapshot latest;
            lock (_telemetryGate)
                latest = _pendingTelemetry;
            ApplyTelemetry(latest);
        });
    }

    private void ApplyTelemetry(in ExportTelemetrySnapshot s)
    {
        IsIndeterminate = s.IsIndeterminate;
        ProgressPercent = s.ProgressPercent;
        ProgressText = s.IsIndeterminate ? "" : string.Create(CultureInfo.InvariantCulture, $"{s.ProgressPercent:0}%");
        TimecodeText = ExportTelemetryCalculator.FormatTimecode(s.Position, s.OutputFps);
        FrameText = ExportTelemetryCalculator.FormatFrames(s.FramesDone, s.TotalFrames);
        EncodeFpsText = ExportTelemetryCalculator.FormatEncodeFps(s.EncodeFps);
        SpeedText = ExportTelemetryCalculator.FormatSpeed(s.SpeedFactor);
        EtaText = ExportTelemetryCalculator.FormatEta(s.Eta);
        FileSizeText = ExportTelemetryCalculator.FormatFileSize(s.OutputBytes);
        if (s.FramesDone > 0 && PhaseText.StartsWith("Starting", StringComparison.Ordinal))
            PhaseText = "Encoding...";
    }

    private static void RunOnUi(Action action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action, priority);
    }

    private sealed class Scope(ExportProgressState owner, long session) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.End(session);
        }
    }

    /// <summary>Forwards FFmpeg progress reports directly on the reporting thread to <see cref="ExportProgressState"/> and the caller's <see cref="IProgress{T}"/>.</summary>
    public IProgress<FfmpegProgress> Forward(IProgress<FfmpegProgress> inner, string outputPath, bool usesGpuPipe) =>
        new ProgressForwarder(this, inner, outputPath, usesGpuPipe);

    private sealed class ProgressForwarder(ExportProgressState state, IProgress<FfmpegProgress> inner, string outputPath, bool usesGpuPipe) : IProgress<FfmpegProgress>
    {
        public void Report(FfmpegProgress value)
        {
            state.ReportFfmpegProgress(value, outputPath, usesGpuPipe);
            inner.Report(value);
        }
    }
}
