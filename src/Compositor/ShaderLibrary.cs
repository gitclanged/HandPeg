using System.IO;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor;

/// <summary>
/// The compositor's shaders (Pass 6.0A3 contract: DXIL only). Shader Model 6.x blobs compiled at build time by DXC and embedded
/// (HandPegApp.csproj CompileHlsl: HandPegApp.Dxil.&lt;entry&gt;.dxil, plus &lt;entry&gt;.fp32.dxil where an entry uses native 16-bit types), one per
/// VS*/PS*/CS* entry point, read in place from the mapped assembly image: no copy, no private bytes, no runtime compiler. A pass builds its
/// pipeline state from <see cref="Bytecode"/> through the device's pipeline library (Dx12PipelineCache, under the standard root signature);
/// the variant follows the device (native 16-bit operations, else FP32). DXR libraries (Lib*) go through the DXR lane's state objects.
/// One thread (the worker's drawing thread) uses a library.
/// </summary>
internal sealed partial class ShaderLibrary : IDisposable
{
    private const string Prefix = "HandPegApp.Dxil.", Suffix = ".dxil", Fp32Suffix = ".fp32.dxil";

    // The build's stage entries, scanned once per process.
    private static readonly Lazy<string[]> Embedded = new(Scan);

    private readonly HashSet<string> _entries;
    private readonly Dictionary<string, ShaderBytecode> _bytecode = new(StringComparer.Ordinal);

    // Shader objects of a device that binds compiled objects instead of pipeline states (only the retiring D3D11 backend's hook fills it).
    private Dictionary<string, nint>? _objects;

    public ShaderLibrary(GpuDevice gpu)
    {
        Native16Bit = gpu.D3D12?.Capabilities.Native16BitShaderOps ?? false;
        _entries = new HashSet<string>(Embedded.Value, StringComparer.Ordinal);
        LoadLegacy(gpu, ref _objects);
    }

    /// <summary>The device runs native 16-bit shader operations: entries written with half get their 16-bit blob, else their FP32 one.</summary>
    public bool Native16Bit { get; }

    /// <summary>Number of entry points the device can use.</summary>
    public int Count => _objects?.Count ?? _entries.Count;

    /// <summary>The VS*, PS* and CS* entry points this build embeds as DXIL.</summary>
    public IReadOnlyCollection<string> Entries => _entries;

    /// <summary>True when the build has entry point <paramref name="entry"/> for the device in use (an HLSL0007-checked literal names it).</summary>
    public bool Has(string entry) => _objects?.ContainsKey(entry) ?? _entries.Contains(entry);

    /// <summary>
    /// The DXIL of entry point <paramref name="entry"/> for this device (its 16-bit or FP32 variant), valid for the process; throws when the
    /// build lacks it (a build fault, never a data error).
    /// </summary>
    public ShaderBytecode Bytecode(string entry)
    {
        if (_bytecode.TryGetValue(entry, out var code))
            return code;
        if (!_entries.Contains(entry))
            throw new InvalidDataException($"The shader {entry} is not in this build.");
        code = DxilLibrary.Get(entry, Native16Bit);
        _bytecode[entry] = code;
        return code;
    }

    /// <summary>
    /// The compiled shader object of <paramref name="entry"/> on a device that binds objects (the retiring D3D11 backend); a Direct3D 12
    /// device binds <see cref="Bytecode"/> into pipeline states instead, so this throws there.
    /// </summary>
    public nint this[string entry] => _objects is null
        ? throw new InvalidOperationException($"A Direct3D 12 device binds the DXIL of {entry} into a pipeline state (ShaderLibrary.Bytecode).")
        : _objects.TryGetValue(entry, out var shader) ? shader : throw new InvalidDataException($"The shader {entry} is not in this build.");

    /// <summary>VS*, PS* or CS*: an entry point the build compiles one blob for.</summary>
    public static bool IsStageEntry(string entry) =>
        entry.Length > 2 && (entry.StartsWith("VS", StringComparison.Ordinal) || entry.StartsWith("PS", StringComparison.Ordinal) || entry.StartsWith("CS", StringComparison.Ordinal));

    private static string[] Scan()
    {
        var entries = new List<string>();
        foreach (var name in typeof(ShaderLibrary).Assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !name.EndsWith(Suffix, StringComparison.Ordinal) || name.EndsWith(Fp32Suffix, StringComparison.Ordinal))
                continue;
            var entry = name[Prefix.Length..^Suffix.Length];
            if (IsStageEntry(entry))
                entries.Add(entry);
        }

        return [.. entries];
    }

    public void Dispose()
    {
        if (_objects is not null)
        {
            foreach (var key in _objects.Keys.ToList())
            {
                var shader = _objects[key];
                Com.Release(ref shader);
            }

            _objects.Clear();
        }

        _bytecode.Clear();
    }

    // The retiring D3D11 backend (src\Compositor\Native\D3D11.cs) makes its SM 5.0 objects here; bodiless once that file is deleted.
    partial void LoadLegacy(GpuDevice gpu, ref Dictionary<string, nint>? objects);
}
