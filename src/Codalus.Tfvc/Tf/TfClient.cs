using System.Text;
using Codalus.Plugins;

namespace Codalus.Tfvc.Tf;

/// <summary>tf failed: <see cref="Exception.Message"/> says why, in a line; <see cref="Details"/> is all it wrote.</summary>
internal sealed class TfException(string message, string details, bool signIn = false, TfStoppedCheckIn? stopped = null) : Exception(message)
{
    public string Details { get; } = details;

    /// <summary>tf isn't signed in to the server (TF30063, TF400813): signing in with tf fixes it.</summary>
    public bool SignIn { get; } = signIn;

    /// <summary>The policies and check-in notes that stopped a check-in, when they did.</summary>
    public TfStoppedCheckIn? Stopped { get; } = stopped;
}

/// <summary>
/// The operations of the daily loop, each one tf process. The ones that use the workspace run one at a time (tf locks a
/// local workspace while it works); reads of the server alone (folders, properties, history, shelvesets, workspaces) don't
/// wait for them, so browsing stays quick while a refresh runs. Every command line and what tf wrote goes to the TFVC
/// output channel, and what's running to <see cref="Activity"/>, for the windows' busy bars. tf runs with no input and,
/// where it has one, with <c>-noprompt</c>, so it never waits for a dialog or an answer; it signs in with the credentials
/// it keeps itself.
/// </summary>
internal sealed class TfClient(TfTool tool, IProcessRunner runner, IOutputChannel output, TfActivity? activity = null)
{
    /// <summary>The commands that write the workspace's files: what they change, the IDE reads again.</summary>
    private static readonly string[] s_rewriting = ["get", "undo", "shelve", "unshelve", "resolve", "merge", "rename", "checkin"];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _rewriting;
    private long _rewroteAt = long.MinValue;
    private int _workspaceVersion;

    /// <summary>How long after tf wrote files the IDE may still be reading them again.</summary>
    internal TimeSpan RewriteSettles { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Whether tf is writing the workspace's files (a get, an undo, a shelve that takes them out…), or has just done so.</summary>
    public bool IsRewritingFiles =>
        Volatile.Read(ref _rewriting) > 0
        || (Volatile.Read(ref _rewroteAt) is not long.MinValue and var at && TimeSpan.FromMilliseconds(Environment.TickCount64 - at) < RewriteSettles);

    /// <summary>Changes whenever the files the workspace has may have: <see cref="GetWorkspaceFilesAsync"/> answers otherwise then.</summary>
    public int WorkspaceVersion => Volatile.Read(ref _workspaceVersion);

    /// <summary>What the workspace has may have changed (Refresh: another tf may have got files).</summary>
    public void ForgetWorkspaceFiles() => Interlocked.Increment(ref _workspaceVersion);

    public TfTool Tool => tool;

    /// <summary>What tf is doing now.</summary>
    public TfActivity Activity { get; } = activity ?? new TfActivity();

    /// <summary>The workspace <paramref name="folder"/> is in, or null when it's in none (or tf can't tell).</summary>
    public async Task<TfWorkspaceInfo?> GetWorkspaceAsync(string folder, CancellationToken cancellationToken)
    {
        var result = await RunAsync(folder, cancellationToken, "workfold", folder).ConfigureAwait(false);
        return result.ExitCode == 0 ? TfOutput.ParseWorkfold(result.Output) : null;
    }

    /// <summary>The user's workspaces on <paramref name="collection"/> on this computer, by name.</summary>
    public async Task<IReadOnlyList<string>> GetWorkspacesAsync(string collection, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(null, cancellationToken, "workspaces", "-collection:" + collection, "-format:brief").ConfigureAwait(false);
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
        var result = await ReadAsync(null, cancellationToken, arguments).ConfigureAwait(false);
        return result.ExitCode == 0 || (result.ExitCode == 1 && !NeedsSignIn(result))
            ? TfOutput.ParseWorkspaceRows(result.Output)
            : throw Failure("Listing the workspaces", result);
    }

    /// <summary>
    /// Whether <paramref name="workspace"/> is a server workspace, whose files are read-only until they're checked out and
    /// whose new files tf doesn't look for. False when tf doesn't say.
    /// </summary>
    public async Task<bool> IsServerWorkspaceAsync(string collection, string workspace, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(null, cancellationToken, "workspaces", workspace, "-collection:" + collection, "-format:detailed", "-noprompt").ConfigureAwait(false);
        return result.ExitCode == 0 && TfOutput.IsServerWorkspace(result.Output);
    }

    /// <summary>
    /// The files under a local folder that the workspace has (<c>tf dir -version:W</c>), by server path; none when the
    /// folder isn't on the server.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetWorkspaceFilesAsync(string folder, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(folder, cancellationToken, "dir", folder, "-recursive", "-version:W").ConfigureAwait(false);
        return result.ExitCode == 0 ? [.. TfOutput.ParseDirItems(result.Output).Where(i => !i.IsFolder).Select(i => i.ServerPath)]
            : result.ExitCode == 1 && (result.Output + result.Error).Contains("No items match", StringComparison.OrdinalIgnoreCase) ? []
            : throw Failure("Looking for new files", result);
    }

