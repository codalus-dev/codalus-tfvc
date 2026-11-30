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

    /// <summary>The group of a local workspace's detected changes.</summary>
    public const string DetectedGroup = "detected";

    private readonly ISourceControl _sourceControl;
    private TfStatus _status = TfStatus.Empty;

    public TfvcWorkspace(TfClient tf, TfWorkspaceInfo info, string root, ISourceControl sourceControl)
    {
        Tf = tf;
        Info = info;
        Root = root;
        _sourceControl = sourceControl;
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
        Volatile.Write(ref _status, await Tf.GetStatusAsync(Root, cancellationToken).ConfigureAwait(false));
        Publish();
    }

    /// <summary>Shows the changes read last.</summary>
    public void Publish()
    {
        var status = Status;
        List<SourceControlGroup> groups = [new(PendingGroup, "Included Changes", Resources(status.Pending))];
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
    }

    public async Task AcceptAsync(string message, CancellationToken cancellationToken)
    {
        if (Status.Pending.Count == 0)
        {
            throw new InvalidOperationException("There are no pending changes to check in.");
        }

        try
        {
            await Tf.CheckInAsync(Root, message, cancellationToken).ConfigureAwait(false);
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

    private static List<SourceControlResource> Resources(IReadOnlyList<TfChange> changes) =>
        [.. changes.OrderBy(c => c.LocalPath, StringComparer.OrdinalIgnoreCase).Select(c => new SourceControlResource(c.LocalPath, c.Letter, c.Tooltip))];

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), PathComparison);
}
