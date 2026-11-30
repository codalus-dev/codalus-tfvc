using System.Text;
using Codalus.Plugins;

namespace Codalus.Tfvc.Tf;

/// <summary>tf failed: <see cref="Exception.Message"/> says why, in a line; <see cref="Details"/> is all it wrote.</summary>
internal sealed class TfException(string message, string details) : Exception(message)
{
    public string Details { get; } = details;
}

/// <summary>
/// The operations of the daily loop, each one tf process (one at a time: tf locks a local workspace while it works). Every
/// command line and what tf wrote goes to the TFVC output channel. tf runs with no input and, where it has one, with
/// <c>-noprompt</c>, so it never waits for a dialog or an answer; it signs in with the credentials it keeps itself.
/// </summary>
internal sealed class TfClient(TfTool tool, IProcessRunner runner, IOutputChannel output)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TfTool Tool => tool;

    /// <summary>The workspace <paramref name="folder"/> is in, or null when it's in none (or tf can't tell).</summary>
    public async Task<TfWorkspaceInfo?> GetWorkspaceAsync(string folder, CancellationToken cancellationToken)
    {
        var result = await RunAsync(folder, cancellationToken, "workfold", folder).ConfigureAwait(false);
        return result.ExitCode == 0 ? TfOutput.ParseWorkfold(result.Output) : null;
    }

    /// <summary>The pending and detected changes under <paramref name="root"/>.</summary>
    public async Task<TfStatus> GetStatusAsync(string root, CancellationToken cancellationToken)
    {
        var result = tool.Flavor == TfFlavor.Exe
            ? await RunAsync(root, cancellationToken, "status", root, "-recursive", "-format:detailed").ConfigureAwait(false)
            : await RunAsync(root, cancellationToken, "status", root, "-recursive", "-format:xml").ConfigureAwait(false);

        // 1 is tf's partial success: "There are no pending changes" among others.
        if (result.ExitCode is not (0 or 1))
        {
            throw Failure("tf status", result);
        }

        try
        {
            return tool.Flavor == TfFlavor.Exe ? TfOutput.ParseDetailed(result.Output) : TfOutput.ParseXml(result.Output);
        }
        catch (FormatException ex)
        {
            throw new TfException(ex.Message, result.Output);
        }
    }

    /// <summary>Checks in every pending change under <paramref name="root"/>; returns tf's last line ("Changeset #12 checked in.").</summary>
    public async Task<string> CheckInAsync(string root, string comment, CancellationToken cancellationToken)
    {
        // The comment goes through a file (@file): it may span lines, and no quoting survives every system's command line.
        var commentFile = Path.Combine(Path.GetTempPath(), "codalus-tfvc-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            List<string> args = ["checkin", "-recursive", "-noprompt"];
            if (!string.IsNullOrWhiteSpace(comment))
            {
                await File.WriteAllTextAsync(commentFile, comment.Trim(), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                args.Add("-comment:@" + commentFile);
            }

            args.Add(root);
            var result = await RunAsync(root, cancellationToken, [.. args]).ConfigureAwait(false);
            return result.ExitCode == 0 ? LastLine(result.Output) : throw Failure("Check In", result);
        }
        finally
        {
            File.Delete(commentFile);
        }
    }

    /// <summary>Gets the latest version of everything under <paramref name="root"/>; returns tf's last line.</summary>
    /// <exception cref="TfException">tf failed, or got only part (conflicts: 1).</exception>
    public async Task<string> GetLatestAsync(string root, CancellationToken cancellationToken)
    {
        var result = await RunAsync(root, cancellationToken, "get", root, "-recursive", "-noprompt").ConfigureAwait(false);
        return result.ExitCode == 0 ? LastLine(result.Output) : throw Failure("Get Latest", result);
    }

    public async Task CheckOutAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken) =>
        Expect("Check Out", await RunAsync(Folder(paths), cancellationToken, ["checkout", .. paths]).ConfigureAwait(false));

    public async Task UndoAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken) =>
        Expect("Undo", await RunAsync(Folder(paths), cancellationToken, ["undo", "-noprompt", .. paths]).ConfigureAwait(false));

    public async Task AddAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken) =>
        Expect("Add", await RunAsync(Folder(paths), cancellationToken, ["add", .. paths]).ConfigureAwait(false));

    public async Task DeleteAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken) =>
        Expect("Delete", await RunAsync(Folder(paths), cancellationToken, ["delete", .. paths]).ConfigureAwait(false));

    /// <summary>The file's history, as tf's brief table (the 25 newest changesets).</summary>
    public async Task<string> GetHistoryAsync(string path, CancellationToken cancellationToken)
    {
        var result = await RunAsync(Folder([path]), cancellationToken, "history", path, "-noprompt", "-format:brief", "-stopafter:25").ConfigureAwait(false);
        return result.ExitCode == 0 ? result.Output : throw Failure("History", result);
    }

    /// <summary>The workspace version of the file (what it was when last got or checked in).</summary>
    public async Task<string> GetWorkspaceVersionAsync(string path, CancellationToken cancellationToken)
    {
        if (tool.Flavor == TfFlavor.Clc)
        {
            var printed = await RunAsync(Folder([path]), cancellationToken, "print", "-version:W", path).ConfigureAwait(false);
            return printed.ExitCode == 0 ? printed.Output : throw Failure("Compare", printed);
        }

        // tf.exe's view writes the file with /output; it would open an editor otherwise.
        var copy = Path.Combine(Path.GetTempPath(), "codalus-tfvc-" + Guid.NewGuid().ToString("N") + Path.GetExtension(path));
        try
        {
            var result = await RunAsync(Folder([path]), cancellationToken, "view", path, "-version:W", "-noprompt", "-output:" + copy).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw Failure("Compare", result);
            }

            using var reader = new StreamReader(copy, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(copy);
        }
    }

    private async Task<ProcessResult> RunAsync(string? workingDirectory, CancellationToken cancellationToken, params string[] args)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            output.AppendLine("> tf " + string.Join(' ', args.Select(a => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a)));
            var environment = new Dictionary<string, string>
            {
                ["VSLANG"] = "1033", // tf.exe in English, whatever the classic IDE's language: the detailed format's labels are read
            };
            ProcessResult result;
            try
            {
                result = await runner.RunAsync(new ProcessRequest(tool.Path, args, Directory.Exists(workingDirectory) ? workingDirectory : null, tool.OutputEncoding, environment), cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException ex)
            {
                output.AppendLine(ex.Message);
                throw new TfException(ex.Message, ex.Message);
            }

            if (result.Output.Length > 0)
            {
                output.AppendLine(result.Output.TrimEnd());
            }

            if (result.Error.Length > 0)
            {
                output.AppendLine(result.Error.TrimEnd());
            }

            if (result.ExitCode != 0)
            {
                output.AppendLine($"(exit code {result.ExitCode})");
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void Expect(string operation, ProcessResult result)
    {
        if (result.ExitCode != 0)
        {
            throw Failure(operation, result);
        }
    }

    /// <summary>A failure, with what to do for the ones a user can fix: the license, signing in.</summary>
    private static TfException Failure(string operation, ProcessResult result)
    {
        var all = result.Error + "\n" + result.Output;
        var message =
            all.Contains("End User License Agreement", StringComparison.OrdinalIgnoreCase) || all.Contains("tf eula", StringComparison.OrdinalIgnoreCase)
                ? "Team Explorer Everywhere's license isn't accepted yet: run \"tf eula -accept\" once in a terminal."
            : all.Contains("TF30063", StringComparison.Ordinal) || all.Contains("TF400813", StringComparison.Ordinal) || all.Contains("not authorized", StringComparison.OrdinalIgnoreCase)
                ? "tf isn't signed in to the server. Sign in with tf once in a terminal (see the TFVC plugin's README), then try again."
            : TfOutput.FirstLine(result.Error, result.Output) is { Length: > 0 } line ? line
            : $"tf exited with code {result.ExitCode}.";
        return new TfException($"{operation} failed: {message}", all.Trim());
    }

    private static string LastLine(string text) =>
        text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? string.Empty;

    private static string? Folder(IReadOnlyList<string> paths) => paths.Count > 0 ? Path.GetDirectoryName(paths[0]) : null;
}
