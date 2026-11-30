namespace HandPegShaderBuild;

/// <summary>
/// CLI entry point invoked by HandPegApp.csproj shader build targets:
/// <c>compile-dxil</c>, <c>compile-hlsl</c>, and <c>check-names</c>.
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0)
            return Usage("missing command (expected compile-dxil, compile-hlsl, or check-names)");

        var command = args[0];
        var sources = new List<string>();
        var includes = new List<string>();
        string? outputDirectory = null;
        string? compiler = null;
        string? shaderDirectory = null;

        for (var i = 1; i < args.Length; i++)
        {
            var option = args[i];
            if (i + 1 >= args.Length)
                return Usage($"missing value for {option}");

            var value = args[++i];
            switch (option)
            {
                case "--source":
                    sources.Add(value);
                    break;
                case "--sources-file":
                    if (!File.Exists(value))
                        return Usage($"sources file not found: {value}");
                    foreach (var line in File.ReadAllLines(value))
                    {
                        var trimmed = line.Trim();
                        if (trimmed.Length > 0)
                            sources.Add(trimmed);
                    }

                    break;
                case "--output":
                    outputDirectory = value;
                    break;
                case "--compiler":
                    compiler = value;
                    break;
                case "--include":
                    foreach (var dir in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        includes.Add(dir);
                    break;
                case "--shader-dir":
                    shaderDirectory = value;
                    break;
                default:
                    return Usage($"unknown option: {option}");
            }
        }

        var log = new ShaderBuildLog();
        bool ok;
        switch (command)
        {
            case "compile-dxil":
                if (string.IsNullOrWhiteSpace(outputDirectory) || string.IsNullOrWhiteSpace(compiler))
                    return Usage("compile-dxil requires --output and --compiler");
                ok = DxilCompiler.Compile(sources, outputDirectory, compiler, includes, log);
                break;

            case "compile-hlsl":
                if (string.IsNullOrWhiteSpace(outputDirectory))
                    return Usage("compile-hlsl requires --output");
                ok = LegacyHlslCompiler.Compile(sources, outputDirectory, log);
                break;

            case "check-names":
                if (string.IsNullOrWhiteSpace(shaderDirectory))
                    return Usage("check-names requires --shader-dir");
                ok = ShaderNameChecker.Check(sources, shaderDirectory, log);
                break;

            default:
                return Usage($"unknown command: {command}");
        }

        foreach (var diagnostic in log.Diagnostics)
        {
            var formatted = diagnostic.FormatMsBuild();
            if (diagnostic.Severity == ShaderDiagnosticSeverity.Info)
                Console.Out.WriteLine(formatted);
            else
                Console.Error.WriteLine(formatted);
        }

        return ok ? 0 : 1;
    }

    private static int Usage(string reason)
    {
        Console.Error.WriteLine($"HandPeg.ShaderBuild: {reason}");
        return 2;
    }
}
