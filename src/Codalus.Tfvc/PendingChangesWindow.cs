using System.Globalization;
using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// The Pending Changes tool window (plugin API 1.5.0), laid out as the classic IDE's: Check In, Shelve and Actions at the
/// top, the comment, then Included and Excluded Changes as folder trees with the icon theme's icons, Exclude All, Include
/// All, View Options and a "Detected" link. Its other pages, each with a way back: Promote Candidate Changes (the
/// detected ones), Shelve, Find Shelvesets and a shelveset's details (compare a file, unshelve, delete). The trees' rows
/// are files (their paths are the ids) and folders (<c>folder:&lt;path&gt;</c>), with a row menu (<c>view/row</c>).
/// </summary>
internal sealed class PendingChangesWindow(IPluginContext context, Func<TfvcWorkspace?> workspace, Func<string?> problem)
{
    /// <summary>The tool window's id: the <c>view</c> context key of its row menus.</summary>
    public const string ViewId = "tfvc.pendingChanges";

    public const string IncludedTable = "included";
    public const string ExcludedTable = "excluded";
    public const string DetectedTable = "detected";
    public const string ShelvesetsTable = "shelvesets";
    public const string ShelvedTable = "shelved";
    public const string FolderPrefix = "folder:";

    internal enum Page
    {
        Pending,
        Promote,
        Shelve,
        Shelvesets,
        Shelveset,
    }

    private readonly Dictionary<string, List<string>> _selected = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private string _comment = string.Empty;
    private string _shelveName = string.Empty;
    private bool _preserve = true;
    private string _owner = string.Empty;
    private int _generation;
    private bool _list;
    private IReadOnlyList<TfShelveset> _shelvesets = [];
    private TfShelveset? _shelveset;
    private IReadOnlyList<TfChange> _shelved = [];

    internal Page Current { get; private set; } = Page.Pending;

    /// <summary>The boxes' ids change after a check-in or a shelve, so they start empty.</summary>
    private string Generation => _generation.ToString(CultureInfo.InvariantCulture);

    /// <summary>Draws the window again.</summary>
    public void Render()
    {
        try
        {
            context.Window.SetView(ViewId, Build());
        }
        catch (NotSupportedException)
        {
            // A host without declarative views: the Source Control Providers window still shows the changes.
        }
    }

    public void Show(Page page)
    {
        Current = page;
        Render();
    }

