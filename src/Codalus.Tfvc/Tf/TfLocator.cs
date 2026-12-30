using System.Text;

namespace Codalus.Tfvc.Tf;

/// <summary>Which tf it is: their options mostly agree, their output formats don't.</summary>
internal enum TfFlavor
{
    /// <summary>The classic IDE's tf.exe (Windows): <c>status</c> prints the detailed text format.</summary>
    Exe,

    /// <summary>Team Explorer Everywhere's command-line client (any system, on Java): <c>status</c> prints XML.</summary>
    Clc,
}

/// <summary>The tf to run.</summary>
/// <param name="Path">The program.</param>
/// <param name="Flavor">Which one it is.</param>
internal sealed record TfTool(string Path, TfFlavor Flavor)
{
    /// <summary>tf.exe is the classic IDE's; any other name (tf, tf.cmd) is Team Explorer Everywhere's.</summary>
    public static TfTool At(string path) =>
        new(path, string.Equals(path[(path.LastIndexOfAny(['/', '\\']) + 1)..], "tf.exe", StringComparison.OrdinalIgnoreCase) ? TfFlavor.Exe : TfFlavor.Clc);

    /// <summary>
    /// How its output is decoded. On Windows both write redirected output in the system's ANSI code page (tf.exe's Greek
    /// dates came in windows-1253), which code page 0 stands for; it can't be asked of the culture, as the IDE runs plugins
    /// in globalization-invariant mode, where every culture's is the invariant one's. Elsewhere it's UTF-8.
    /// </summary>
    public static Encoding OutputEncoding
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            }

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(0);
        }
    }
}

/// <summary>
/// Finds the user's tf: the <c>tfvc.location</c> setting, then PATH, then (on Windows) the newest installation of the
/// classic IDE that has Team Explorer, through vswhere.
/// </summary>
internal sealed class TfLocator(IProcessRunner runner, bool windows, Func<string, bool> fileExists, Func<string, string?> environment)
{
    /// <summary>Where Team Explorer puts tf.exe in an installation of the classic IDE.</summary>
    internal const string TeamExplorerTf = @"Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\TF.exe";

    public static TfLocator ForThisMachine(IProcessRunner runner) =>
        new(runner, OperatingSystem.IsWindows(), File.Exists, Environment.GetEnvironmentVariable);

    /// <summary>The tf to use, or null when there is none.</summary>
    /// <param name="configured">The <c>tfvc.location</c> setting; when set, only it is tried.</param>
    /// <param name="cancellationToken">Stops looking.</param>
    public async Task<TfTool?> FindAsync(string? configured, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var path = Environment.ExpandEnvironmentVariables(configured.Trim());
            return fileExists(path) ? TfTool.At(path) : null;
        }

        string[] names = windows ? ["tf.exe", "tf.cmd", "tf.bat"] : ["tf"];
        var separator = windows ? ';' : ':';
        foreach (var folder in (environment("PATH") ?? string.Empty).Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(folder.Trim('"'), name);
                if (fileExists(candidate))
                {
                    return TfTool.At(candidate);
                }
            }
        }

        return windows ? await FromInstallationsAsync(cancellationToken).ConfigureAwait(false) : null;
    }

    private async Task<TfTool?> FromInstallationsAsync(CancellationToken cancellationToken)
    {
        var programFiles = environment("ProgramFiles(x86)") ?? environment("ProgramFiles");
        if (programFiles is null)
        {
            return null;
        }

        var vswhere = Path.Combine(programFiles, "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!fileExists(vswhere))
        {
            return null;
        }

        // The classic IDE's own installations first (vswhere's default products), the newest first; then any other product
        // that brings tf.exe, such as the build tools or SQL Server Management Studio, whose Team Explorer may be older.
        foreach (string[] products in (string[][])[[], ["-products", "*"]])
        {
            try
            {
                var result = await runner.RunAsync(
                    new ProcessRequest(vswhere, ["-sort", "-prerelease", .. products, "-find", TeamExplorerTf, "-utf8"], null, new UTF8Encoding(false)),
                    cancellationToken).ConfigureAwait(false);
                var found = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(fileExists);
                if (result.ExitCode == 0 && found is not null)
                {
                    return TfTool.At(found);
                }
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        }

        return null;
    }
}
