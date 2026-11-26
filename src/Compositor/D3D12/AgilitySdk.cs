using System.IO;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Dx12;

/// <summary>Where a D3D12 device's runtime (D3D12Core.dll) comes from.</summary>
internal enum AgilitySdkMode
{
    /// <summary>Windows' own D3D12Core (no Agility SDK beside the program, or a Windows too old to load it).</summary>
    Windows = 0,

    /// <summary>
    /// The released HandPeg.exe (tools\PortableBootstrap) exports D3D12SDKVersion and D3D12SDKPath (".\D3D12\"): d3d12.dll loads the
    /// program's D3D12\D3D12Core.dll for every device of the process.
    /// </summary>
    Exports = 1,

    /// <summary>
    /// A build started through .NET's own apphost (no exports): an ID3D12DeviceFactory for the program's D3D12\ folder
    /// (ID3D12SDKConfiguration1::CreateDeviceFactory), so a development build runs the same runtime as a release.
    /// </summary>
    Factory = 2,
}

/// <summary>
/// The D3D12 Agility SDK the program ships (HandPegApp.csproj packages D3D12\D3D12Core.dll of Microsoft.Direct3D.D3D12; the version is
/// generated from tools\PortableBootstrap\AgilitySdk.props into <see cref="Version"/>), and how a device gets it.
/// </summary>
internal static unsafe partial class AgilitySdk
{
    /// <summary>The folder beside the program, relative as the bootstrap exports it.</summary>
    public const string RelativePath = ".\\D3D12\\";

    private static readonly Lock Gate = new();
    private static bool _resolved;
    private static AgilitySdkMode _mode;
    private static nint _factory;

    /// <summary>The program's D3D12 folder (absolute, with its trailing separator).</summary>
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "D3D12") + Path.DirectorySeparatorChar;

    /// <summary>True when the process's executable exports D3D12SDKVersion (the released HandPeg.exe).</summary>
    public static bool ExportedByProcess
    {
        get
        {
            var exe = HandPegApp.Native.Kernel32.GetModuleHandle(null);
            return exe != 0 && NativeLibrary.TryGetExport(exe, "D3D12SDKVersion", out var export) && export != 0 && *(uint*)export == Version;
        }
    }

    /// <summary>
    /// Decides once per process how devices get the program's runtime; the factory (when made) lives for the process. Never throws: anything
    /// unavailable falls back to Windows' runtime. HANDPEG_D3D12_SDK=windows forces Windows' own (a test of the fallback).
    /// </summary>
    public static (AgilitySdkMode Mode, nint DeviceFactory) Resolve()
    {
        lock (Gate)
        {
            if (_resolved)
                return (_mode, _factory);
            _resolved = true;
            if (string.Equals(Environment.GetEnvironmentVariable("HANDPEG_D3D12_SDK"), "windows", StringComparison.OrdinalIgnoreCase)
                || !File.Exists(Path.Combine(Folder, "D3D12Core.dll")))
            {
                return (_mode = AgilitySdkMode.Windows, 0);
            }

            if (ExportedByProcess)
                return (_mode = AgilitySdkMode.Exports, 0);

            nint configuration = 0;
            try
            {
                var classId = Clsid.D3D12SdkConfiguration;
                var id = Iid.D3D12SdkConfiguration1;
                if (D3D12.D3D12GetInterface(&classId, &id, &configuration) < 0 || configuration == 0)
                    return (_mode = AgilitySdkMode.Windows, 0);

                // The path's bytes must stay readable while the factory lives: a process-lifetime native copy.
                var path = System.Text.Encoding.UTF8.GetBytes(Folder + "\0");
                var native = (byte*)NativeMemory.Alloc((nuint)path.Length);
                path.CopyTo(new Span<byte>(native, path.Length));
                nint factory = 0;
                var factoryId = Iid.D3D12DeviceFactory;
                var hr = ((delegate* unmanaged<nint, uint, byte*, Guid*, nint*, int>)Com.Table(configuration)[ID3D12SDKConfiguration1Slot.CreateDeviceFactory])(
                    configuration, Version, native, &factoryId, &factory);
                GpuNativeBreadcrumbs.Mark("D3D12", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Agility SDK {Version} device factory 0x{hr:X8}"));
                if (hr < 0 || factory == 0)
                {
                    NativeMemory.Free(native);
                    return (_mode = AgilitySdkMode.Windows, 0);
                }

                _factory = factory;
                return (_mode = AgilitySdkMode.Factory, factory);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return (_mode = AgilitySdkMode.Windows, 0);
            }
            finally
            {
                Com.Release(ref configuration);
            }
        }
    }

    /// <summary>The SDK version <paramref name="device"/> runs (ID3D12DeviceConfiguration::GetDesc); 0 when the runtime cannot say.</summary>
    public static uint RunningVersion(nint device)
    {
        var configuration = Com.Query(device, Iid.D3D12DeviceConfiguration);
        if (configuration == 0)
            return 0;
        try
        {
            DeviceConfigurationDesc desc;
            ((delegate* unmanaged<nint, DeviceConfigurationDesc*, DeviceConfigurationDesc*>)Com.Table(configuration)[ID3D12DeviceConfigurationSlot.GetDesc])(configuration, &desc);
            return desc.SdkVersion;
        }
        finally
        {
            Com.Release(ref configuration);
        }
    }
}