    /// <summary>A workspace's working folders, cloaked ones too.</summary>
    public async Task<IReadOnlyList<TfWorkingFolder>> GetWorkingFoldersAsync(string collection, string workspace, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(null, cancellationToken, "workfold", "-collection:" + collection, "-workspace:" + workspace).ConfigureAwait(false);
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
        var result = await ReadAsync(null, cancellationToken, "workfold", "-collection:" + collection, "-workspace:" + workspace).ConfigureAwait(false);
        return result.ExitCode == 0 ? TfOutput.ParseWorkfold(result.Output) : throw Failure("Connect", result);
    }

    /// <summary>The folders in a server folder (<c>$/</c>: the team projects), by name.</summary>
    public async Task<IReadOnlyList<string>> GetFoldersAsync(string collection, string serverPath, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(null, cancellationToken, "dir", serverPath, "-folders", "-collection:" + collection).ConfigureAwait(false);
        return result.ExitCode == 0 ? TfOutput.ParseDir(result.Output) : throw Failure("Connect", result);
    }

    /// <summary>A server folder's folders and files (<c>tf dir</c>), one level.</summary>
    public async Task<IReadOnlyList<TfItem>> GetItemsAsync(string? collection, string serverPath, string? workingFolder, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(workingFolder, cancellationToken, ["dir", serverPath, .. Where(collection)]).ConfigureAwait(false);
        return result.ExitCode == 0 ? TfOutput.ParseDirItems(result.Output) : throw Failure("Reading " + serverPath, result);
    }

    /// <summary>
    /// The properties of a server folder's items, one level (<c>tf properties $/folder/*</c>), in a workspace: the
    /// changeset it has of each, and the latest one. <paramref name="workingFolder"/> is a folder of that workspace, where
    /// tf finds it.
    /// </summary>
    public async Task<IReadOnlyList<TfProperties>> GetPropertiesAsync(string? collection, string? workspace, IReadOnlyList<string> items, string? workingFolder, CancellationToken cancellationToken)
    {
        List<string> args = ["properties", .. Where(collection)];
        if (workspace is not null)
        {
            args.Add("-workspace:" + workspace);
        }

        args.AddRange(items);
        var result = await ReadAsync(workingFolder, cancellationToken, [.. args]).ConfigureAwait(false);
        // 1: some items had no properties (an empty folder's "*").
        return result.ExitCode == 0 || (result.ExitCode == 1 && !NeedsSignIn(result))
            ? TfOutput.ParseProperties(result.Output)
            : throw Failure("Reading properties", result);
    }

