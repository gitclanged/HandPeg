using System.Diagnostics;
using System.Globalization;
using System.IO;
using HandPegApp.Compositor.Native;

namespace HandPegApp.Services;

/// <summary>
/// Native GPU breadcrumbs for diagnosing hard hangs: ENTER/LEAVE lines around hang-prone D3D11, DXGI and Media Foundation calls (keyed
/// mutexes, Present, ResizeBuffers, Source Reader read/seek, MFTs, overlay window region). Lines bypass the OS cache so after a freeze the
/// file names the in-flight call, process, thread and adapter.
/// <para>Two write disciplines (<see cref="BreadcrumbFile"/>):</para>
/// <list type="bullet">
/// <item><see cref="Enter(string, long)"/>, <see cref="Enter(string, string)"/> and <see cref="Mark"/> write through synchronously; used
/// for infrequent calls (open, seek, resize, transform setup).</item>
/// <item><see cref="EnterHot"/> wraps per-frame calls (Present, AcquireSync/ReleaseSync, ReadSample, CopyHardwareFrame,
/// ProcessInput/ProcessOutput): formatted allocation-free into a per-thread slot, flushed by a background thread every
/// <see cref="BreadcrumbFile.FlushMilliseconds"/> ms, so any call blocked longer than one period is on disk well within the 2 s TDR
/// window.</item>
/// </list>
/// <para>Enabled by <see cref="FlagFile"/> in <see cref="Folder"/>, HANDPEG_GPU_BREADCRUMBS=1 or preview tracing
/// (<see cref="PreviewTrace.IsOn"/>), read once at start. Disabled cost: one static null check.</para>
/// <para>Direct3D 12 (Pass 6.0A): <see cref="EnableDred"/> turns on DRED (Device Removed Extended Data: auto-breadcrumbs with their
/// marker contexts, and page-fault capture) before the worker's D3D12 device is made, whenever breadcrumbs are on or HANDPEG_D3D12_DRED=1;
/// on a removal <see cref="CaptureDred"/> writes the GPU's own trail (the last completed operation of each command list, and the
/// allocations at a faulting address) beside the CPU-side ENTER/LEAVE lines. With no breadcrumbs file to hold it (HANDPEG_D3D12_DRED=1
/// standalone, Pass 6.0A2 F1) the whole report goes to its own file next to HandPeg.log (<see cref="DredReportPath"/>).</para>
/// </summary>
internal static unsafe class GpuNativeBreadcrumbs
{
    /// <summary>Where the breadcrumbs and the sentinel's log are kept: %LOCALAPPDATA%\HandPeg\CrashReports.</summary>
    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HandPeg", "CrashReports");

    /// <summary>Flag file in <see cref="Folder"/> enabling breadcrumbs for subsequently started processes.</summary>
    public const string FlagFile = "gpu-breadcrumbs.on";

    /// <summary>Whether this process leaves breadcrumbs (decided once, at its start).</summary>
    public static readonly bool On = IsAsked();

    /// <summary>The card this process draws on (its LUID), named on every line; set when its device is made.</summary>
    public static long Adapter;

    private static readonly string Role = Environment.GetCommandLineArgs().Any(a => a.Equals("--compositor-worker", StringComparison.OrdinalIgnoreCase)) ? "worker" : "editor";
    private static readonly BreadcrumbFile? Log = On ? BreadcrumbFile.OpenInFolder(Folder, Role) : null;

    /// <summary>In-flight call token; <see cref="Leave"/> records LEAVE (no-op when disabled).</summary>
    public readonly struct Crumb
    {
        private readonly BreadcrumbFile? _file;
        private readonly string? _op;
        private readonly long _started;
        private readonly bool _hot;

        internal Crumb(BreadcrumbFile file, string op, long started, bool hot) => (_file, _op, _started, _hot) = (file, op, started, hot);

        public void Leave(int hresult = 0) => _file?.Leave(_op!, _started, hresult, _hot);
    }

