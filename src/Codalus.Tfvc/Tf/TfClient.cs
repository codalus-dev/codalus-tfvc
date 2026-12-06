using System.Text;
using Codalus.Plugins;

namespace Codalus.Tfvc.Tf;

/// <summary>tf failed: <see cref="Exception.Message"/> says why, in a line; <see cref="Details"/> is all it wrote.</summary>
internal sealed class TfException(string message, string details, bool signIn = false) : Exception(message)
{
    public string Details { get; } = details;

    /// <summary>tf isn't signed in to the server (TF30063, TF400813): signing in with tf fixes it.</summary>
    public bool SignIn { get; } = signIn;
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

    /// <summary>The user's workspaces on <paramref name="collection"/> on this computer, by name.</summary>
    public async Task<IReadOnlyList<string>> GetWorkspacesAsync(string collection, CancellationToken cancellationToken)
    {
        var result = await RunAsync(null, cancellationToken, "workspaces", "-collection:" + collection, "-format:brief").ConfigureAwait(false);
        // 1: none on this computer ("No workspace matching * found").
        return result.ExitCode == 0 || (result.ExitCode == 1 && !NeedsSignIn(result))
            ? TfOutput.ParseWorkspaces(result.Output)
            : throw Failure("Connect", result);
    }

    /// <summary>
    /// The user's workspaces on <paramref name="collection"/>: on this computer, or on every computer
    /// (<paramref name="everywhere"/>, the classic IDE's "Show remote workspaces").
    /// </summary>
    public async Task<IReadOnlyList<TfWorkspaceRow>> GetWorkspaceRowsAsync(string collection, bool everywhere, CancellationToken cancellationToken)
    {
        string[] arguments = everywhere
            ? ["workspaces", "-collection:" + collection, "-computer:*", "-format:brief"]
            : ["workspaces", "-collection:" + collection, "-format:brief"];
        var result = await RunAsync(null, cancellationToken, arguments).ConfigureAwait(false);
        return result.ExitCode == 0 || (result.ExitCode == 1 && !NeedsSignIn(result))
            ? TfOutput.ParseWorkspaceRows(result.Output)
            : throw Failure("Listing the workspaces", result);
    }

    /// <summary>A workspace's working folders, cloaked ones too.</summary>
    public async Task<IReadOnlyList<TfWorkingFolder>> GetWorkingFoldersAsync(string collection, string workspace, CancellationToken cancellationToken)
    {
        var result = await RunAsync(null, cancellationToken, "workfold", "-collection:" + collection, "-workspace:" + workspace).ConfigureAwait(false);
        return result.ExitCode == 0 ? TfOutput.ParseWorkingFolders(result.Output) : throw Failure("Reading the working folders", result);
    }

    /// <summary>Renames a workspace or changes its comment (null leaves each as it is).</summary>
    public async Task EditWorkspaceAsync(string collection, string workspace, string? newName, string? comment, CancellationToken cancellationToken)
    {
        List<string> arguments = ["workspace", "-noprompt", "-collection:" + collection];
        if (newName is not null)
        {
            arguments.Add("-newname:" + newName);
        }

        if (comment is not null)
        {
            arguments.Add("-comment:" + comment);
        }

        arguments.Add(workspace);
        Expect("Editing the workspace", await RunAsync(null, cancellationToken, [.. arguments]).ConfigureAwait(false));
    }

    /// <summary>Deletes a workspace: its pending changes are lost; its files stay on disk.</summary>
    public async Task DeleteWorkspaceAsync(string collection, string workspace, CancellationToken cancellationToken) =>
        Expect("Removing the workspace", await RunAsync(null, cancellationToken, "workspace", "-delete", "-noprompt", "-collection:" + collection, workspace).ConfigureAwait(false));

    /// <summary>Removes a working folder: an active one by its local folder, a cloaked one by its server folder.</summary>
    public async Task RemoveWorkingFolderAsync(string collection, string workspace, TfWorkingFolder folder, CancellationToken cancellationToken) =>
        Expect("Removing the working folder", folder.Cloaked
            ? await RunAsync(null, cancellationToken, "workfold", "-decloak", "-collection:" + collection, "-workspace:" + workspace, folder.ServerPath).ConfigureAwait(false)
            : await RunAsync(null, cancellationToken, Unmap(collection, workspace, folder.LocalPath)).ConfigureAwait(false));

