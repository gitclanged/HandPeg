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
    private const long CacheTtlMs = 250;

    // Persistent PDH query + scratch buffer + short TTL snapshot to avoid 10-30 ms open/parse/close storms per AI job.
    private static readonly object Gate = new();
    private static nint _query, _dedicated, _shared;
    private static void* _scratch;
    private static uint _scratchBytes;
    private static long _cachedAt;
    private static Dictionary<long, (long Dedicated, long Shared)>? _cached;

    /// <summary>Dedicated (VRAM) and shared (system memory) bytes every process uses on each adapter, by LUID; false when unknown.</summary>
    public static bool TryRead(out Dictionary<long, (long Dedicated, long Shared)> usage)
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            if (_cached is not null && now - _cachedAt < CacheTtlMs)
            {
                usage = new Dictionary<long, (long Dedicated, long Shared)>(_cached);
                return true;
            }

            if (!EnsureQuery() || PdhCollectQueryData(_query) != 0)
            {
                ResetQuery();
                usage = [];
                return false;
            }

            var fresh = new Dictionary<long, (long Dedicated, long Shared)>(4);
            if (!Collect(_dedicated, fresh, shared: false) || !Collect(_shared, fresh, shared: true))
            {
                ResetQuery();
                usage = [];
                return false;
            }

            _cached = fresh;
            _cachedAt = now;
            usage = new Dictionary<long, (long Dedicated, long Shared)>(fresh);
            return true;
        }
    }

    private static bool EnsureQuery()
    {
        if (_query != 0)
            return true;
        nint query = 0, dedicated = 0, shared = 0;
        if (PdhOpenQueryW(null, 0, &query) != 0 || query == 0)
            return false;
        if (PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Dedicated Usage", 0, &dedicated) != 0
            || PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Shared Usage", 0, &shared) != 0)
        {
            _ = PdhCloseQuery(query);
            return false;
        }

        (_query, _dedicated, _shared) = (query, dedicated, shared);
        return true;
    }

    private static void ResetQuery()
    {
        if (_query != 0)
        {
            _ = PdhCloseQuery(_query);
            (_query, _dedicated, _shared) = (0, 0, 0);
        }

        _cached = null;
    }

    /// <summary>The LUID an instance name carries ("luid_0x00000000_0x0000D1E6_phys_0": high part, low part); null when it carries none. Pure.</summary>
    internal static long? Luid(string instance) => Luid(instance.AsSpan());

    internal static long? Luid(ReadOnlySpan<char> instance)
    {
        if (!instance.StartsWith("luid_", StringComparison.OrdinalIgnoreCase))
            return null;
        var rest = instance[5..];
        var sep1 = rest.IndexOf('_');
        if (sep1 < 3 || !Hex(rest[..sep1], out var high))
            return null;
        rest = rest[(sep1 + 1)..];
        var sep2 = rest.IndexOf('_');
        var lowSpan = sep2 >= 0 ? rest[..sep2] : rest;
        if (!Hex(lowSpan, out var low))
            return null;
        return (long)(((ulong)high << 32) | low);
    }

    private static bool Hex(ReadOnlySpan<char> text, out uint value)
    {
        value = 0;
        return text.Length > 2 && text[0] == '0' && (text[1] is 'x' or 'X')
            && uint.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    // Sums each instance's value into its LUID (a linked adapter lists one instance per physical adapter).
    private static bool Collect(nint counter, Dictionary<long, (long Dedicated, long Shared)> usage, bool shared)
    {
        uint bytes = _scratchBytes, count = 0;
        var status = _scratch is not null
            ? PdhGetFormattedCounterArrayW(counter, FormatLarge, &bytes, &count, (CounterItem*)_scratch)
            : PdhGetFormattedCounterArrayW(counter, FormatLarge, &bytes, &count, null);
        if (status == MoreData && bytes > 0)
        {
            if (bytes > _scratchBytes)
            {
                if (_scratch is not null)
                    NativeMemory.Free(_scratch);
                _scratch = NativeMemory.Alloc(bytes);
                _scratchBytes = bytes;
            }

            bytes = _scratchBytes;
            count = 0;
            status = PdhGetFormattedCounterArrayW(counter, FormatLarge, &bytes, &count, (CounterItem*)_scratch);
        }

        if (status != 0)
            return false;
        if (count == 0 || _scratch is null)
            return true;

        var items = (CounterItem*)_scratch;
        for (var i = 0; i < count; i++)
        {
            // PDH_CSTATUS_VALID_DATA (0) or PDH_CSTATUS_NEW_DATA (1).
            if (items[i].Status > 1 || items[i].Name is null)
                continue;
            var nameSpan = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(items[i].Name);
            if (Luid(nameSpan) is not { } luid)
                continue;
            usage.TryGetValue(luid, out var seen);
            var value = Math.Max(items[i].Value, 0);
            usage[luid] = shared ? (seen.Dedicated, seen.Shared + value) : (seen.Dedicated + value, seen.Shared);
        }

        return true;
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