    /// <summary>Before a native call: its ENTER line is on disk before this returns.</summary>
    public static Crumb Enter(string op, long detail = 0) => Log is { } log ? log.Enter(op, detail, hot: false) : default;

    /// <summary>Before a native call, with a short description of its arguments (written through).</summary>
    public static Crumb Enter(string op, string detail) => Log is { } log ? log.Enter(op, detail) : default;

    /// <summary>Per-frame ENTER recorded in memory and flushed by the background writer.</summary>
    public static Crumb EnterHot(string op, long detail = 0) => Log is { } log ? log.Enter(op, detail, hot: true) : default;

    /// <summary>A standalone line (a state reached, a choice made), written through.</summary>
    public static void Mark(string op, string detail) => Log?.Mark(op, detail);

    /// <summary>
    /// Pass 6.0B2: before a cross-adapter heap, fence, copy or wait call (<see cref="Compositor.CrossAdapterContract.Crumbs"/>): written through
    /// and naming the adapter it runs on, so a secondary GPU's TDR or a refused share is pinned to its last cross-adapter call.
    /// </summary>
    public static Crumb EnterCrossAdapter(string op, long adapterLuid, long detail) =>
        Log is { } log ? log.Enter(op, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"luid 0x{adapterLuid:X} {detail}")) : default;

    // ----- DRED (d3d12.h ID3D12DeviceRemovedExtendedData*) -----

    /// <summary>Whether DRED was forced on for this process's D3D12 devices (<see cref="EnableDred"/>).</summary>
    public static bool DredOn { get; private set; }

    /// <summary>
    /// Forces DRED auto-breadcrumbs, breadcrumb contexts and page-fault capture on, before a D3D12 device is made: through the Agility SDK
    /// device factory's configuration when the device comes from one (<paramref name="deviceFactory"/>), else the process's
    /// (D3D12GetDebugInterface). On when breadcrumbs are (preview builds) or HANDPEG_D3D12_DRED=1; HANDPEG_D3D12_DRED=0 leaves Windows'
    /// defaults. Without a breadcrumbs file (asked for standalone) it first arms the report file next to HandPeg.log, so a removal's report
    /// is kept even when forcing DRED on fails. Costs a few percent of command recording; never fails a device.
    /// </summary>
    public static void EnableDred(nint deviceFactory)
    {
        var asked = Environment.GetEnvironmentVariable("HANDPEG_D3D12_DRED");
        if (asked == "0" || (!On && asked != "1"))
            return;
        if (Log is null)
            ArmDredReport(AppPaths.Logs);
        nint settings = 0;
        try
        {
            var id = Iid.D3D12DredSettings1;
            var classId = Clsid.D3D12DeviceRemovedExtendedData;
            var hr = deviceFactory != 0
                ? ((delegate* unmanaged<nint, Guid*, Guid*, nint*, int>)Com.Table(deviceFactory)[ID3D12DeviceFactorySlot.GetConfigurationInterface])(deviceFactory, &classId, &id, &settings)
                : D3D12.D3D12GetDebugInterface(&id, &settings);
            if (hr < 0 || settings == 0)
            {
                id = Iid.D3D12DredSettings;
                hr = deviceFactory != 0
                    ? ((delegate* unmanaged<nint, Guid*, Guid*, nint*, int>)Com.Table(deviceFactory)[ID3D12DeviceFactorySlot.GetConfigurationInterface])(deviceFactory, &classId, &id, &settings)
                    : D3D12.D3D12GetDebugInterface(&id, &settings);
                if (hr < 0 || settings == 0)
                    return;
            }

            var table = Com.Table(settings);
            ((delegate* unmanaged<nint, uint, void>)table[ID3D12DeviceRemovedExtendedDataSettingsSlot.SetAutoBreadcrumbsEnablement])(settings, D3D12.DredForcedOn);
            ((delegate* unmanaged<nint, uint, void>)table[ID3D12DeviceRemovedExtendedDataSettingsSlot.SetPageFaultEnablement])(settings, D3D12.DredForcedOn);
            if (id == Iid.D3D12DredSettings1)
                ((delegate* unmanaged<nint, uint, void>)table[ID3D12DeviceRemovedExtendedDataSettings1Slot.SetBreadcrumbContextEnablement])(settings, D3D12.DredForcedOn);
            DredOn = true;
            Mark("DRED", deviceFactory != 0 ? "on (device factory)" : "on");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        finally
        {
            Com.Release(ref settings);
        }
    }

    /// <summary>What DRED said about a removed device: its state, the faulting address, the last completed operation, and the trail.</summary>
    public sealed record DredReport(uint DeviceState, ulong PageFaultAddress, int LastOp, IReadOnlyList<string> Lines)
    {
        /// <summary>One line for the worker's message: the reason, the device state and the operation the GPU stopped after.</summary>
        public string Summary(int removedReason) => string.Create(CultureInfo.InvariantCulture,
            $"Device removed (0x{removedReason:X8}), DRED {StateName(DeviceState)}{(LastOp >= 0 ? ", last completed " + D3D12.BreadcrumbOpName((uint)LastOp) : "")}{(PageFaultAddress != 0 ? $", page fault at 0x{PageFaultAddress:X}" : "")}");

        /// <summary>Writes the report's fields into the control block (the editor's crash report reads them).</summary>
        public void Publish(ref ControlBlock control)
        {
            control.DredDeviceState = (int)DeviceState;
            control.DredPageFaultAddress = (long)PageFaultAddress;
            control.DredLastOp = LastOp;
        }

        private static string StateName(uint state) => state switch
        {
            D3D12.DredDeviceHung => "hung",
            D3D12.DredDeviceFault => "fault",
            D3D12.DredDevicePageFault => "page fault",
            _ => "state unknown",
        };
    }

    /// <summary>
    /// Reads DRED from a removed D3D12 device (while it still exists) and writes its trail as DRED lines: each command list the GPU did not
    /// finish, with its operations around the last completed one and their marker contexts, then the allocations at and recently freed near
    /// a faulting address, and last its summary; the whole report is also appended to <see cref="DredReportPath"/> when armed. Returns the
    /// report (empty lines when DRED was off or the runtime has none); never throws.
    /// </summary>
    public static DredReport CaptureDred(nint device, int removedReason)
    {
        var lines = new List<string> { string.Create(CultureInfo.InvariantCulture, $"removed 0x{removedReason:X8}") };
        uint state = 0;
        ulong fault = 0;
        var lastOp = -1;
        nint dred = 0;
        try
        {
            dred = Com.Query(device, Iid.D3D12Dred2);
            var dred2 = dred != 0;
            if (dred == 0)
                dred = Com.Query(device, Iid.D3D12Dred1);
            if (dred == 0)
                return Finish(new DredReport(0, 0, -1, lines), removedReason);

            var table = Com.Table(dred);
            if (dred2)
                state = ((delegate* unmanaged<nint, uint>)table[ID3D12DeviceRemovedExtendedData2Slot.GetDeviceState])(dred);

            AutoBreadcrumbNode1* head = null;
            if (((delegate* unmanaged<nint, AutoBreadcrumbNode1**, int>)table[ID3D12DeviceRemovedExtendedData1Slot.GetAutoBreadcrumbsOutput1])(dred, &head) >= 0)
                lastOp = Trail(head, lines);

            var output = default(DredPageFaultOutput2);
            var faultHr = dred2
                ? ((delegate* unmanaged<nint, DredPageFaultOutput2*, int>)table[ID3D12DeviceRemovedExtendedData2Slot.GetPageFaultAllocationOutput2])(dred, &output)
                : ((delegate* unmanaged<nint, DredPageFaultOutput2*, int>)table[ID3D12DeviceRemovedExtendedData1Slot.GetPageFaultAllocationOutput1])(dred, &output);
            if (faultHr >= 0 && output.PageFaultVa != 0)
            {
                fault = output.PageFaultVa;
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"page fault at 0x{fault:X}"));
                Allocations("existing", output.HeadExistingAllocationNode, lines);
                Allocations("recently freed", output.HeadRecentFreedAllocationNode, lines);
            }
        }
        catch (System.Runtime.InteropServices.SEHException ex)
        {
            // A11 (Pass 6.0A4): DRED's memory is validated before every read (Kernel32.Readable), never caught as an access violation.
            lines.Add("reading DRED failed: " + ex.GetType().Name);
        }
        finally
        {
            Com.Release(ref dred);
        }

        return Finish(new DredReport(state, fault, lastOp, lines), removedReason);
    }

    // The trail into the breadcrumbs, then the summary (last: a thread's ring keeps its newest lines, so the headline outlives a long
    // trail), then the whole report into the standalone file when one is armed.
    private static DredReport Finish(DredReport report, int removedReason)
    {
        var summary = report.Summary(removedReason);
        foreach (var line in report.Lines)
            Mark("DRED", line);
        Mark("DRED", summary);
        PersistDredReport(report, summary);
        return report;
    }

    // ----- DRED report file (no breadcrumbs file: HANDPEG_D3D12_DRED=1 standalone) -----

    /// <summary>File name pattern of the standalone DRED reports (deleted after three days).</summary>
    public const string DredReportPattern = "d3d12-dred-*.log";

    private static readonly Lock DredReportGate = new();
    private static string? _dredReportPath;

    /// <summary>
    /// Where this process appends a removal's DRED report when no breadcrumbs file holds it: d3d12-dred-{role}-{pid}.log next to
    /// HandPeg.log, made by the first report (no report, no file). Null until <see cref="EnableDred"/> arms it.
    /// </summary>
    public static string? DredReportPath => Volatile.Read(ref _dredReportPath);

    /// <summary>
    /// Arms the standalone report file in <paramref name="folder"/> (made when missing; reports older than three days deleted). False, and
    /// the previous arming kept, when the folder cannot be used.
    /// </summary>
    internal static bool ArmDredReport(string folder)
    {
        lock (DredReportGate)
        {
            try
            {
                var path = Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"d3d12-dred-{Role}-{Environment.ProcessId}.log"));
                if (string.Equals(path, _dredReportPath, StringComparison.OrdinalIgnoreCase))
                    return true;
                Directory.CreateDirectory(folder);
                foreach (var old in Directory.EnumerateFiles(folder, DredReportPattern))
                {
                    if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-3))
                        TryDelete(old);
                }

                Volatile.Write(ref _dredReportPath, path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Appends one report (a header naming the time, process, adapter and whether DRED was forced on, the summary, every trail line) to
    /// <see cref="DredReportPath"/>, written through to disk; does nothing when unarmed, never throws.
    /// </summary>
    internal static void PersistDredReport(DredReport report, string summary)
    {
        lock (DredReportGate)
        {
            if (_dredReportPath is not { } path)
                return;
            try
            {
                var text = new System.Text.StringBuilder(256);
                text.Append(CultureInfo.InvariantCulture,
                    $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}Z {Role} pid {Environment.ProcessId} adapter 0x{Adapter:X} DRED {(DredOn ? "forced on" : "Windows defaults")}\r\n");
                text.Append(summary).Append("\r\n");
                foreach (var line in report.Lines)
                    text.Append(line).Append("\r\n");
                text.Append("\r\n");
                using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.WriteThrough);
                file.Write(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
                file.Flush(flushToDisk: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Each unfinished command list's operations around its last completed one; the op the GPU finished last (-1 none found).
    // A11 (Pass 6.0A4): every DRED pointer is checked (non-null, aligned, committed readable memory) before it is read, every walk is
    // bounded (64 lists, 16 allocations, 4,096 contexts, 256-character names), so a torn runtime list ends the walk instead of the process.
    private static int Trail(AutoBreadcrumbNode1* node, List<string> lines)
    {
        var last = -1;
        for (var n = 0; n < 64 && HandPegApp.Native.Kernel32.Readable(node, (nuint)sizeof(AutoBreadcrumbNode1), 8); node = node->Next, n++)
        {
            var count = node->BreadcrumbCount;
            var completed = HandPegApp.Native.Kernel32.Readable(node->LastBreadcrumbValue, sizeof(uint), 4) ? *node->LastBreadcrumbValue : 0;
            if (count == 0 || completed >= count || node->CommandHistory == null)
                continue;
            var list = Name(node->CommandListDebugNameW, node->CommandListDebugNameA);
            var queue = Name(node->CommandQueueDebugNameW, node->CommandQueueDebugNameA);
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"list '{list}' on '{queue}': {completed} of {count} operations completed"));
            var from = completed > 4 ? completed - 4 : 0;
            var to = Math.Min(count, completed + 4);
            if (!HandPegApp.Native.Kernel32.Readable(node->CommandHistory + from, (to - from) * (nuint)sizeof(uint), 4))
                continue;
            var contexts = Math.Min(node->BreadcrumbContextsCount, 4096u);
            if (contexts > 0 && !HandPegApp.Native.Kernel32.Readable(node->BreadcrumbContexts, contexts * (nuint)sizeof(DredBreadcrumbContext), 8))
                contexts = 0;
            for (var i = from; i < to; i++)
            {
                var op = node->CommandHistory[i];
                var context = "";
                for (uint c = 0; c < contexts; c++)
                {
                    if (node->BreadcrumbContexts[c].BreadcrumbIndex == i && node->BreadcrumbContexts[c].ContextString != null)
                        context = " (" + Bounded(node->BreadcrumbContexts[c].ContextString) + ")";
                }

                lines.Add(string.Create(CultureInfo.InvariantCulture, $"  {(i + 1 == completed ? "last done" : i == completed ? "in flight" : "         ")} [{i}] {D3D12.BreadcrumbOpName(op)}{context}"));
                if (i + 1 == completed && last < 0)
                    last = (int)op;
            }
        }

        return last;
    }

    private static void Allocations(string kind, DredAllocationNode1* node, List<string> lines)
    {
        for (var n = 0; n < 16 && HandPegApp.Native.Kernel32.Readable(node, (nuint)sizeof(DredAllocationNode1), 8); node = node->Next, n++)
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"  {kind}: {Name(node->ObjectNameW, node->ObjectNameA)} (allocation type {node->AllocationType})"));
    }

    private static string Name(char* wide, byte* narrow) =>
        wide != null ? Bounded(wide) : narrow != null ? Bounded(narrow) : "unnamed";

    // A NUL-terminated name of at most 256 characters, each page checked before it is read ("?" when unreadable).
    private static string Bounded(char* text)
    {
        var length = 0;
        for (; length < 256; length++)
        {
            if ((length == 0 || ((nuint)(text + length) & 4095) == 0) && !HandPegApp.Native.Kernel32.Readable(text + length, sizeof(char), sizeof(char)))
                return length == 0 ? "?" : new string(text, 0, length);
            if (text[length] == (char)0)
                break;
        }

        return new string(text, 0, length);
    }

    private static string Bounded(byte* text)
    {
        var length = 0;
        for (; length < 256; length++)
        {
            if ((length == 0 || ((nuint)(text + length) & 4095) == 0) && !HandPegApp.Native.Kernel32.Readable(text + length, 1, 1))
                return length == 0 ? "?" : new string((sbyte*)text, 0, length);
            if (text[length] == 0)
                break;
        }

        return new string((sbyte*)text, 0, length);
    }

    private static bool IsAsked()
    {
        try
        {
            return Environment.GetEnvironmentVariable("HANDPEG_GPU_BREADCRUMBS") == "1" || File.Exists(Path.Combine(Folder, FlagFile)) || PreviewTrace.IsOn;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