    /// <summary>Adds a working folder: maps it, or cloaks it.</summary>
    public async Task AddWorkingFolderAsync(string collection, string workspace, TfWorkingFolder folder, CancellationToken cancellationToken)
    {
        if (folder.Cloaked)
        {
            Expect("Cloaking the folder", await RunAsync(null, cancellationToken, "workfold", "-cloak", "-collection:" + collection, "-workspace:" + workspace, folder.ServerPath).ConfigureAwait(false));
        }
        else
        {
            await MapAsync(collection, workspace, folder.ServerPath, folder.LocalPath, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A workspace's working folders.</summary>
    public async Task<TfWorkspaceInfo?> GetWorkspaceAsync(string collection, string workspace, CancellationToken cancellationToken)
    {
        var result = await RunAsync(null, cancellationToken, "workfold", "-collection:" + collection, "-workspace:" + workspace).ConfigureAwait(false);
        return result.ExitCode == 0 ? TfOutput.ParseWorkfold(result.Output) : throw Failure("Connect", result);
    }

    /// <summary>The folders in a server folder (<c>$/</c>: the team projects), by name.</summary>
    public async Task<IReadOnlyList<string>> GetFoldersAsync(string collection, string serverPath, CancellationToken cancellationToken)
    {
        var result = await RunAsync(null, cancellationToken, "dir", serverPath, "-folders", "-collection:" + collection).ConfigureAwait(false);
        return result.ExitCode == 0 ? TfOutput.ParseDir(result.Output) : throw Failure("Connect", result);
    }

    /// <summary>
    /// Creates a workspace on <paramref name="collection"/> for this computer, local or server, with no working folders.
    /// tf.exe maps <c>$/</c> to the folder it runs in when it creates a workspace: it runs in an empty folder of its own,
    /// and whatever tf mapped is unmapped, so a new workspace never claims the folder the IDE happened to run in (the
    /// user's home folder, which then stopped the next workspace from being created).
    /// </summary>
    public async Task CreateWorkspaceAsync(string collection, string workspace, bool local, CancellationToken cancellationToken, string? comment = null)
    {
        var empty = Directory.CreateTempSubdirectory("codalus-tfvc-new-").FullName;
        try
        {
            List<string> arguments = ["workspace", "-new", "-noprompt", "-collection:" + collection, "-location:" + (local ? "local" : "server")];
            if (!string.IsNullOrEmpty(comment))
            {
                arguments.Add("-comment:" + comment);
            }

            arguments.Add(workspace);
            Expect("Creating the workspace", await RunAsync(empty, cancellationToken, [.. arguments]).ConfigureAwait(false));
            var created = await GetWorkspaceAsync(collection, workspace, cancellationToken).ConfigureAwait(false);
            foreach (var mapping in created?.Mappings ?? [])
            {
                Expect("Creating the workspace", await RunAsync(null, cancellationToken, Unmap(collection, workspace, mapping.LocalPath)).ConfigureAwait(false));
            }
        }
        finally
        {
            try
            {
                Directory.Delete(empty, recursive: true);
            }
            catch (IOException)
            {
                // A local workspace's $tf folder that tf still holds: the system's temporary folder cleans it up.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Unmaps a local folder. tf.exe refuses <c>/collection</c> there ("The option collection is not allowed"): the
    /// workspace's name finds it among this computer's workspaces. Team Explorer Everywhere takes the collection.
    /// </summary>
    private string[] Unmap(string collection, string workspace, string localPath) =>
        tool.Flavor == TfFlavor.Exe
            ? ["workfold", "-unmap", "-workspace:" + workspace, localPath]
            : ["workfold", "-unmap", "-collection:" + collection, "-workspace:" + workspace, localPath];

    /// <summary>Maps <paramref name="serverPath"/> to <paramref name="localPath"/> in the workspace.</summary>
    public async Task MapAsync(string collection, string workspace, string serverPath, string localPath, CancellationToken cancellationToken) =>
        Expect("Mapping the folder", await RunAsync(null, cancellationToken, "workfold", "-map", "-collection:" + collection, "-workspace:" + workspace, serverPath, localPath).ConfigureAwait(false));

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
            var status = tool.Flavor == TfFlavor.Exe ? TfOutput.ParseDetailed(result.Output) : TfOutput.ParseXml(result.Output);
            return new TfStatus([.. status.Pending.Where(c => c.LocalPath.Length > 0)], [.. status.Detected.Where(c => c.LocalPath.Length > 0)]);
        }
        catch (FormatException ex)
        {
            throw new TfException(ex.Message, result.Output);
        }
    }

    /// <summary>
    /// Checks in every pending change under <paramref name="root"/>, or only <paramref name="paths"/>; returns tf's last line
    /// ("Changeset #12 checked in.").
    /// </summary>
    public async Task<string> CheckInAsync(string root, string comment, IReadOnlyList<string>? paths, CancellationToken cancellationToken)
    {
        // The comment goes through a file (@file): it may span lines, and no quoting survives every system's command line.
        var commentFile = Path.Combine(Path.GetTempPath(), "codalus-tfvc-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            List<string> args = paths is null ? ["checkin", "-recursive", "-noprompt"] : ["checkin", "-noprompt"];
            if (!string.IsNullOrWhiteSpace(comment))
            {
                await File.WriteAllTextAsync(commentFile, comment.Trim(), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                args.Add("-comment:@" + commentFile);
            }

            if (paths is null)
            {
                args.Add(root);
            }
            else
            {
                args.AddRange(paths);
            }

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

    /// <summary>Checks the files out; <paramref name="lockType"/> <c>none</c>, <c>checkin</c> or <c>checkout</c> sets a lock, null keeps any.</summary>
    public async Task CheckOutAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken, string? lockType = null) =>
        Expect("Check Out", await RunAsync(Folder(paths), cancellationToken, ["checkout", .. lockType is null ? Array.Empty<string>() : ["-lock:" + lockType], .. paths]).ConfigureAwait(false));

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

    /// <summary>
    /// Shelves the pending changes under <paramref name="root"/>, or only <paramref name="paths"/>, as
    /// <paramref name="name"/> with the comment; <paramref name="preserve"/> false undoes them after (<c>-move</c>).
    /// </summary>
    public async Task<string> ShelveAsync(string root, string name, string comment, IReadOnlyList<string>? paths, bool preserve, CancellationToken cancellationToken)
    {
        var commentFile = Path.Combine(Path.GetTempPath(), "codalus-tfvc-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            List<string> args = ["shelve", "-noprompt"];
            if (!preserve)
            {
                args.Add("-move");
            }

            if (!string.IsNullOrWhiteSpace(comment))
            {
                await File.WriteAllTextAsync(commentFile, comment.Trim(), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                args.Add("-comment:@" + commentFile);
            }

            if (paths is null)
            {
                args.AddRange(["-recursive", name, root]);
            }
            else
            {
                args.Add(name);
                args.AddRange(paths);
            }

            var result = await RunAsync(root, cancellationToken, [.. args]).ConfigureAwait(false);
            return result.ExitCode == 0 ? LastLine(result.Output) : throw Failure("Shelve", result);
        }
        finally
        {
            File.Delete(commentFile);
        }
    }

    /// <summary>The shelvesets of <paramref name="owner"/> (null: the user; <c>*</c>: everyone's) on the workspace's collection.</summary>
    public async Task<IReadOnlyList<TfShelveset>> GetShelvesetsAsync(string root, string? owner, CancellationToken cancellationToken)
    {
        List<string> args = ["shelvesets", "-format:brief"];
        if (!string.IsNullOrWhiteSpace(owner))
        {
            args.Add("-owner:" + owner.Trim());
        }

        var result = await RunAsync(root, cancellationToken, [.. args]).ConfigureAwait(false);
        return result.ExitCode == 0 || (result.ExitCode == 1 && !NeedsSignIn(result))
            ? TfOutput.ParseShelvesets(result.Output)
            : throw Failure("Find Shelvesets", result);
    }

    /// <summary>A shelveset's changes, with their server paths and the changesets they're based on.</summary>
    public async Task<IReadOnlyList<TfChange>> GetShelvedChangesAsync(string root, TfShelveset shelveset, CancellationToken cancellationToken)
    {
        var result = await RunAsync(root, cancellationToken, "status", "-shelveset:" + shelveset.Spec, "-recursive", tool.Flavor == TfFlavor.Exe ? "-format:detailed" : "-format:xml").ConfigureAwait(false);
        if (result.ExitCode is not (0 or 1))
        {
            throw Failure("Shelveset", result);
        }

        try
        {
            return (tool.Flavor == TfFlavor.Exe ? TfOutput.ParseDetailed(result.Output) : TfOutput.ParseXml(result.Output)).Pending;
        }
        catch (FormatException ex)
        {
            throw new TfException(ex.Message, result.Output);
        }
    }

    public async Task UnshelveAsync(string root, TfShelveset shelveset, CancellationToken cancellationToken) =>
        Expect("Unshelve", await RunAsync(root, cancellationToken, "unshelve", "-noprompt", shelveset.Spec).ConfigureAwait(false));

    public async Task DeleteShelvesetAsync(string root, TfShelveset shelveset, CancellationToken cancellationToken) =>
        Expect("Delete Shelveset", await RunAsync(root, cancellationToken, "shelve", "-delete", "-noprompt", shelveset.Spec).ConfigureAwait(false));

    /// <summary>A shelved file's text, by its server path.</summary>
    public Task<string> GetShelvedTextAsync(string root, TfShelveset shelveset, string serverPath, CancellationToken cancellationToken) =>
        ReadItemAsync(root, serverPath, "-shelveset:" + shelveset.Spec, "Compare", cancellationToken);

    /// <summary>A file's text at a changeset, by its server path.</summary>
    public Task<string> GetVersionTextAsync(string root, string serverPath, int changeset, CancellationToken cancellationToken) =>
        ReadItemAsync(root, serverPath, "-version:C" + changeset.ToString(System.Globalization.CultureInfo.InvariantCulture), "Compare", cancellationToken);

    /// <summary>An item's text as tf has it: tf.exe's <c>view</c> writes it to a file, Team Explorer Everywhere's <c>print</c> to its output.</summary>
    private async Task<string> ReadItemAsync(string root, string item, string which, string operation, CancellationToken cancellationToken)
    {
        if (tool.Flavor == TfFlavor.Clc)
        {
            var printed = await RunAsync(root, cancellationToken, "print", which, item).ConfigureAwait(false);
            return printed.ExitCode == 0 ? printed.Output : throw Failure(operation, printed);
        }

        var copy = Path.Combine(Path.GetTempPath(), "codalus-tfvc-" + Guid.NewGuid().ToString("N") + Path.GetExtension(item));
        try
        {
            var result = await RunAsync(root, cancellationToken, "view", which, "-noprompt", "-output:" + copy, item).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw Failure(operation, result);
            }

            using var reader = new StreamReader(copy, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(copy);
        }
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
        var signIn = NeedsSignIn(result);
        var message =
            all.Contains("End User License Agreement", StringComparison.OrdinalIgnoreCase) || all.Contains("tf eula", StringComparison.OrdinalIgnoreCase)
                ? "Team Explorer Everywhere's license isn't accepted yet: run \"tf eula -accept\" once in a terminal."
            : signIn
                ? "tf isn't signed in to the server."
            : TfOutput.FirstLine(result.Error, result.Output) is { Length: > 0 } line ? line
            : $"tf exited with code {result.ExitCode}.";
        return new TfException($"{operation} failed: {message}", all.Trim(), signIn);
    }

    private static bool NeedsSignIn(ProcessResult result)
    {
        var all = result.Error + "\n" + result.Output;
        return all.Contains("TF30063", StringComparison.Ordinal) || all.Contains("TF400813", StringComparison.Ordinal) || all.Contains("not authorized", StringComparison.OrdinalIgnoreCase);
    }

    private static string LastLine(string text) =>
        text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? string.Empty;

    private static string? Folder(IReadOnlyList<string> paths) => paths.Count > 0 ? Path.GetDirectoryName(paths[0]) : null;
}
