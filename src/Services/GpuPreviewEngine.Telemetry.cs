using System.Diagnostics;
using HandPegApp.Compositor;

namespace HandPegApp.Services;

/// <summary>
/// Pass 6.0B2 (A1-4): the player worker's live load as a managed snapshot: its adapter, whether it renders (play, ghost play-scrub, a scrub
/// moving), decodes (busy lanes) and encodes the Live Encoded Preview (on which card), and its evictable frame cache. Published by the engine's
/// pump, the one thread whose reads of the control block the engine's teardown waits for, so a reader (AI routing) never touches a mapping
/// that teardown may unmap.
/// </summary>
internal sealed record PlayerTelemetry(int Engine, long AdapterLuid, bool Rendering, bool Decoding, long EncoderLuid, long EvictableBytes);

public sealed partial class GpuPreviewEngine
{
    /// <summary>How often the pump publishes <see cref="Telemetry"/>.</summary>
    private const int TelemetryEveryMs = 250;

    private static PlayerTelemetry? _telemetry;
    private static int _engines;
    private readonly int _engineId = Interlocked.Increment(ref _engines);
    private long _telemetryAt;

    /// <summary>The current player's newest snapshot (at most <see cref="TelemetryEveryMs"/> old); null without a player.</summary>
    internal static PlayerTelemetry? Telemetry => Volatile.Read(ref _telemetry);

    // Pump thread only, every TelemetryEveryMs: the current player's words, read while the pump keeps the mapping alive.
    private void PublishTelemetry()
    {
        var now = Stopwatch.GetTimestamp();
        if (now - _telemetryAt < TelemetryEveryMs * Stopwatch.Frequency / 1000 || _disposed || !ReferenceEquals(Current, this))
            return;
        _telemetryAt = now;
        ref var control = ref _client.Memory.Control;
        var rendering = _playing || _ghostPaused || Volatile.Read(ref MultiGpuControl.Float(ref control, MultiGpuControl.ScrubVelocity)) != 0;
        var encoder = Volatile.Read(ref control.LoopbackState) == (int)ExportLoopbackState.Running ? Volatile.Read(ref MultiGpuControl.Long(ref control, MultiGpuControl.EncoderLuid)) : 0;
        Volatile.Write(ref _telemetry, new PlayerTelemetry(_engineId, Volatile.Read(ref control.AdapterLuid), rendering, rendering || Volatile.Read(ref control.BusyDecodeThreads) > 0,
            encoder, Volatile.Read(ref control.CacheBytes) + Volatile.Read(ref control.CacheFreeBytes)));
    }

    // Dispose, before and after the pump's join: this engine's snapshot goes (never another engine's).
    private void ForgetTelemetry()
    {
        if (Volatile.Read(ref _telemetry) is { } seen && seen.Engine == _engineId)
            _ = Interlocked.CompareExchange(ref _telemetry, null, seen);
    }
}