    /// <summary>Everyone's pending changes on <paramref name="items"/> (<c>tf status -user:*</c>): the explorer's Pending Change and User.</summary>
    public async Task<IReadOnlyList<TfChange>> GetEveryonesChangesAsync(string? collection, IReadOnlyList<string> items, string? workingFolder, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(workingFolder, cancellationToken, ["status", .. Where(collection), "-user:*", tool.Flavor == TfFlavor.Exe ? "-format:detailed" : "-format:xml", .. items]).ConfigureAwait(false);
        if (result.ExitCode is not (0 or 1))
        {
            throw Failure("Reading pending changes", result);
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

    /// <summary>
    /// Gets items (<c>tf get</c>): <paramref name="version"/> null for the latest, else a versionspec (<c>C123</c>,
    /// <c>D2026-12-01</c>, <c>LBuild1</c>, <c>W</c>); <paramref name="force"/> gets every file again, and
    /// <paramref name="overwrite"/> replaces writable files that aren't checked out. Returns tf's last line.
    /// </summary>
    public async Task<string> GetAsync(IReadOnlyList<string> items, string? version, bool recursive, bool force, bool overwrite, string? workingFolder, CancellationToken cancellationToken, bool autoResolve = true)
    {
        List<string> args = ["get", "-noprompt", .. NoAutoResolve(autoResolve)];
        if (version is not null)
        {
            args.Add("-version:" + version);
        }

        if (recursive)
        {
            args.Add("-recursive");
        }

        if (force)
        {
            args.Add("-force");
        }

        if (overwrite)
        {
            args.Add("-overwrite");
        }

        args.AddRange(items);
        var result = await RunAsync(workingFolder, cancellationToken, [.. args]).ConfigureAwait(false);
        return result.ExitCode == 0 ? LastLine(result.Output) : throw Failure("Get", result);
    }

    /// <summary>Renames or moves an item (<c>tf rename</c>): a pending rename.</summary>
    public async Task RenameAsync(string from, string to, string? workingFolder, CancellationToken cancellationToken) =>
        Expect("Rename", await RunAsync(workingFolder, cancellationToken, "rename", from, to).ConfigureAwait(false));

    /// <summary>Undoes the pending changes of items, folders' with what's in them.</summary>
    public async Task UndoAsync(IReadOnlyList<string> items, bool recursive, string? workingFolder, CancellationToken cancellationToken)
    {
        List<string> args = ["undo", "-noprompt"];
        if (recursive)
        {
            args.Add("-recursive");
        }

        args.AddRange(items);
        Expect("Undo", await RunAsync(workingFolder, cancellationToken, [.. args]).ConfigureAwait(false));
    }

    /// <summary>Pends deletes of items, by server or local path.</summary>
    public async Task DeleteAsync(IReadOnlyList<string> items, string? workingFolder, CancellationToken cancellationToken) =>
        Expect("Delete", await RunAsync(workingFolder, cancellationToken, ["delete", .. items]).ConfigureAwait(false));

    /// <summary>
    /// The newest changesets of an item (a folder: and of what's in it), with their dates and times and what each changed
    /// there. <paramref name="item"/> is a local path or a server one, which <paramref name="collection"/> is for.
    /// </summary>
    public async Task<IReadOnlyList<TfChangeset>> GetHistoryAsync(string? collection, string item, bool recursive, int count, string? workingFolder, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(workingFolder, cancellationToken,
            ["history", item, .. item.StartsWith('$') ? Where(collection) : [], .. recursive ? Recursive : [], "-noprompt", "-format:detailed", "-stopafter:" + count.ToString(System.Globalization.CultureInfo.InvariantCulture)]).ConfigureAwait(false);
        return result.ExitCode == 0 ? TfOutput.ParseChangesets(result.Output) : throw Failure("History", result);
    }

    /// <summary>A changeset with everything it changed (<c>tf changeset</c>).</summary>
    public async Task<TfChangeset?> GetChangesetAsync(string? collection, int number, string? workingFolder, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(workingFolder, cancellationToken, ["changeset", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "-noprompt", .. Where(collection)]).ConfigureAwait(false);
        return result.ExitCode == 0 ? (TfOutput.ParseChangesets(result.Output) is [var changeset, ..] ? changeset : null) : throw Failure("Changeset Details", result);
    }

    /// <summary>A file's text on the server: its latest version (<paramref name="version"/> <c>T</c>) or another versionspec.</summary>
    public Task<string> GetServerTextAsync(string? collection, string serverPath, string version, string? workingFolder, CancellationToken cancellationToken) =>
        ReadItemAsync(workingFolder, serverPath, "-version:" + version, "Reading " + serverPath, cancellationToken, collection);

    /// <summary>Pends adds of files and folders; <paramref name="recursive"/> adds what's in the folders too.</summary>
    public async Task AddAsync(IReadOnlyList<string> paths, bool recursive, CancellationToken cancellationToken) =>
        Expect("Add", await RunAsync(Folder(paths), cancellationToken, ["add", .. recursive ? Recursive : [], "-noprompt", .. paths]).ConfigureAwait(false));

    private static readonly string[] Recursive = ["-recursive"];

    /// <summary>The <c>-collection</c> option, when the collection is known (else tf finds it from the working folder).</summary>
    private static string[] Where(string? collection) => collection is null ? [] : ["-collection:" + collection];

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
    public Task<TfStatus> GetStatusAsync(string root, CancellationToken cancellationToken) => GetStatusAsync([root], cancellationToken);

    /// <summary>The pending and detected changes under each of <paramref name="roots"/>: a workspace's working folders.</summary>
    public async Task<TfStatus> GetStatusAsync(IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        var result = await RunAsync(roots[0], cancellationToken, ["status", .. roots, "-recursive", tool.Flavor == TfFlavor.Exe ? "-format:detailed" : "-format:xml"]).ConfigureAwait(false);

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
    public Task<string> CheckInAsync(string root, string comment, IReadOnlyList<string>? paths, CancellationToken cancellationToken) =>
        CheckInAsync([root], new TfCheckInDetails(comment), paths, cancellationToken);

    /// <summary>Checks in every pending change under each of <paramref name="roots"/>, or only <paramref name="paths"/>.</summary>
    /// <exception cref="TfException">tf failed; with <see cref="TfException.Stopped"/> when policies or notes stopped it.</exception>
    public async Task<string> CheckInAsync(IReadOnlyList<string> roots, TfCheckInDetails details, IReadOnlyList<string>? paths, CancellationToken cancellationToken)
    {
        var root = roots[0];
        // The texts go through files (@file): they may span lines, and no quoting survives every system's command line.
        List<string> files = [];
        try
        {
            List<string> args = paths is null ? ["checkin", "-recursive", "-noprompt"] : ["checkin", "-noprompt"];
            await AddAsync("-comment:@", details.Comment).ConfigureAwait(false);
            await AddAsync("-override:@", details.OverrideReason).ConfigureAwait(false);
            await AddAsync("-notes:@", string.Join(";\n", (details.Notes ?? new Dictionary<string, string>()).Where(n => !string.IsNullOrWhiteSpace(n.Value)).Select(n => $"{n.Key}={n.Value.Trim()}"))).ConfigureAwait(false);

            async Task AddAsync(string option, string? text)
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    return;
                }

                var file = Path.Combine(Path.GetTempPath(), "codalus-tfvc-" + Guid.NewGuid().ToString("N") + ".txt");
                files.Add(file);
                await File.WriteAllTextAsync(file, text.Trim(), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                args.Add(option + file);
            }

            if (paths is null)
            {
                args.AddRange(roots);
            }
            else
            {
                args.AddRange(paths);
            }

            var result = await RunAsync(root, cancellationToken, [.. args]).ConfigureAwait(false);
            var all = result.Output + "\n" + result.Error;
            if (TfStoppedCheckIn.CheckedIn(all) is { } changeset)
            {
                return changeset; // whatever the exit code: an overridden policy is still an error to tf
            }

            if (result.ExitCode == 0)
            {
                return LastLine(result.Output);
            }

            throw TfStoppedCheckIn.Parse(all) is { } stopped
                ? new TfException($"Check In was stopped: {(stopped.Policies.Count > 0 ? stopped.Policies[0] : $"the check-in note {stopped.Notes[0]} needs a value.")} See Pending Changes in Team Explorer.", all.Trim(), stopped: stopped)
                : Failure("Check In", result);
        }
        finally
        {
            foreach (var file in files)
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>Gets the latest version of everything under <paramref name="root"/>; returns tf's last line.</summary>
    /// <exception cref="TfException">tf failed, or got only part (conflicts: 1).</exception>
    public Task<string> GetLatestAsync(string root, CancellationToken cancellationToken) => GetLatestAsync([root], cancellationToken);

    /// <summary>
    /// Gets the latest version of everything under each of <paramref name="roots"/>; returns tf's last line.
    /// <paramref name="autoResolve"/> false leaves every conflict to the user (<see cref="NoAutoResolve"/>).
    /// </summary>
    public async Task<string> GetLatestAsync(IReadOnlyList<string> roots, CancellationToken cancellationToken, bool autoResolve = true)
    {
        var result = await RunAsync(roots[0], cancellationToken, ["get", .. roots, "-recursive", "-noprompt", .. NoAutoResolve(autoResolve)]).ConfigureAwait(false);
        return result.ExitCode == 0 ? LastLine(result.Output) : throw Failure("Get Latest", result);
    }

    /// <summary>
    /// Branches an item (<c>tf branch</c>), a folder with what's in it: pending changes in the target, which must be mapped.
    /// <paramref name="version"/> null for the latest; <paramref name="download"/> false leaves the new files on the server.
    /// </summary>
    public async Task BranchAsync(string source, string target, string? version, bool download, string workingFolder, CancellationToken cancellationToken)
    {
        List<string> args = ["branch", source, target, "-noprompt"];
        if (version is not null)
        {
            args.Add("-version:" + version);
        }

        if (!download)
        {
            args.Add("-noget");
        }

        Expect("Branch", await RunAsync(workingFolder, cancellationToken, [.. args]).ConfigureAwait(false));
    }

    /// <summary>The branches an item was branched from and to (<c>tf branches</c>), as a tree in tf's order; none when it was never branched.</summary>
    public async Task<IReadOnlyList<TfBranch>> GetBranchesAsync(string? collection, string serverPath, string workingFolder, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(workingFolder, cancellationToken, ["branches", serverPath, .. Where(collection)]).ConfigureAwait(false);
        return result.ExitCode is 0 or 1 && !NeedsSignIn(result) ? TfOutput.ParseBranches(result.Output) : throw Failure("Reading the branches", result);
    }

    /// <summary>
    /// The changesets of <paramref name="source"/> that <paramref name="target"/> doesn't have (<c>tf merge -candidate</c>),
    /// the oldest first, with their comments when the history has them.
    /// </summary>
    public async Task<IReadOnlyList<TfCandidate>> GetMergeCandidatesAsync(string? collection, string source, string target, bool baseless, string workingFolder, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(workingFolder, cancellationToken, ["merge", "-candidate", "-recursive", "-noprompt", .. Baseless(baseless), source, target]).ConfigureAwait(false);
        var candidates = TfOutput.ParseCandidates(result.Output);
        if (candidates.Count == 0)
        {
            // Nothing to merge may be tf's partial success (1), with nothing on its error output.
            return result.ExitCode == 0 || (result.ExitCode == 1 && result.Error.Trim().Length == 0 && !NeedsSignIn(result)) ? [] : throw Failure("Looking for changesets to merge", result);
        }

        // tf's candidates have no comment: the source's history has.
        var range = $"-version:C{candidates[0].Changeset}~C{candidates[^1].Changeset}";
        var history = await ReadAsync(workingFolder, cancellationToken, ["history", source, .. Where(collection), "-recursive", "-noprompt", "-format:brief", range]).ConfigureAwait(false);
        var comments = history.ExitCode == 0 ? TfOutput.ParseComments(history.Output) : new Dictionary<int, string>();
        return [.. candidates.Select(c => c with { Comment = comments.GetValueOrDefault(c.Changeset, string.Empty) })];
    }

    /// <summary>
    /// Merges <paramref name="source"/> into <paramref name="target"/> (<c>tf merge</c>): pending changes in the target.
    /// <paramref name="version"/> is a versionspec (every unmerged change up to it) or a range (<c>C4~C6</c>: only those).
    /// Returns what tf wrote.
    /// </summary>
    public async Task<string> MergeAsync(string source, string target, string version, bool baseless, string workingFolder, CancellationToken cancellationToken)
    {
        var result = await RunAsync(workingFolder, cancellationToken, ["merge", "-recursive", "-noprompt", "-version:" + version, .. Baseless(baseless), source, target]).ConfigureAwait(false);
        return result.ExitCode == 0 ? result.Output : throw Failure("Merge", result);
    }

    private static string[] Baseless(bool baseless) => baseless ? ["-baseless"] : [];

    /// <summary>tf.exe's get merges what it can by itself unless told not to; Team Explorer Everywhere's option isn't documented, so it isn't passed.</summary>
    private string[] NoAutoResolve(bool autoResolve) => autoResolve || tool.Flavor != TfFlavor.Exe ? [] : ["-noautoresolve"];

    /// <summary>The conflicts under each of <paramref name="roots"/> (<c>tf resolve -preview</c>, which changes nothing).</summary>
    public async Task<IReadOnlyList<TfConflictLine>> GetConflictsAsync(IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        var result = await RunAsync(roots[0], cancellationToken, ["resolve", .. roots, "-recursive", "-preview", "-noprompt"]).ConfigureAwait(false);
        var conflicts = TfOutput.ParseConflicts(result.Output + "\n" + result.Error);
        if (NeedsSignIn(result) || (conflicts.Count == 0 && result.ExitCode is not (0 or 1)))
        {
            throw Failure("Reading the conflicts", result);
        }

        return conflicts;
    }

    /// <summary>Resolves the conflicts of <paramref name="paths"/>: <c>TakeTheirs</c> or <c>KeepYours</c>.</summary>
    public async Task ResolveAsync(IReadOnlyList<string> paths, string how, CancellationToken cancellationToken) =>
        Expect("Resolving the conflict", await RunAsync(Folder(paths), cancellationToken, ["resolve", "-auto:" + how, "-noprompt", .. paths]).ConfigureAwait(false));

    /// <summary>
    /// Merges the conflicts under <paramref name="roots"/> whose changes don't overlap (<c>-auto:AutoMerge</c>). tf leaves
    /// the others, and its exit code doesn't tell which: read the conflicts again.
    /// </summary>
    public async Task AutoMergeAsync(IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        var result = await RunAsync(roots[0], cancellationToken, ["resolve", .. roots, "-recursive", "-auto:AutoMerge", "-noprompt"]).ConfigureAwait(false);
        if (NeedsSignIn(result))
        {
            throw Failure("Merging the conflicts", result);
        }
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

    /// <summary>
    /// Shelves the pending changes under <paramref name="root"/>, or only <paramref name="paths"/>, as
    /// <paramref name="name"/> with the comment; <paramref name="preserve"/> false undoes them after (<c>-move</c>).
    /// </summary>
    public Task<string> ShelveAsync(string root, string name, string comment, IReadOnlyList<string>? paths, bool preserve, CancellationToken cancellationToken) =>
        ShelveAsync([root], name, comment, paths, preserve, cancellationToken);

    /// <summary>Shelves the pending changes under each of <paramref name="roots"/>, or only <paramref name="paths"/>.</summary>
    public async Task<string> ShelveAsync(IReadOnlyList<string> roots, string name, string comment, IReadOnlyList<string>? paths, bool preserve, CancellationToken cancellationToken)
    {
        var root = roots[0];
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
                args.AddRange(["-recursive", name, .. roots]);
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

        var result = await ReadAsync(root, cancellationToken, [.. args]).ConfigureAwait(false);
        return result.ExitCode == 0 || (result.ExitCode == 1 && !NeedsSignIn(result))
            ? TfOutput.ParseShelvesets(result.Output)
            : throw Failure("Find Shelvesets", result);
    }

    /// <summary>A shelveset's changes, with their server paths and the changesets they're based on.</summary>
    public async Task<IReadOnlyList<TfChange>> GetShelvedChangesAsync(string root, TfShelveset shelveset, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(root, cancellationToken, "status", "-shelveset:" + shelveset.Spec, "-recursive", tool.Flavor == TfFlavor.Exe ? "-format:detailed" : "-format:xml").ConfigureAwait(false);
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
    private async Task<string> ReadItemAsync(string? root, string item, string which, string operation, CancellationToken cancellationToken, string? collection = null)
    {
        var where = Where(collection);
        if (tool.Flavor == TfFlavor.Clc)
        {
            var printed = await ReadAsync(root, cancellationToken, ["print", which, .. where, item]).ConfigureAwait(false);
            return printed.ExitCode == 0 ? printed.Output : throw Failure(operation, printed);
        }

        var copy = Path.Combine(Path.GetTempPath(), "codalus-tfvc-" + Guid.NewGuid().ToString("N") + Path.GetExtension(item));
        try
        {
            var result = await ReadAsync(root, cancellationToken, ["view", which, .. where, "-noprompt", "-output:" + copy, item]).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw Failure(operation, result);
            }

            return FileText.Decode(await File.ReadAllBytesAsync(copy, cancellationToken).ConfigureAwait(false)).Text;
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

    /// <summary>Runs tf on the workspace: after the workspace's other commands, one at a time.</summary>
    private async Task<ProcessResult> RunAsync(string? workingDirectory, CancellationToken cancellationToken, params string[] args)
    {
        using var running = Activity.Start(TfActivity.Describe(args));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var rewrites = s_rewriting.Contains(args[0]) && !args.Contains("-preview") && !args.Contains("-delete");
        if (rewrites)
        {
            Interlocked.Increment(ref _rewriting);
        }

        try
        {
            return await RunNowAsync(workingDirectory, args, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (rewrites)
            {
                Volatile.Write(ref _rewroteAt, Environment.TickCount64);
                ForgetWorkspaceFiles();
                Interlocked.Decrement(ref _rewriting);
            }

            _gate.Release();
        }
    }

    /// <summary>Runs tf for a read of the server alone: it doesn't wait for the workspace's commands.</summary>
    private async Task<ProcessResult> ReadAsync(string? workingDirectory, CancellationToken cancellationToken, params string[] args)
    {
        using var running = Activity.Start(TfActivity.Describe(args));
        return await RunNowAsync(workingDirectory, args, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProcessResult> RunNowAsync(string? workingDirectory, string[] args, CancellationToken cancellationToken)
    {
        {
            output.AppendLine("> tf " + string.Join(' ', args.Select(a => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a)));
            var environment = new Dictionary<string, string>
            {
                ["VSLANG"] = "1033", // tf.exe in English, whatever the classic IDE's language: the detailed format's labels are read
            };
            ProcessResult result;
            try
            {
                result = await runner.RunAsync(new ProcessRequest(tool.Path, args, Directory.Exists(workingDirectory) ? workingDirectory : null, TfTool.OutputEncoding, environment), cancellationToken).ConfigureAwait(false);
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
