using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// A TFVC workspace's working folder as a source control provider: the Source Control Providers window lists its pending
/// changes (Included Changes) and a local workspace's detected ones (Detected Changes), its commit box checks in, and
/// opening a file compares it with its workspace version.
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
    private TfStatus _status = TfStatus.Empty;

    public TfvcWorkspace(TfClient tf, TfWorkspaceInfo info, string root, ISourceControl sourceControl, string dataFolder)
    {
        Tf = tf;
        Info = info;
        Root = root;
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

    /// <summary>The working folder (the mapping's local folder) the provider lists changes under.</summary>
    public string Root { get; }

    public TfStatus Status => Volatile.Read(ref _status);

    private static StringComparison PathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Whether <paramref name="path"/> is under <see cref="Root"/>.</summary>
    public bool Contains(string path) => IsUnder(path, Root);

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

    /// <summary>Reads the changes again (<c>tf status</c>) and shows them.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var status = await Tf.GetStatusAsync(Root, cancellationToken).ConfigureAwait(false);
        Excluded.KeepOnly(status.Pending.Select(c => c.LocalPath));
        Volatile.Write(ref _status, status);
        Publish();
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

    public async Task AcceptAsync(string message, CancellationToken cancellationToken) => await CheckInAsync(message, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Checks in the included changes: all of them under <see cref="Root"/> when none is excluded, else the included files
    /// by name. Returns tf's last line ("Changeset #12 checked in.").
    /// </summary>
    public async Task<string> CheckInAsync(string message, CancellationToken cancellationToken)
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
            return await Tf.CheckInAsync(Root, message, paths, cancellationToken).ConfigureAwait(false);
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

    private static List<SourceControlResource> Resources(IReadOnlyList<TfChange> changes) =>
        [.. changes.OrderBy(c => c.LocalPath, StringComparer.OrdinalIgnoreCase).Select(c => new SourceControlResource(c.LocalPath, c.Letter, c.Tooltip))];

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), PathComparison);
}
