using System.Buffers.Binary;
using System.IO;

namespace HandPegShaderBuild;

/// <summary>
/// Inspects DXBC/DXIL container headers for the SFI0 (shader feature info) part.
/// ShaderFeatureInfo_NativeLowPrecision (0x40000) marks native 16-bit shader operations, which a device without
/// D3D12_FEATURE_DATA_D3D12_OPTIONS4.Native16BitShaderOpsSupported refuses and therefore needs an FP32 fallback blob.
/// </summary>
public static class DxilContainer
{
    /// <summary>D3D12 SHADER_FEATURE_NATIVE_16BIT_OPS (ShaderFeatureInfo_NativeLowPrecision) flag in SFI0.</summary>
    public const ulong NativeLowPrecisionFlag = 0x40000UL;

    /// <summary>Returns true when the DXIL file on disk declares native 16-bit shader ops in its SFI0 chunk.</summary>
    public static bool UsesNative16BitOps(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return UsesNative16BitOps(File.ReadAllBytes(filePath));
    }

    /// <summary>Returns true when <paramref name="bytes"/> is a DXBC/DXIL container whose SFI0 part sets <see cref="NativeLowPrecisionFlag"/>.</summary>
    public static bool UsesNative16BitOps(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 32 || bytes[0] != (byte)'D' || bytes[1] != (byte)'X' || bytes[2] != (byte)'B' || bytes[3] != (byte)'C')
            return false;

        var parts = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(28, 4));
        if (parts <= 0)
            return false;

        for (var i = 0; i < parts && 32 + 4 * i + 4 <= bytes.Length; i++)
        {
            var at = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(32 + 4 * i, 4));
            if (at < 0 || at > bytes.Length - 16)
                break;

            if (bytes[at] == (byte)'S' && bytes[at + 1] == (byte)'F' && bytes[at + 2] == (byte)'I' && bytes[at + 3] == (byte)'0')
                return (BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(at + 8, 8)) & NativeLowPrecisionFlag) != 0;
        }

        return false;
    }
}