    public async Task OnEventAsync(ViewEvent e, CancellationToken cancellationToken)
    {
        switch (e.ElementId, e.Kind)
        {
            case ("connect", "click"):
                await context.Commands.ExecuteAsync("tfvc.connect", cancellationToken).ConfigureAwait(false);
                break;
            case ("manageWorkspaces", "click"):
                await context.Commands.ExecuteAsync("tfvc.manageWorkspaces", cancellationToken).ConfigureAwait(false);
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
            case (var id, "submit") when id.StartsWith("comment:", StringComparison.Ordinal):
                SetComment(e.Value);
                await CheckInAsync(cancellationToken).ConfigureAwait(false);
                break;
            case (var id, "change") when id.StartsWith("comment:", StringComparison.Ordinal) || id.StartsWith("shelveComment:", StringComparison.Ordinal):
                SetComment(e.Value);
                break;
            case (var id, "change") when id.StartsWith("shelveName:", StringComparison.Ordinal):
                lock (_lock)
                {
                    _shelveName = e.Value ?? string.Empty;
                }

                break;
            case ("preserve", "change"):
                _preserve = e.Value == "true";
                break;
            case ("owner", "change"):
                _owner = e.Value ?? string.Empty;
                await FindShelvesetsAsync(cancellationToken).ConfigureAwait(false);
                break;
            case ("find", "click"):
                await FindShelvesetsAsync(cancellationToken).ConfigureAwait(false);
                break;
            case ("excludeAll", "click") when workspace() is { } current:
                current.SetExcluded([.. current.IncludedChanges.Select(c => c.LocalPath)], excluded: true);
                break;
            case ("includeAll", "click") when workspace() is { } current:
                current.SetExcluded([.. current.ExcludedPending.Select(c => c.LocalPath)], excluded: false);
                break;
            case ("viewTree" or "viewList", "click"):
                _list = e.ElementId == "viewList";
                Render();
                break;
            case ("undoAll", "click") when workspace() is { Status.Pending.Count: > 0 } current:
                await context.Commands.ExecuteAsync("tfvc.undo", cancellationToken, ViewId, IncludedTable, current.Status.Pending.Select(c => c.LocalPath).ToArray()).ConfigureAwait(false);
                break;
            case ("detected", "click"):
                Show(Page.Promote);
                break;
            case ("promote", "click"):
                await PromoteAsync(Selected(DetectedTable), cancellationToken).ConfigureAwait(false);
                break;
            case ("promoteAll", "click") when workspace() is { } current:
                await PromoteAsync([.. current.Status.Detected.Select(c => c.LocalPath)], cancellationToken).ConfigureAwait(false);
                break;
            case ("shelve", "click"):
                Show(Page.Shelve);
                break;
            case ("doShelve", "click"):
                await ShelveAsync(cancellationToken).ConfigureAwait(false);
                break;
            case ("findShelvesets", "click"):
                Current = Page.Shelvesets;
                await FindShelvesetsAsync(cancellationToken).ConfigureAwait(false);
                break;
            case ("back", "click"):
                Show(Page.Pending);
                break;
            case ("backToShelvesets", "click"):
                Show(Page.Shelvesets);
                break;
            case ("unshelve", "click") when _shelveset is { } shelveset:
                await UnshelveAsync(shelveset, cancellationToken).ConfigureAwait(false);
                break;
            case ("deleteShelveset", "click") when _shelveset is { } shelveset:
                await DeleteShelvesetAsync(shelveset, cancellationToken).ConfigureAwait(false);
                break;
            case (IncludedTable or ExcludedTable or DetectedTable or ShelvesetsTable or ShelvedTable, "select"):
                lock (_lock)
                {
                    _selected[e.ElementId] = [.. (e.Value ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries)];
                }

                break;
            case (IncludedTable or ExcludedTable, "activate") when e.Value is { } id && !id.StartsWith(FolderPrefix, StringComparison.Ordinal):
                await context.Commands.ExecuteAsync("tfvc.compare", cancellationToken, id).ConfigureAwait(false);
                break;
            case (DetectedTable, "activate") when e.Value is { } id && File.Exists(id):
                await context.Commands.ExecuteAsync("workbench.openFile", cancellationToken, id).ConfigureAwait(false);
                break;
            case (ShelvesetsTable, "activate") when e.Value is { } spec:
                await OpenShelvesetAsync(spec, cancellationToken).ConfigureAwait(false);
                break;
            case (ShelvedTable, "activate") when e.Value is { } serverPath && !serverPath.StartsWith(FolderPrefix, StringComparison.Ordinal):
                await CompareShelvedAsync([serverPath], cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// The files a row menu's rows stand for: a file's row is its path; a folder's, the table's files in it. Shelvesets'
    /// rows are their <c>name;owner</c>, shelved files' their server paths.
    /// </summary>
    public IReadOnlyList<string> Expand(string table, IEnumerable<string> ids)
    {
        var changes = Changes(table);
        var paths = new List<string>();
        foreach (var id in ids)
        {
            if (id.StartsWith(FolderPrefix, StringComparison.Ordinal))
            {
                var folder = id[FolderPrefix.Length..];
                paths.AddRange(changes.Where(c => string.Equals(FolderOf(c), folder, StringComparison.OrdinalIgnoreCase)).Select(c => Key(table, c)));
            }
            else
            {
                paths.Add(id);
            }
        }

        return [.. paths.Distinct(ExcludedChanges.PathComparer)];
    }

    public async Task OpenShelvesetAsync(string spec, CancellationToken cancellationToken)
    {
        if (workspace() is not { } current || _shelvesets.FirstOrDefault(s => s.Spec == spec) is not { } shelveset)
        {
            return;
        }

        _shelveset = shelveset;
        _shelved = await current.Tf.GetShelvedChangesAsync(current.Root, shelveset, cancellationToken).ConfigureAwait(false);
        Show(Page.Shelveset);
    }

    public async Task UnshelveAsync(TfShelveset shelveset, CancellationToken cancellationToken)
    {
        if (workspace() is not { } current)
        {
            return;
        }

        await context.Window.WithProgressAsync($"Unshelving {shelveset.Name}", async (_, ct) =>
        {
            await current.Tf.UnshelveAsync(current.Root, shelveset, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        await current.RefreshAsync(cancellationToken).ConfigureAwait(false);
        Show(Page.Pending);
        await context.Window.ShowNotificationAsync(NotificationSeverity.Info, $"TFVC: Unshelved {shelveset.Name}.", cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteShelvesetAsync(TfShelveset shelveset, CancellationToken cancellationToken)
    {
        if (workspace() is not { } current)
        {
            return;
        }

        var choice = await context.Window.ShowMessageAsync(
            new MessageOptions($"Delete the shelveset {shelveset.Name}?", ["Delete", "Cancel"])
            {
                Title = "Delete Shelveset",
                Detail = "Its changes are lost.",
                Severity = NotificationSeverity.Warning,
                DefaultButton = "Cancel",
            },
            cancellationToken).ConfigureAwait(false);
        if (choice != "Delete")
        {
            return;
        }

        await current.Tf.DeleteShelvesetAsync(current.Root, shelveset, cancellationToken).ConfigureAwait(false);
        _shelveset = null;
        Current = Page.Shelvesets;
        await FindShelvesetsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Shelved files against the changesets they're based on, in the IDE's diff (<c>workbench.openDiff</c>).</summary>
    public async Task CompareShelvedAsync(IReadOnlyList<string> serverPaths, CancellationToken cancellationToken)
    {
        if (workspace() is not { } current || _shelveset is not { } shelveset)
        {
            return;
        }

        foreach (var change in _shelved.Where(c => c.ServerPath is { } server && serverPaths.Contains(server, StringComparer.OrdinalIgnoreCase)))
        {
            var server = change.ServerPath!;
            var name = server[(server.LastIndexOf('/') + 1)..];
            var before = change.Version is { } version && !change.IsNew
                ? await current.Tf.GetVersionTextAsync(current.Root, server, version, cancellationToken).ConfigureAwait(false)
                : string.Empty;
            var after = change.ChangeTypes.Contains("delete")
                ? string.Empty
                : await current.Tf.GetShelvedTextAsync(current.Root, shelveset, server, cancellationToken).ConfigureAwait(false);
            await context.Commands.ExecuteAsync(
                "workbench.openDiff",
                cancellationToken,
                LocalPathOf(current, change),
                change.Version is { } v ? $"{name};C{v.ToString(CultureInfo.InvariantCulture)}" : $"{name} (new)",
                before,
                $"{name} ({shelveset.Name})",
                after).ConfigureAwait(false);
        }
    }

    public TfShelveset? ShelvesetOf(string spec) => _shelvesets.FirstOrDefault(s => s.Spec == spec);

    private void SetComment(string? value)
    {
        lock (_lock)
        {
            _comment = value ?? string.Empty;
        }
    }

    private List<string> Selected(string table)
    {
        lock (_lock)
        {
            return _selected.GetValueOrDefault(table) is { } ids ? [.. Expand(table, ids)] : [];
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
            _generation++;
        }

        Render();
        await context.Window.ShowNotificationAsync(NotificationSeverity.Info, "TFVC: " + (done.Length > 0 ? done : "Checked in."), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task PromoteAsync(List<string> paths, CancellationToken cancellationToken)
    {
        if (paths.Count == 0)
        {
            await context.Window.ShowNotificationAsync(NotificationSeverity.Info, "TFVC: select the files to promote, or Promote All.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        await context.Commands.ExecuteAsync("tfvc.include", cancellationToken, ViewId, DetectedTable, paths.ToArray()).ConfigureAwait(false);
        if (workspace() is { Status.Detected.Count: 0 })
        {
            Show(Page.Pending);
        }
    }

    private async Task ShelveAsync(CancellationToken cancellationToken)
    {
        if (workspace() is not { } current)
        {
            return;
        }

        string name, comment;
        lock (_lock)
        {
            (name, comment) = (_shelveName.Trim(), _comment);
        }

        var included = current.IncludedChanges;
        if (name.Length == 0 || included.Count == 0)
        {
            await context.Window.ShowNotificationAsync(NotificationSeverity.Warning, name.Length == 0 ? "TFVC: name the shelveset." : "TFVC: there are no included changes to shelve.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        IReadOnlyList<string>? paths = current.ExcludedPending.Count == 0 ? null : [.. included.Select(c => c.LocalPath)];
        var done = await context.Window.WithProgressAsync($"Shelving {name}", (_, ct) => current.Tf.ShelveAsync(current.Root, name, comment, paths, _preserve, ct), cancellationToken: cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            _shelveName = string.Empty;
            if (!_preserve)
            {
                _comment = string.Empty;
            }

            _generation++;
        }

        await current.RefreshAsync(cancellationToken).ConfigureAwait(false);
        Show(Page.Pending);
        await context.Window.ShowNotificationAsync(NotificationSeverity.Info, "TFVC: " + (done.Length > 0 ? done : $"Shelved {name}."), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task FindShelvesetsAsync(CancellationToken cancellationToken)
    {
        if (workspace() is not { } current)
        {
            return;
        }

        _shelvesets = await current.Tf.GetShelvesetsAsync(current.Root, _owner, cancellationToken).ConfigureAwait(false);
        Show(Page.Shelvesets);
    }

    private ViewNode Build()
    {
        if (workspace() is not { } current)
        {
            return ViewNode.Stack(
                ViewNode.Heading("Pending Changes"),
                ViewNode.Label(problem() ?? "The open solution or folder isn't in a TFVC workspace.", "muted"),
                ViewNode.Row(ViewNode.Button("connect", "Connect to TFVC Workspace…", primary: true), ViewNode.Link("manageWorkspaces", "Manage Workspaces…")));
        }

        return Current switch
        {
            Page.Promote => PromotePage(current),
            Page.Shelve => ShelvePage(current),
            Page.Shelvesets => ShelvesetsPage(),
            Page.Shelveset when _shelveset is { } shelveset => ShelvesetPage(current, shelveset),
            _ => PendingPage(current),
        };
    }

    private ViewNode PendingPage(TfvcWorkspace current)
    {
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
            ViewNode.Row(ViewNode.Heading("Pending Changes"), ViewNode.Label(current.Info.Name, "muted")),
            ViewNode.Row(
                ViewNode.Button("checkIn", "Check In", primary: true) with { Disabled = included.Count == 0 },
                ViewNode.MenuButton("shelveMenu", "Shelve", ViewNode.Button("shelve", "Shelve…"), ViewNode.Button("findShelvesets", "Find Shelvesets")) with { Style = "link" },
                ViewNode.MenuButton(
                    "actions",
                    "Actions",
                    ViewNode.Button("getLatest", "Get Latest Version"),
                    ViewNode.Button("refresh", "Refresh"),
                    ViewNode.Separator(),
                    ViewNode.Button("undoAll", "Undo All…") with { Disabled = current.Status.Pending.Count == 0 },
                    ViewNode.Separator(),
                    ViewNode.Button("connect", "Connect to TFVC Workspace…"),
                    ViewNode.Button("manageWorkspaces", "Manage Workspaces…")) with { Style = "link" }),
            ViewNode.Heading("Comment"),
            ViewNode.TextArea("comment:" + Generation, comment, "Enter a check-in comment (Ctrl+Enter checks in)"),
            ViewNode.Heading($"Included Changes ({included.Count})"),
            ViewNode.Row(
                ViewNode.Link("excludeAll", "Exclude All") with { Disabled = included.Count == 0 },
                ViewNode.MenuButton("viewOptions", "View Options", ViewNode.Button("viewTree", "View as Tree"), ViewNode.Button("viewList", "View as List")) with { Style = "link" }),
        ];
        children.Add(included.Count > 0 ? Tree(IncludedTable, included, current) : ViewNode.Label("No included changes.", "muted"));
        children.Add(ViewNode.Heading($"Excluded Changes ({excluded.Count})"));
        List<ViewNode> links = [ViewNode.Link("includeAll", "Include All") with { Disabled = excluded.Count == 0 }];
        if (detected.Count > 0)
        {
            var adds = detected.Count(c => !c.ChangeTypes.Contains("delete"));
            var deletes = detected.Count - adds;
            var text = string.Join(", ", new[] { adds > 0 ? $"{adds} add(s)" : null, deletes > 0 ? $"{deletes} delete(s)" : null }.OfType<string>());
            links.Add(ViewNode.Link("detected", $"Detected: {text}"));
        }

        children.Add(ViewNode.Row([.. links]));
        if (excluded.Count > 0)
        {
            children.Add(Tree(ExcludedTable, excluded, current));
        }

        return ViewNode.Stack([.. children]);
    }

    private ViewNode PromotePage(TfvcWorkspace current)
    {
        var detected = current.Status.Detected;
        return ViewNode.Stack(
            ViewNode.Heading("Promote Candidate Changes"),
            ViewNode.Label("Files tf found on disk that aren't pending changes yet: select the ones to add (or, for missing files, delete), then Promote.", "muted"),
            detected.Count > 0 ? Tree(DetectedTable, detected, current) : ViewNode.Label("No detected changes.", "muted"),
            ViewNode.Row(
                ViewNode.Button("promote", "Promote", primary: true) with { Disabled = detected.Count == 0 },
                ViewNode.Button("promoteAll", "Promote All") with { Disabled = detected.Count == 0 },
                ViewNode.Link("back", "Back to Pending Changes")));
    }

    private ViewNode ShelvePage(TfvcWorkspace current)
    {
        var included = current.IncludedChanges;
        string name, comment;
        lock (_lock)
        {
            (name, comment) = (_shelveName, _comment);
        }

        return ViewNode.Stack(
            ViewNode.Row(ViewNode.Heading("Shelve"), ViewNode.Label(current.Info.Name, "muted")),
            ViewNode.Label("Shelveset name"),
            ViewNode.TextBox("shelveName:" + Generation, name, "Shelveset name"),
            ViewNode.Label("Comment"),
            ViewNode.TextArea("shelveComment:" + Generation, comment, "Enter a comment"),
            ViewNode.CheckBox("preserve", "Preserve pending changes locally", _preserve),
            ViewNode.Heading($"Included Changes ({included.Count})"),
            included.Count > 0 ? Tree("toShelve", included, current) : ViewNode.Label("No included changes.", "muted"),
            ViewNode.Row(
                ViewNode.Button("doShelve", "Shelve", primary: true) with { Disabled = included.Count == 0 },
                ViewNode.Link("back", "Cancel")));
    }

    private ViewNode ShelvesetsPage()
    {
        var shelvesets = _shelvesets;
        return ViewNode.Stack(
            ViewNode.Heading("Find Shelvesets"),
            ViewNode.Row(ViewNode.TextBox("owner", _owner, "Owner (empty: you, *: everyone)"), ViewNode.Button("find", "Find")),
            shelvesets.Count > 0
                ? ViewNode.Tree(ShelvesetsTable, [.. shelvesets.Select(s => ViewNode.TreeItem(s.Spec, s.Name) with
                {
                    Icon = "archive",
                    Description = s.Comment is { Length: > 0 } c ? $"{s.Owner} · {c}" : s.Owner,
                    Context = "shelveset",
                })])
                : ViewNode.Label("No shelvesets.", "muted"),
            ViewNode.Link("back", "Back to Pending Changes"));
    }

    private ViewNode ShelvesetPage(TfvcWorkspace current, TfShelveset shelveset)
    {
        var changes = _shelved;
        var byFolder = changes.GroupBy(c => ServerFolder(c.ServerPath)).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
        return ViewNode.Stack(
            ViewNode.Heading(shelveset.Name),
            ViewNode.Label(shelveset.Owner, "muted"),
            ViewNode.Label(shelveset.Comment ?? "(no comment)"),
            ViewNode.Row(
                ViewNode.Button("unshelve", "Unshelve", primary: true),
                ViewNode.Button("deleteShelveset", "Delete…"),
                ViewNode.Link("backToShelvesets", "Back to Shelvesets"),
                ViewNode.Link("back", "Back to Pending Changes")),
            ViewNode.Heading($"Changes ({changes.Count})"),
            ViewNode.Tree(ShelvedTable, [.. byFolder.Select(g => ViewNode.TreeItem(FolderPrefix + g.Key, g.Key, [.. g.OrderBy(c => c.ServerPath, StringComparer.OrdinalIgnoreCase).Select(c =>
                ViewNode.TreeItem(c.ServerPath!, Name(c.ServerPath!)) with { Icon = "file:" + Name(c.ServerPath!), Description = Kinds(c), Context = c.IsNew ? "new" : "changed" })]) with
            {
                Icon = "folder:" + Name(g.Key),
                Context = "folder",
            })]) with { MultiSelect = true });

        static string Name(string path) => path[(path.TrimEnd('/').LastIndexOf('/') + 1)..];
    }

    /// <summary>
    /// Changes as a tree: a folder (its path, as the classic IDE shows it) over its files, or with View as List the files
    /// alone, their folders as descriptions. A file's description is its change unless it's an edit.
    /// </summary>
    private ViewNode Tree(string id, IReadOnlyList<TfChange> changes, TfvcWorkspace current)
    {
        List<string> selected;
        lock (_lock)
        {
            selected = _selected.GetValueOrDefault(id) ?? [];
        }

        ViewNode File(TfChange c, bool withFolder) => ViewNode.TreeItem(c.LocalPath, Path.GetFileName(c.LocalPath)) with
        {
            Icon = "file:" + Path.GetFileName(c.LocalPath),
            Description = string.Join(" ", new[] { c.ChangeTypes is ["edit"] ? null : Kinds(c), withFolder ? Relative(current.Root, FolderOf(c)) : null }.OfType<string>()),
            Context = c.IsNew || c.ChangeTypes is ["add"] ? "new" : "changed",
        };

        var ordered = changes.OrderBy(c => c.LocalPath, StringComparer.OrdinalIgnoreCase).ToList();
        ViewNode[] items = _list
            ? [.. ordered.Select(c => File(c, withFolder: true))]
            : [.. ordered.GroupBy(FolderOf, StringComparer.OrdinalIgnoreCase).Select(g => ViewNode.TreeItem(FolderPrefix + g.Key, g.Key, [.. g.Select(c => File(c, withFolder: false))]) with
            {
                Icon = "folder:" + Path.GetFileName(g.Key),
                Context = "folder",
            })];
        return ViewNode.Tree(id, items) with { MultiSelect = true, Value = string.Join('\n', selected) };
    }

    /// <summary>A table's changes: the window's lists, or a shelveset's (their ids are server paths).</summary>
    private IReadOnlyList<TfChange> Changes(string table) =>
        table == ShelvedTable ? _shelved
        : workspace() is not { } current ? []
        : table switch
        {
            IncludedTable => current.IncludedChanges,
            ExcludedTable => current.ExcludedPending,
            DetectedTable => current.Status.Detected,
            _ => [],
        };

    private static string Key(string table, TfChange change) => table == ShelvedTable ? change.ServerPath ?? change.LocalPath : change.LocalPath;

    private static string FolderOf(TfChange change) => change.LocalPath.Length > 0 ? Path.GetDirectoryName(change.LocalPath) ?? string.Empty : ServerFolder(change.ServerPath);

    private static string ServerFolder(string? serverPath) => serverPath is null ? string.Empty : serverPath[..Math.Max(serverPath.LastIndexOf('/'), 1)];

    private static string Kinds(TfChange change) => "[" + string.Join(", ", change.ChangeTypes) + "]";

    private static string Relative(string root, string folder) => Path.GetRelativePath(root, folder) is "." ? string.Empty : Path.GetRelativePath(root, folder);

    /// <summary>Where a shelved file goes in this workspace (its working folder's mapping), for the diff's name and colors.</summary>
    private static string LocalPathOf(TfvcWorkspace current, TfChange change)
    {
        if (change.LocalPath.Length > 0 || change.ServerPath is not { } server)
        {
            return change.LocalPath;
        }

        var mapping = current.Info.Mappings.Where(m => server.StartsWith(m.ServerPath.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)).MaxBy(m => m.ServerPath.Length);
        return mapping is null
            ? Path.Combine(current.Root, server[(server.LastIndexOf('/') + 1)..])
            : Path.Combine(mapping.LocalPath, server[(mapping.ServerPath.TrimEnd('/').Length + 1)..].Replace('/', Path.DirectorySeparatorChar));
    }
}
