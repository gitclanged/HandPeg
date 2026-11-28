using HandPegApp.Services;

namespace HandPegApp.Shell;

// ----- Pass 6.0C: Unpack AI Audio Stems job state -----
// The source clips whose HTDemucs v4 separation is running (so the menu never starts a second one) and the shared AudioStemService
// (it targets AiWorkerHost.Shared, so one instance serves every project tab). Kept out of MainViewModel (shell budget).
internal static class AudioStemJobs
{
    private static readonly HashSet<Guid> Running = [];
    private static readonly Lazy<AudioStemService> Shared = new(() => new AudioStemService());

    /// <summary>The editor's stem separation service (created on first use, never before Frame 1).</summary>
    public static AudioStemService Service => Shared.Value;

    /// <summary>Whether a separation of <paramref name="clipId"/> is running.</summary>
    public static bool IsRunning(Guid clipId)
    {
        lock (Running)
            return Running.Contains(clipId);
    }

    /// <summary>Marks a separation of <paramref name="clipId"/> as running; false when one already is.</summary>
    public static bool TryStart(Guid clipId)
    {
        lock (Running)
            return Running.Add(clipId);
    }

    /// <summary>Marks the separation of <paramref name="clipId"/> as finished (done, failed or cancelled).</summary>
    public static void Finish(Guid clipId)
    {
        lock (Running)
            Running.Remove(clipId);
    }
}
