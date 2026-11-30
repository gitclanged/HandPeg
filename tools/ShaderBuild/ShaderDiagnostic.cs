using System.Collections.Concurrent;
using System.Globalization;

namespace HandPegShaderBuild;

/// <summary>Severity of a shader build diagnostic.</summary>
public enum ShaderDiagnosticSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>One diagnostic produced during shader compilation or name validation.</summary>
public sealed record ShaderDiagnostic(
    ShaderDiagnosticSeverity Severity,
    string Code,
    string? FilePath,
    int Line,
    int Column,
    string Message)
{
    /// <summary>Formats this diagnostic in MSBuild canonical form so Exec surfaces exact file, line, column, and error code.</summary>
    public string FormatMsBuild()
    {
        var singleLine = CollapseLines(Message);
        if (Severity == ShaderDiagnosticSeverity.Info)
            return singleLine;

        var level = Severity == ShaderDiagnosticSeverity.Error ? "error" : "warning";
        var origin = FormatOrigin(FilePath, Line, Column);
        return string.IsNullOrEmpty(origin)
            ? string.Create(CultureInfo.InvariantCulture, $"{level} {Code}: {singleLine}")
            : string.Create(CultureInfo.InvariantCulture, $"{origin}: {level} {Code}: {singleLine}");
    }

    private static string FormatOrigin(string? filePath, int line, int column)
    {
        if (string.IsNullOrEmpty(filePath))
            return "";
        if (line > 0 && column > 0)
            return string.Create(CultureInfo.InvariantCulture, $"{filePath}({line},{column})");
        if (line > 0)
            return string.Create(CultureInfo.InvariantCulture, $"{filePath}({line})");
        return filePath;
    }

    private static string CollapseLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        return text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
    }
}

/// <summary>Thread-safe diagnostic collector shared by the CLI and GoldenTests.</summary>
public sealed class ShaderBuildLog
{
    private readonly ConcurrentQueue<ShaderDiagnostic> _diagnostics = new();
    private int _errorCount;

    /// <summary>True if at least one error diagnostic has been logged.</summary>
    public bool HasErrors => Volatile.Read(ref _errorCount) > 0;

    /// <summary>All diagnostics recorded so far, in log order.</summary>
    public IReadOnlyList<ShaderDiagnostic> Diagnostics => _diagnostics.ToArray();

    /// <summary>Records an error diagnostic with an HLSL error code.</summary>
    public void LogError(string code, string? filePath, string message, int line = 0, int column = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentNullException.ThrowIfNull(message);
        Interlocked.Increment(ref _errorCount);
        _diagnostics.Enqueue(new ShaderDiagnostic(ShaderDiagnosticSeverity.Error, code, filePath, line, column, message));
    }

    /// <summary>Records an informational message.</summary>
    public void LogInfo(string message, string? filePath = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        _diagnostics.Enqueue(new ShaderDiagnostic(ShaderDiagnosticSeverity.Info, "", filePath, 0, 0, message));
    }
}
