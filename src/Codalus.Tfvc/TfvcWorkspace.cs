using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>A file in conflict: what tf says conflicts, and the shelveset it came from when an Unshelve left it.</summary>
internal sealed record TfConflict(string LocalPath, string Description, TfShelveset? Shelveset, TfMergeSource? Merge = null);

/// <summary>What a branch merge brought: where its conflicts' other version, and the one both sides started from, are read.</summary>
/// <param name="Source">The branch (or file) merged.</param>
/// <param name="Target">The one it was merged into.</param>
/// <param name="Version">The versionspec of the source's merged version.</param>
/// <param name="Before">The changeset just before the first one merged: the source as the target had it.</param>
internal sealed record TfMergeSource(string Source, string Target, string Version, int Before);

/// <summary>
/// A TFVC workspace as a source control provider: the Source Control Providers window lists the pending changes of all of
/// its working folders (Included Changes) and a local workspace's detected ones (Detected Changes), its commit box checks
/// in, and opening a file compares it with its workspace version. <see cref="Root"/> is the working folder that holds the
/// open solution (the provider's folder); <see cref="Roots"/> are all of them, as the classic IDE's Pending Changes shows
/// the whole workspace.
/// </summary>
internal sealed class TfvcWorkspace : ISourceControlProvider
{
    /// <summary>The provider's id: the <c>scmProvider</c> context key of its files' menu.</summary>
    public const string ProviderId = "tfvc";

    /// <summary>The group of pending changes: the <c>scmResourceGroup</c> context key.</summary>
    public const string PendingGroup = "pending";

    /// <summary>The group of pending changes left out of the next check-in.</summary>
    public const string ExcludedGroup = "excluded";

    /// <summary>The group of a local workspace's detected changes.</summary>
    public const string DetectedGroup = "detected";

    private readonly ISourceControl _sourceControl;
    private readonly FileDetector _detector = new();
    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private IReadOnlyList<string>? _detectIn;
    private TfStatus _status = TfStatus.Empty;
    private IReadOnlyList<TfConflict> _conflicts = [];

    public TfvcWorkspace(TfClient tf, TfWorkspaceInfo info, string root, ISourceControl sourceControl, string dataFolder)
    {
        Tf = tf;
        Info = info;
        Root = root;
        Roots = RootsOf(info, root);
        _sourceControl = sourceControl;
        Excluded = ExcludedChanges.Load(dataFolder, info.Collection, info.Name);
    }

    /// <summary>The changes were read again, or moved between included and excluded.</summary>
    public event EventHandler? Changed;

    /// <summary>The pending changes left out of the next check-in.</summary>
    public ExcludedChanges Excluded { get; }

    /// <summary>The pending changes the next check-in takes.</summary>
    public IReadOnlyList<TfChange> IncludedChanges => [.. Status.Pending.Where(c => !Excluded.Contains(c.LocalPath))];

    /// <summary>The pending changes left out of it.</summary>
    public IReadOnlyList<TfChange> ExcludedPending => [.. Status.Pending.Where(c => Excluded.Contains(c.LocalPath))];

    /// <summary>Moves changes between included and excluded.</summary>
    public void SetExcluded(IEnumerable<string> paths, bool excluded)
    {
        if (excluded)
        {
            Excluded.Exclude(paths);
        }
        else
        {
            Excluded.Include(paths);
        }

        Publish();
    }

    public TfClient Tf { get; }

    public TfWorkspaceInfo Info { get; }

    /// <summary>The working folder (the mapping's local folder) that holds the open solution: the provider's folder.</summary>
    public string Root { get; }

    /// <summary>
    /// The workspace's working folders whose changes are listed: <see cref="Root"/> first, then the others that are on disk,
    /// each once (one inside another is read with it).
    /// </summary>
    public IReadOnlyList<string> Roots { get; }

    public TfStatus Status => Volatile.Read(ref _status);

    private static StringComparison PathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Whether <paramref name="path"/> is in one of the workspace's working folders.</summary>
    public bool Contains(string path) => Info.Mappings.Any(m => IsUnder(path, m.LocalPath));

