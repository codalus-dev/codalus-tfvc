using System.Globalization;
using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// The Pending Changes tool window (plugin API 1.4.0), TFVC's own as Git Changes is Git's: the workspace, a comment and
/// Check In, then Included, Excluded and Detected Changes. Its tables' rows are files (their paths are the row ids) with a
/// row menu (<c>view/row</c>) and several selected at once; double-clicking one compares it with its workspace version.
/// </summary>
internal sealed class PendingChangesWindow(IPluginContext context, Func<TfvcWorkspace?> workspace, Func<string?> problem)
{
    /// <summary>The tool window's id: the <c>view</c> context key of its row menus.</summary>
    public const string ViewId = "tfvc.pendingChanges";

    public const string IncludedTable = "included";
    public const string ExcludedTable = "excluded";
    public const string DetectedTable = "detected";

    private readonly Dictionary<string, List<string>> _selected = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private string _comment = string.Empty;
    private int _checkIns;

    /// <summary>The comment box's id: a new one after each check-in, so the box starts empty.</summary>
    private string CommentId => "comment:" + _checkIns.ToString(CultureInfo.InvariantCulture);

    /// <summary>Draws the window again from the workspace's changes.</summary>
    public void Render()
    {
        try
        {
            context.Window.SetView(ViewId, Build());
        }
        catch (NotSupportedException)
        {
            // A host without declarative views (an old test context): the shared window still shows the changes.
        }
    }

    public async Task OnEventAsync(ViewEvent e, CancellationToken cancellationToken)
    {
        switch (e.ElementId, e.Kind)
        {
            case ("connect", "click"):
                await context.Commands.ExecuteAsync("tfvc.connect", cancellationToken).ConfigureAwait(false);
                break;
            case ("getLatest", "click"):
                await context.Commands.ExecuteAsync("tfvc.getLatest", cancellationToken).ConfigureAwait(false);
                break;
            case ("refresh", "click"):
                await context.Commands.ExecuteAsync("tfvc.refresh", cancellationToken).ConfigureAwait(false);
                break;
            case ("checkIn", "click"):
                await CheckInAsync(cancellationToken).ConfigureAwait(false);
                break;
            case (var id, "change") when id.StartsWith("comment:", StringComparison.Ordinal):
                lock (_lock)
                {
                    _comment = e.Value ?? string.Empty;
                }

                break;
            case (IncludedTable or ExcludedTable or DetectedTable, "select"):
                Select(e.ElementId, e.Value);
                break;
            case (IncludedTable or ExcludedTable, "activate") when PathAt(e.ElementId, e.Row) is { } path:
                await context.Commands.ExecuteAsync("tfvc.compare", cancellationToken, path).ConfigureAwait(false);
                break;
            case (DetectedTable, "activate") when PathAt(e.ElementId, e.Row) is { } path && File.Exists(path):
                await context.Commands.ExecuteAsync("workbench.openFile", cancellationToken, path).ConfigureAwait(false);
                break;
        }
    }

