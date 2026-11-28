using HandPegApp.Compositor.AiBridge;

namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// HandPeg.AiWorker.exe's entry: the arguments AiWorkerHost wrote (AiWorkerArguments.Format), then the job loop until the editor goes.
/// Exit codes are AiWorkerProtocol's (ExitBadArguments, ExitParentGone, ExitOutOfMemory); anything else is a crash.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (AiWorkerArguments.Parse(args) is not { } arguments)
            return AiWorkerProtocol.ExitBadArguments;
        try
        {
            using var service = AiWorkerService.Open(arguments);
            return service?.Run() ?? AiWorkerProtocol.ExitBadArguments;
        }
        catch (OutOfMemoryException)
        {
            return AiWorkerProtocol.ExitOutOfMemory;
        }
    }
}