    /// <summary>The local folders of the server folders the workspace cloaks.</summary>
    public IReadOnlyList<string> Cloaked => [.. Info.Cloaked.Select(LocalPathOf).OfType<string>()];

    /// <summary>Where the workspace has <paramref name="serverPath"/> (its deepest mapping), or null when it isn't mapped.</summary>
    public string? LocalPathOf(string serverPath) => LocalPathOf(Info, serverPath);

    internal static string? LocalPathOf(TfWorkspaceInfo info, string serverPath)
    {
        var mapping = info.Mappings
            .Where(m => serverPath.Equals(m.ServerPath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) || serverPath.StartsWith(m.ServerPath.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
            .MaxBy(m => m.ServerPath.Length);
        if (mapping is null)
        {
            return null;
        }

        var rest = serverPath[mapping.ServerPath.TrimEnd('/').Length..].TrimStart('/');
        return rest.Length == 0 ? mapping.LocalPath : Path.Combine(mapping.LocalPath, rest.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>The server path of a local one (its deepest mapping), or null when it isn't in a working folder.</summary>
    public string? ServerPathOf(string path)
    {
        var mapping = Info.Mappings.Where(m => IsUnder(path, m.LocalPath)).MaxBy(m => m.LocalPath.Length);
        var relative = mapping is null ? null : Path.GetRelativePath(mapping.LocalPath, path).Replace(Path.DirectorySeparatorChar, '/');
        return relative is null ? null : relative == "." ? mapping!.ServerPath : mapping!.ServerPath.TrimEnd('/') + "/" + relative;
    }

    private static List<string> RootsOf(TfWorkspaceInfo info, string root)
    {
        List<string> roots = [root];
        foreach (var local in info.Mappings.Select(m => Path.TrimEndingDirectorySeparator(Path.GetFullPath(m.LocalPath))).OrderBy(p => p.Length))
        {
            if (Directory.Exists(local) && !roots.Any(r => IsUnder(local, r)))
            {
                roots.RemoveAll(r => r != root && IsUnder(r, local));
                roots.Add(local);
            }
        }

        // The open solution's folder inside another working folder: that one covers it.
        if (roots.Skip(1).FirstOrDefault(r => IsUnder(root, r)) is { } outer)
        {
            roots.Remove(outer);
            roots[0] = outer;
        }

        return roots;
    }

    public static bool IsUnder(string path, string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return full.Equals(root, PathComparison) || full.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);
    }

    /// <summary>The pending change of <paramref name="path"/>, if any.</summary>
    public TfChange? PendingChange(string path) => Status.Pending.FirstOrDefault(c => SamePath(c.LocalPath, path));

    /// <summary>The detected change of <paramref name="path"/>, if any.</summary>
    public TfChange? DetectedChange(string path) => Status.Detected.FirstOrDefault(c => SamePath(c.LocalPath, path));

    /// <summary>
    /// The solution's folders, where a server workspace's new and deleted files are looked for (<see cref="FileDetector"/>);
    /// null in a local workspace, whose tf finds them.
    /// </summary>
    public IReadOnlyList<string>? DetectIn
    {
        get => Volatile.Read(ref _detectIn);
        set => Volatile.Write(ref _detectIn, value);
    }

    /// <summary>
    /// Whether files added or deleted while the solution is open are pended by themselves (<c>tfvc.pendNewFiles</c>), as the
    /// classic IDE does in a server workspace. Off, they're detected changes, for the user to include.
    /// </summary>
    internal Func<bool> PendNewFiles { get; init; } = () => true;

    /// <summary>More files than this at once are no one's typing (a folder copied, a branch switched): they're only detected.</summary>
    internal const int MaxPendedAtOnce = 200;

    private async Task<TfStatus> ReadStatusAsync(CancellationToken cancellationToken)
    {
        var status = await Tf.GetStatusAsync(Roots, cancellationToken).ConfigureAwait(false);
        if (DetectIn is not { } folders)
        {
            return status;
        }

        try
        {
            var (detected, fresh) = await _detector.DetectAsync(this, folders, status, cancellationToken).ConfigureAwait(false);
            if (fresh.Count is 0 or > MaxPendedAtOnce || !PendNewFiles())
            {
                return status with { Detected = detected };
            }

            foreach (var kind in fresh.GroupBy(c => c.ChangeTypes[0]))
            {
                foreach (var paths in kind.Select(c => c.LocalPath).Chunk(MaxCommandLine / MaxPathLength))
                {
                    try
                    {
                        await (kind.Key == "add" ? Tf.AddAsync(paths, cancellationToken) : Tf.DeleteAsync(paths, cancellationToken)).ConfigureAwait(false);
                    }
                    catch (TfException ex) when (!ex.SignIn)
                    {
                        // The TFVC output says what tf said; the files it wouldn't take stay detected.
                    }
                }
            }

            status = await Tf.GetStatusAsync(Roots, cancellationToken).ConfigureAwait(false);
            return status with { Detected = (await _detector.DetectAsync(this, folders, status, cancellationToken).ConfigureAwait(false)).Detected };
        }
        catch (TfException ex) when (!ex.SignIn)
        {
            return status with { Detected = Status.Detected }; // the pending changes are known all the same
        }
    }

    /// <summary>Reads the changes again (<c>tf status</c>) and shows them.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await _refreshing.WaitAsync(cancellationToken).ConfigureAwait(false); // in turn: an older status never replaces a newer one
        try
        {
            var status = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
            Excluded.KeepOnly(status.Pending.Select(c => c.LocalPath));
            Volatile.Write(ref _status, status);
        }
        finally
        {
            _refreshing.Release();
        }

        Publish();
    }

    /// <summary>The conflicts read last (<see cref="ReadConflictsAsync"/>): they block a check-in until they're resolved.</summary>
    public IReadOnlyList<TfConflict> Conflicts => Volatile.Read(ref _conflicts);

    /// <summary>Reads the conflicts again. <paramref name="shelveset"/>: the one just unshelved, which new conflicts come from; <paramref name="merge"/>: the branch merge.</summary>
    public async Task<IReadOnlyList<TfConflict>> ReadConflictsAsync(CancellationToken cancellationToken, TfShelveset? shelveset = null, TfMergeSource? merge = null)
    {
        var known = Conflicts;
        var conflicts = new List<TfConflict>();
        foreach (var line in await Tf.GetConflictsAsync(Roots, cancellationToken).ConfigureAwait(false))
        {
            var path = line.Path.StartsWith('$') ? LocalPathOf(line.Path)
                : TfOutput.IsRooted(line.Path) ? Path.GetFullPath(line.Path)
                : FindRelative(line.Path)
                ?? throw new TfException($"tf reports a conflict in {line.Path}, but not which file it is: resolve it with \"tf resolve\" in a terminal.", line.Path + ": " + line.Description);
            if (path is not null && !conflicts.Any(c => SamePath(c.LocalPath, path)))
            {
                var before = known.FirstOrDefault(c => SamePath(c.LocalPath, path));
                conflicts.Add(new TfConflict(path, line.Description, before is null ? shelveset : before.Shelveset, before is null ? merge : before.Merge));
            }
        }

        Volatile.Write(ref _conflicts, conflicts);
        Changed?.Invoke(this, EventArgs.Empty);
        return conflicts;
    }

    /// <summary>
    /// The file tf.exe means by a relative path (<c>src\Program.cs</c>): it writes them from the folder it runs in, the
    /// first of <see cref="Roots"/>. One it can't be there (another root's) is found by the end of its path among the
    /// pending changes, when only one ends with it.
    /// </summary>
    private string? FindRelative(string relative)
    {
        var path = relative.Replace('\\', Path.DirectorySeparatorChar);
        var candidates = Roots.Select(r => Path.GetFullPath(Path.Combine(r, path))).ToList();
        return candidates.FirstOrDefault(c => PendingChange(c) is not null)
            ?? (Status.Pending.Select(c => c.LocalPath).Where(p => p.EndsWith(Path.DirectorySeparatorChar + path, PathComparison)).ToList() is [var only] ? only : null)
            ?? candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Shows the changes read last.</summary>
    public void Publish()
    {
        var status = Status;
        List<SourceControlGroup> groups = [new(PendingGroup, "Included Changes", Resources(IncludedChanges))];
        if (ExcludedPending is { Count: > 0 } excluded)
        {
            groups.Add(new SourceControlGroup(ExcludedGroup, "Excluded Changes", Resources(excluded)));
        }

        if (status.Detected.Count > 0)
        {
            groups.Add(new SourceControlGroup(DetectedGroup, "Detected Changes", Resources(status.Detected)));
        }

        _sourceControl.Update(ProviderId, new SourceControlState(groups)
        {
            InputPlaceholder = "Comment (Ctrl+Enter to check in)",
            AcceptLabel = "Check In",
            Status = Info.Name,
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task AcceptAsync(string message, CancellationToken cancellationToken) => await CheckInAsync(new TfCheckInDetails(message), cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Checks in the included changes: all of them in <see cref="Roots"/> when none is excluded, else the included files
    /// by name. Returns tf's last line ("Changeset #12 checked in.").
    /// </summary>
    public async Task<string> CheckInAsync(TfCheckInDetails details, CancellationToken cancellationToken)
    {
        var included = IncludedChanges;
        if (included.Count == 0)
        {
            throw new InvalidOperationException(Status.Pending.Count == 0 ? "There are no pending changes to check in." : "Every pending change is excluded: include one to check in.");
        }

        IReadOnlyList<string>? paths = ExcludedPending.Count == 0 ? null : [.. included.Select(c => c.LocalPath)];
        if (paths is not null && paths.Sum(p => p.Length + 3) > MaxCommandLine)
        {
            throw new InvalidOperationException($"{paths.Count} files are too many to name on one command line: include every change, or check in from a terminal.");
        }

        try
        {
            return await Tf.CheckInAsync(Roots, details, paths, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<string?> GetOriginalAsync(string path, CancellationToken cancellationToken)
    {
        if (PendingChange(path) is { IsNew: true } || DetectedChange(path) is { ChangeTypes: ["add"] })
        {
            return null;
        }

        return await Tf.GetWorkspaceVersionAsync(path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What the IDE asks about read-only files (plugin API 1.6.0); null leaves them to the IDE.</summary>
    internal CheckOut? CheckOut { get; init; }

    /// <summary>The user started editing read-only files: checked out as <c>tfvc.editing</c> says.</summary>
    public async Task<ReadOnlyEditAnswer> PrepareEditAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        if (CheckOut is not { } checkOut)
        {
            return ReadOnlyEditAnswer.Default;
        }

        return await checkOut.PrepareEditAsync(this, paths, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Read-only files are being saved: checked out as <c>tfvc.saving</c> says, or saved as another file.</summary>
    public async Task<ReadOnlySaveAnswer> PrepareSaveAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        if (CheckOut is not { } checkOut)
        {
            return ReadOnlySaveAnswer.Default;
        }

        return await checkOut.PrepareSaveAsync(this, paths, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the changes again after a check-out; a failure waits for the next refresh.</summary>
    internal async Task RefreshQuietlyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TfException)
        {
            // The check-out is done; the window catches up at the next refresh.
        }
    }

    /// <summary>Windows' command line limit (32,767 characters), less room for tf's own path and options.</summary>
    internal const int MaxCommandLine = 30_000;

    /// <summary>A path's longest usual length, for how many fit a command line.</summary>
    private const int MaxPathLength = 260;

    private static List<SourceControlResource> Resources(IReadOnlyList<TfChange> changes) =>
        [.. changes.OrderBy(c => c.LocalPath, StringComparer.OrdinalIgnoreCase).Select(c => new SourceControlResource(c.LocalPath, c.Letter, c.Tooltip))];

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), PathComparison);
}
