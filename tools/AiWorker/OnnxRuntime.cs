using System.IO;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.AiBridge;

namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// ONNX Runtime, loaded at run time from deps\onnxruntime (AiModels.RuntimeFolder: an optional download on first use, never shipped and
/// never linked by HandPeg.exe). DirectML.dll from the same folder is loaded first so the DML provider binds that copy. <see cref="ApiBase"/>
/// is OrtGetApiBase's table, from which the model handlers take the OrtApi of their version. The providers a worker appends are by
/// ONNX Runtime's names (<see cref="ProviderName"/>): DirectML and QNN in 6.0B; a provider pack added later (CUDA) is one more entry.
/// </summary>
internal static unsafe class OnnxRuntime
{
    private static readonly Lock Gate = new();
    private static nint _apiBase;
    private static string _version = "";

    /// <summary>OrtApiBase* (GetApi, GetVersionString); 0 until <see cref="TryLoad"/> succeeded.</summary>
    public static nint ApiBase => Volatile.Read(ref _apiBase);

    /// <summary>The execution provider name ONNX Runtime appends for <paramref name="provider"/>; null for the CPU (built in) and unknown values.</summary>
    public static string? ProviderName(AiExecutionProvider provider) => provider switch
    {
        AiExecutionProvider.DirectML => "DML",
        AiExecutionProvider.Qnn => "QNN",
        _ => null,
    };

    /// <summary>Loads the runtime once; false with the reason when it is not downloaded or not usable.</summary>
    public static bool TryLoad(out string message)
    {
        lock (Gate)
        {
            if (_apiBase != 0)
            {
                message = "ONNX Runtime " + _version;
                return true;
            }

            var folder = AiModels.RuntimeFolder;
            var runtime = Path.Combine(folder, "onnxruntime.dll");
            if (!File.Exists(runtime))
            {
                message = "ONNX Runtime is not downloaded yet.";
                return false;
            }

            var directMl = Path.Combine(folder, "DirectML.dll");
            if (File.Exists(directMl))
                _ = NativeLibrary.TryLoad(directMl, out _);
            if (!NativeLibrary.TryLoad(runtime, out var library) || !NativeLibrary.TryGetExport(library, "OrtGetApiBase", out var getApiBase))
            {
                message = "ONNX Runtime in " + folder + " could not be loaded.";
                return false;
            }

            var apiBase = ((delegate* unmanaged<nint>)getApiBase)();
            if (apiBase == 0)
            {
                message = "ONNX Runtime returned no API.";
                return false;
            }

            _version = Marshal.PtrToStringUTF8(((delegate* unmanaged<nint>)((nint*)apiBase)[1])()) ?? "";
            Volatile.Write(ref _apiBase, apiBase);
            message = "ONNX Runtime " + _version;
            return true;
        }
    }
}
