using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Codalus.Tfvc.Tf;

/// <summary>A program to run once: tf, or vswhere to find it.</summary>
/// <param name="FileName">The program.</param>
/// <param name="Arguments">Its arguments, one each (quoted for the system as needed).</param>
/// <param name="WorkingDirectory">Where it runs; null for the plugin host's folder.</param>
/// <param name="Encoding">How its output is decoded.</param>
/// <param name="Environment">Variables to set for it.</param>
internal sealed record ProcessRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory,
    Encoding Encoding,
    IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>How a program ended, and what it wrote.</summary>
internal sealed record ProcessResult(int ExitCode, string Output, string Error);

/// <summary>Runs programs: the real one starts processes; tests answer with recorded output.</summary>
internal interface IProcessRunner
{
    /// <summary>Runs the program to its end. Cancelling ends it, and the processes it started.</summary>
    /// <exception cref="FileNotFoundException">The program couldn't be started.</exception>
    Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken);
}

/// <summary>One process per operation, with no input: a tf that asks for anything (credentials, the license) fails at once.</summary>
internal sealed class ProcessRunner : IProcessRunner
{
    public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(request.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = request.Encoding,
            StandardErrorEncoding = request.Encoding,
            WorkingDirectory = request.WorkingDirectory ?? string.Empty,
        };
        foreach (var argument in request.Arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in request.Environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new FileNotFoundException($"Couldn't start {request.FileName}: {ex.Message}", request.FileName, ex);
        }

        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            EndTree(process);
            throw;
        }

        return new ProcessResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    /// <summary>
    /// Ends the process and the ones it started (Team Explorer Everywhere's tf is a script that starts Java). On macOS,
    /// .NET's own tree walk reads every process's task information and can block for minutes, so outside Windows the
    /// children are ended with pkill.
    /// </summary>
    private static void EndTree(Process process)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                process.Kill(entireProcessTree: true);
                return;
            }

            using (var pkill = Process.Start(new ProcessStartInfo("pkill", ["-KILL", "-P", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]) { UseShellExecute = false }))
            {
                pkill?.WaitForExit(5000);
            }

            process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // It ended on its own.
        }
    }
}
