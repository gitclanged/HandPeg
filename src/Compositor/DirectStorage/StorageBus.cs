using System.IO;
using System.Runtime.InteropServices;

namespace HandPegApp.Compositor.Storage;

/// <summary>
/// The bus of the disk a folder lives on (IOCTL_STORAGE_QUERY_PROPERTY, StorageDeviceProperty): DirectStorage's direct NVMe path is
/// taken only from an NVMe volume; SATA, USB, network and RAM disks stream through the copy queue instead (DirectStorage over the Win32
/// file system buys nothing there and its staging buffer is VRAM-resident commit).
/// </summary>
internal static unsafe partial class StorageBus
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint ShareReadWrite = 0x1 | 0x2, OpenExisting = 3;
    private const uint BusTypeNvme = 0x11, BusTypeSata = 0x0B, BusTypeScm = 0x12;
    private static readonly nint Invalid = -1;

    /// <summary>True when <paramref name="folder"/>'s volume is on an NVMe (or SCM) disk; false when unknown or not.</summary>
    public static bool IsNvme(string folder) => BusOf(folder) is BusTypeNvme or BusTypeScm;

    /// <summary>A short name of the folder's bus for logs ("NVMe", "SATA", "bus 7", "unknown").</summary>
    public static string Describe(string folder) => BusOf(folder) switch
    {
        BusTypeNvme => "NVMe",
        BusTypeScm => "SCM",
        BusTypeSata => "SATA",
        0 => "unknown",
        var other => "bus " + other.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static uint BusOf(string folder)
    {
        string? root;
        try
        {
            root = Path.GetPathRoot(Path.GetFullPath(folder));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return 0;
        }

        // A drive letter only ("C:\"); UNC shares and mount points without a letter are not asked.
        if (root is not { Length: >= 2 } || root[1] != ':' || !char.IsAsciiLetter(root[0]))
            return 0;
        var device = CreateFile(@"\\.\" + root[..2], 0, ShareReadWrite, 0, OpenExisting, 0, 0);
        if (device == 0 || device == Invalid)
            return 0;
        try
        {
            // STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceProperty (0), QueryType = PropertyStandardQuery (0), AdditionalParameters }.
            var query = stackalloc uint[3];
            query[0] = query[1] = query[2] = 0;
            var descriptor = stackalloc byte[1024];

            // STORAGE_DEVICE_DESCRIPTOR: Version, Size (8 bytes), DeviceType, DeviceTypeModifier, RemovableMedia, CommandQueueing (4 bytes),
            // VendorIdOffset, ProductIdOffset, ProductRevisionOffset, SerialNumberOffset (offsets 12-27), then BusType at 28.
            return DeviceIoControl(device, IoctlStorageQueryProperty, query, 12, descriptor, 1024, out var returned, 0) && returned >= 32
                ? *(uint*)(descriptor + 28)
                : 0;
        }
        finally
        {
            HandPegApp.Native.Kernel32.CloseHandle(device);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(nint device, uint code, void* input, uint inputBytes, void* output, uint outputBytes, out uint returned, nint overlapped);
}