    private async Task CheckInAsync(CancellationToken cancellationToken)
    {
        if (workspace() is not { } current)
        {
            return;
        }

        string comment;
        lock (_lock)
        {
            comment = _comment;
        }

        string done;
        try
        {
            done = await context.Window.WithProgressAsync("Checking in", (_, ct) => current.CheckInAsync(comment, ct), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await context.Window.ShowNotificationAsync(NotificationSeverity.Warning, "TFVC: " + ex.Message, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        lock (_lock)
        {
            _comment = string.Empty;
            _checkIns++;
        }

        Render();
        await context.Window.ShowNotificationAsync(NotificationSeverity.Info, "TFVC: " + (done.Length > 0 ? done : "Checked in."), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private ViewNode Build()
    {
        var toolbar = ViewNode.Toolbar(ViewNode.Button("connect", "Connect…"), ViewNode.Button("getLatest", "Get Latest"), ViewNode.Button("refresh", "Refresh"));
        if (workspace() is not { } current)
        {
            return ViewNode.Stack(
                toolbar,
                ViewNode.Label(problem() ?? "The open solution or folder isn't in a TFVC workspace.", "muted"),
                ViewNode.Button("connect", "Connect to TFVC Workspace…", primary: true));
        }

        var included = current.IncludedChanges;
        var excluded = current.ExcludedPending;
        var detected = current.Status.Detected;
        string comment;
        lock (_lock)
        {
            comment = _comment;
        }

        List<ViewNode> children =
        [
            toolbar,
            ViewNode.Label(current.Info.Collection is { } collection ? $"{current.Info.Name} on {collection}" : current.Info.Name, "muted"),
            ViewNode.Label(current.Root, "code"),
            ViewNode.Row(
                ViewNode.TextBox(CommentId, comment, "Comment"),
                ViewNode.Button("checkIn", "Check In", primary: true) with { Disabled = included.Count == 0 }),
            ViewNode.Heading($"Included Changes ({included.Count})"),
            Table(IncludedTable, included, current.Root),
        ];
        if (excluded.Count > 0)
        {
            children.Add(ViewNode.Heading($"Excluded Changes ({excluded.Count})"));
            children.Add(Table(ExcludedTable, excluded, current.Root));
        }

        if (detected.Count > 0)
        {
            children.Add(ViewNode.Heading($"Detected Changes ({detected.Count})"));
            children.Add(Table(DetectedTable, detected, current.Root));
        }

        if (included.Count == 0 && excluded.Count == 0 && detected.Count == 0)
        {
            children.Add(ViewNode.Label("No pending changes.", "muted"));
        }

        return ViewNode.Stack([.. children]);
    }

    /// <summary>
    /// A table of changes: file, folder (relative to the working folder) and change. Its row ids are the paths, its row
    /// contexts <c>new</c> (no version to compare with) or <c>changed</c>, and the rows selected stay selected.
    /// </summary>
    private ViewNode Table(string id, IReadOnlyList<TfChange> changes, string root)
    {
        var ordered = changes.OrderBy(c => c.LocalPath, StringComparer.OrdinalIgnoreCase).ToList();
        List<string> selected;
        lock (_lock)
        {
            selected = _selected.GetValueOrDefault(id) ?? [];
        }

        var indexes = ordered.Select((c, i) => (c, i)).Where(x => selected.Contains(x.c.LocalPath, ExcludedChanges.PathComparer)).Select(x => x.i.ToString(CultureInfo.InvariantCulture));
        return ViewNode.Table(id, ["File", "Folder", "Change"], [.. ordered.Select(c => (IReadOnlyList<string>)[Path.GetFileName(c.LocalPath), Folder(c.LocalPath, root), string.Join(", ", c.ChangeTypes)])]) with
        {
            MultiSelect = true,
            RowIds = [.. ordered.Select(c => c.LocalPath)],
            RowContexts = [.. ordered.Select(c => c.IsNew || c.ChangeTypes is ["add"] ? "new" : "changed")],
            Value = string.Join(',', indexes),
        };
    }

    private void Select(string table, string? indexes)
    {
        var changes = Changes(table);
        var paths = (indexes ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(i => int.TryParse(i, NumberStyles.None, CultureInfo.InvariantCulture, out var row) && row < changes.Count ? changes[row].LocalPath : null)
            .OfType<string>()
            .ToList();
        lock (_lock)
        {
            _selected[table] = paths;
        }
    }

    private string? PathAt(string table, int? row)
    {
        var changes = Changes(table);
        return row is { } index && index >= 0 && index < changes.Count ? changes[index].LocalPath : null;
    }

    /// <summary>A table's changes in the order it shows them.</summary>
    private List<TfChange> Changes(string table) =>
        workspace() is not { } current ? []
        : [.. (table switch
        {
            IncludedTable => current.IncludedChanges,
            ExcludedTable => current.ExcludedPending,
            _ => current.Status.Detected,
        }).OrderBy(c => c.LocalPath, StringComparer.OrdinalIgnoreCase)];

    private static string Folder(string path, string root)
    {
        var folder = Path.GetDirectoryName(path) ?? string.Empty;
        var relative = Path.GetRelativePath(root, folder);
        return relative == "." ? string.Empty : relative;
    }
}
