using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// New and deleted files of a server workspace. tf finds them in a local workspace only (its detected changes); in a server
/// one the classic IDE pends them as its user adds and deletes them. Here the solution's folders on disk are compared with
/// what the workspace has (<c>tf dir -version:W</c>, read again only after tf changed that): a file only on disk is new, one
/// only in the workspace was deleted. What <see cref="IgnoreRules"/> leaves out never counts.
/// </summary>
internal sealed class FileDetector
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (int Version, HashSet<string> Files)> _known = new(ExcludedChanges.PathComparer);
    private HashSet<string>? _seen;

    /// <summary>
    /// The files that are new or gone, and of those the ones that became so since the last time: what the user (or a tool)
    /// has just added or deleted. The first time, none is: they were there before the solution was opened.
    /// </summary>
    public async Task<(IReadOnlyList<TfChange> Detected, IReadOnlyList<TfChange> Fresh)> DetectAsync(TfvcWorkspace workspace, IReadOnlyList<string> folders, TfStatus status, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        folders = Outermost(folders.Where(f => workspace.Contains(f) && Directory.Exists(f)));
        try
        {
            var cached = folders.Any(f => _known.ContainsKey(f));
            var found = await FindAsync(workspace, folders, status, cancellationToken).ConfigureAwait(false);
            if (cached && Fresh(found).Count > 0)
            {
                // Another program's get may have brought (or taken) them: what the workspace has is read again before they
                // count as the user's.
                _known.Clear();
                found = await FindAsync(workspace, folders, status, cancellationToken).ConfigureAwait(false);
            }

            var fresh = Fresh(found);

            // What's pending has been seen too: an undone add leaves its file, which isn't to be added again.
            _seen = found.Select(Key)
                .Concat(status.Pending.Where(c => c.IsNew || c.ChangeTypes.Contains("delete")).Select(c => (c.IsNew ? "add" : "delete") + "|" + c.LocalPath))
                .ToHashSet(ExcludedChanges.PathComparer);
            return (found, fresh);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string Key(TfChange change) => change.ChangeTypes[0] + "|" + change.LocalPath;

    private List<TfChange> Fresh(List<TfChange> found) => _seen is { } before ? [.. found.Where(c => !before.Contains(Key(c)))] : [];

    private async Task<List<TfChange>> FindAsync(TfvcWorkspace workspace, IReadOnlyList<string> folders, TfStatus status, CancellationToken cancellationToken)
    {
        List<TfChange> found = [];
        var pending = status.Pending.Select(c => c.LocalPath).ToHashSet(ExcludedChanges.PathComparer);

        // A deleted or renamed folder's files are gone with it, as is a renamed file's old name.
        var moved = status.Pending.Where(c => c.ChangeTypes.Contains("delete")).Select(c => c.LocalPath)
            .Concat(status.Pending.Select(c => c.SourceServerPath).OfType<string>().Select(workspace.LocalPathOf).OfType<string>())
            .ToList();
        foreach (var folder in folders)
        {
            var known = await KnownAsync(workspace, folder, cancellationToken).ConfigureAwait(false);
            var root = workspace.Roots.FirstOrDefault(r => TfvcWorkspace.IsUnder(folder, r)) ?? folder;
            var rules = new IgnoreRules(root);
            var cloaked = workspace.Cloaked;
            var disk = await Task.Run(() => Walk(folder, rules, cloaked, cancellationToken), cancellationToken).ConfigureAwait(false);
            found.AddRange(disk.Where(f => !known.Contains(f) && !pending.Contains(f)).Select(f => Change(workspace, f, "add")));
            found.AddRange(known
                .Where(f => !disk.Contains(f) && !pending.Contains(f) && !File.Exists(f) && !moved.Any(m => TfvcWorkspace.IsUnder(f, m)))
                .Select(f => Change(workspace, f, "delete")));
        }

        return found;
    }

    private async Task<HashSet<string>> KnownAsync(TfvcWorkspace workspace, string folder, CancellationToken cancellationToken)
    {
        var version = workspace.Tf.WorkspaceVersion;
        if (_known.TryGetValue(folder, out var known) && known.Version == version)
        {
            return known.Files;
        }

        var items = await workspace.Tf.GetWorkspaceFilesAsync(folder, cancellationToken).ConfigureAwait(false);
        var files = items.Select(workspace.LocalPathOf).OfType<string>().ToHashSet(ExcludedChanges.PathComparer);
        _known[folder] = (version, files);
        return files;
    }

    private static TfChange Change(TfvcWorkspace workspace, string path, string type) => new(path, workspace.ServerPathOf(path), [type]);

    /// <summary>The folders that aren't in another of them.</summary>
    private static List<string> Outermost(IEnumerable<string> folders)
    {
        List<string> outer = [];
        foreach (var folder in folders.Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f))).OrderBy(f => f.Length))
        {
            if (!outer.Any(o => TfvcWorkspace.IsUnder(folder, o)))
            {
                outer.Add(folder);
            }
        }

        return outer;
    }

    private static HashSet<string> Walk(string root, IgnoreRules rules, IReadOnlyList<string> cloaked, CancellationToken cancellationToken)
    {
        var files = new HashSet<string>(ExcludedChanges.PathComparer);
        var folders = new Stack<string>([root]);
        while (folders.TryPop(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                files.UnionWith(Directory.EnumerateFiles(folder).Where(f => !rules.MatchesItself(f)));
                foreach (var child in new DirectoryInfo(folder).EnumerateDirectories())
                {
                    // A link's files are where it leads.
                    if (!child.Attributes.HasFlag(FileAttributes.ReparsePoint) && !rules.MatchesItself(child.FullName) && !cloaked.Any(c => TfvcWorkspace.IsUnder(child.FullName, c)))
                    {
                        folders.Push(child.FullName);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Its files can't be read: they aren't new.
            }
        }

        return files;
    }
}
