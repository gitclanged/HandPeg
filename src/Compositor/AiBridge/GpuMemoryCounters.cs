using System.Globalization;
using System.Runtime.InteropServices;

namespace HandPegApp.Compositor.AiBridge;

/// <summary>
/// Pass 6.0B2 (F13): every process's memory use on each adapter, system-wide, from the "GPU Adapter Memory" performance counters (keyed by
/// LUID). DXGI's QueryVideoMemoryInfo reports only the calling process's usage, so the editor alone would miss the compositor workers', the AI
/// worker's and any other program's allocations on a card before AI routing admits a model there. False when the counters are unavailable.
/// </summary>
internal static unsafe partial class GpuMemoryCounters
{
    private const uint FormatLarge = 0x00000400, MoreData = 0x800007D2;

    /// <summary>Dedicated (VRAM) and shared (system memory) bytes every process uses on each adapter, by LUID; false when unknown.</summary>
    public static bool TryRead(out Dictionary<long, (long Dedicated, long Shared)> usage)
    {
        usage = [];
        nint query = 0;
        if (PdhOpenQueryW(null, 0, &query) != 0 || query == 0)
            return false;
        try
        {
            nint dedicated = 0, shared = 0;
            if (PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Dedicated Usage", 0, &dedicated) != 0
                || PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Shared Usage", 0, &shared) != 0 || PdhCollectQueryData(query) != 0)
                return false;
            return Collect(dedicated, usage, shared: false) && Collect(shared, usage, shared: true);
        }
        finally
        {
            _ = PdhCloseQuery(query);
        }
    }

    /// <summary>The LUID an instance name carries ("luid_0x00000000_0x0000D1E6_phys_0": high part, low part); null when it carries none. Pure.</summary>
    internal static long? Luid(string instance)
    {
        var parts = instance.Split('_');
        if (parts.Length < 3 || !parts[0].Equals("luid", StringComparison.OrdinalIgnoreCase) || !Hex(parts[1], out var high) || !Hex(parts[2], out var low))
            return null;
        return (long)(((ulong)high << 32) | low);
    }

    private static bool Hex(string text, out uint value)
    {
        value = 0;
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && uint.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    // Sums each instance's value into its LUID (a linked adapter lists one instance per physical adapter).
    private static bool Collect(nint counter, Dictionary<long, (long Dedicated, long Shared)> usage, bool shared)
    {
        uint bytes = 0, count = 0;
        var status = PdhGetFormattedCounterArrayW(counter, FormatLarge, &bytes, &count, null);
        if (status == 0)
            return true; // no instance: nothing is in use anywhere
        if (status != MoreData || bytes == 0)
            return false;
        var buffer = NativeMemory.Alloc(bytes);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, FormatLarge, &bytes, &count, (CounterItem*)buffer) != 0)
                return false;
            var items = (CounterItem*)buffer;
            for (var i = 0; i < count; i++)
            {
                // PDH_CSTATUS_VALID_DATA (0) or PDH_CSTATUS_NEW_DATA (1).
                if (items[i].Status > 1 || items[i].Name is null || Luid(new string(items[i].Name)) is not { } luid)
                    continue;
                usage.TryGetValue(luid, out var seen);
                var value = Math.Max(items[i].Value, 0);
                usage[luid] = shared ? (seen.Dedicated, seen.Shared + value) : (seen.Dedicated + value, seen.Shared);
            }

            return true;
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    // PDH_FMT_COUNTERVALUE_ITEM_W (64-bit): the instance name, then PDH_FMT_COUNTERVALUE (status, its 8-byte aligned value union).
    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public char* Name;
        public uint Status;
        public long Value;
    }

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhOpenQueryW(string? dataSource, nint userData, nint* query);

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhAddEnglishCounterW(nint query, string path, nint userData, nint* counter);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCollectQueryData(nint query);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhGetFormattedCounterArrayW(nint counter, uint format, uint* bufferBytes, uint* itemCount, CounterItem* items);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCloseQuery(nint query);
}
