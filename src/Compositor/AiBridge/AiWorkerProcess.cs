using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HandPegApp.Native;

[assembly: InternalsVisibleTo("HandPeg.AiWorker")]

namespace HandPegApp.Compositor.AiBridge;

// ----- Starting HandPeg.AiWorker.exe: suspended, inside a job object of its own that carries the memory cap, then resumed -----
//
// CreateProcessW with STARTF_FORCEOFFFEEDBACK (no busy cursor), CREATE_NO_WINDOW and below-normal priority. The job holds the worker
// before its first instruction runs: JOB_OBJECT_LIMIT_PROCESS_MEMORY at AiWorkerPolicy.MemoryCapBytes (going over fails the worker's
// allocation and ends it, never the editor), KILL_ON_JOB_CLOSE (the worker never outlives the editor, even after a crash) and
// DIE_ON_UNHANDLED_EXCEPTION (a crash ends it at once, without an error dialog). The assembly attribute above lets the worker (tools\AiWorker,
// a project of its own that references this one) use the internal protocol, the D3D12 device and the shared ring.

/// <summary>A started worker process: its handle and its job (both owned; closing the job ends the worker).</summary>
internal sealed partial class AiWorkerProcess : IDisposable
{
    private const int ExtendedLimitInformationClass = 9;
    private const uint LimitProcessMemory = 0x100, DieOnUnhandledException = 0x400, KillOnJobClose = 0x2000;
    private const uint CreateSuspended = 0x4, BelowNormalPriority = 0x4000, CreateNoWindow = 0x08000000;
    private const int ForceOffFeedback = 0x80;

    private nint _process, _job;

    private AiWorkerProcess(nint process, nint job, int processId) => (_process, _job, ProcessId) = (process, job, processId);

    public int ProcessId { get; }

    /// <summary>The process handle (owned here): signalled once the worker has exited.</summary>
    public nint Handle => _process;

    public bool HasExited => _process == 0 || Kernel32.WaitForSingleObject(_process, 0) == 0;

    /// <summary>The worker's exit code; -1 while it runs or when unknown.</summary>
    public int ExitCode => _process != 0 && HasExited && Kernel32.GetExitCodeProcess(_process, out var code) ? (int)code : -1;

    /// <summary>Starts <paramref name="program"/> with <paramref name="arguments"/> in a new job capped at <paramref name="memoryCapBytes"/> of private commit.</summary>
    public static unsafe AiWorkerProcess Start(string program, string arguments, long memoryCapBytes)
    {
        var job = Kernel32.CreateJobObject(0, null);
        if (job == 0)
            throw new InvalidOperationException("CreateJobObject failed (" + Marshal.GetLastPInvokeError() + ").");
        var limits = new ExtendedLimitInformation
        {
            Basic = new BasicLimitInformation { LimitFlags = LimitProcessMemory | KillOnJobClose | DieOnUnhandledException },
            ProcessMemoryLimit = (nuint)Math.Max(memoryCapBytes, AiWorkerPolicy.MinimumCap),
        };
        if (!Kernel32.SetInformationJobObject(job, ExtendedLimitInformationClass, ref limits, (uint)sizeof(ExtendedLimitInformation)))
        {
            var error = Marshal.GetLastPInvokeError();
            Kernel32.CloseHandle(job);
            throw new InvalidOperationException("SetInformationJobObject failed (" + error + ").");
        }

        var commandLine = "\"" + program + "\" " + arguments + "\0";
        var startup = new StartupInfo { Size = sizeof(StartupInfo), Flags = ForceOffFeedback };
        ProcessInformation started;
        bool made;
        fixed (char* line = commandLine)
            made = Kernel32.CreateProcess(program, line, 0, 0, 0, CreateSuspended | CreateNoWindow | BelowNormalPriority, 0, null, &startup, &started);
        if (!made)
        {
            var error = Marshal.GetLastPInvokeError();
            Kernel32.CloseHandle(job);
            throw new InvalidOperationException("CreateProcess failed for " + program + " (" + error + ").");
        }

        if (!Kernel32.AssignProcessToJobObject(job, started.Process))
        {
            var error = Marshal.GetLastPInvokeError();
            _ = Kernel32.TerminateProcess(started.Process, 1);
            Kernel32.CloseHandle(started.Thread);
            Kernel32.CloseHandle(started.Process);
            Kernel32.CloseHandle(job);
            throw new InvalidOperationException("AssignProcessToJobObject failed (" + error + ").");
        }

        _ = Kernel32.ResumeThread(started.Thread);
        Kernel32.CloseHandle(started.Thread);
        return new AiWorkerProcess(started.Process, job, started.ProcessId);
    }

    /// <summary>Ends the worker now (its in-flight job is lost); true once it has exited within <paramref name="waitMilliseconds"/>.</summary>
    public bool Kill(int waitMilliseconds = 2000)
    {
        if (_process == 0)
            return true;
        if (!HasExited)
            _ = Kernel32.TerminateProcess(_process, 1);
        return Kernel32.WaitForSingleObject(_process, (uint)Math.Max(waitMilliseconds, 0)) == 0;
    }

    public void Dispose()
    {
        // Closing the job ends a worker still running (KILL_ON_JOB_CLOSE).
        if (_job != 0)
        {
            Kernel32.CloseHandle(_job);
            _job = 0;
        }

        if (_process != 0)
        {
            Kernel32.CloseHandle(_process);
            _process = 0;
        }
    }

    // The job structs and CreateJobObject, SetInformationJobObject, AssignProcessToJobObject, ResumeThread, TerminateProcess and
    // GetExitCodeProcess are src/Native's (Kernel32): one declaration each, shared with JobObjects and WorkerProcess.
}
