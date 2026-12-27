using System.Globalization;
using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// The Source Control Explorer, as the classic IDE's, in a document tab (plugin API 1.7.0).
/// <list type="bullet">
/// <item>A toolbar of the daily actions, the workspace and the source location.</item>
/// <item>The server's folders as a tree, each read (<c>tf dir</c>) when it's first expanded and kept until Refresh.</item>
/// <item>The selected folder's items with their pending changes (everyone's), whether the workspace has their latest
/// version, and their last check-in.</item>
/// </list>
/// The items come in two steps: their names at once, then their properties (<c>tf properties</c>) and pending changes
/// (<c>tf status -user:*</c>), without waiting for the workspace's other commands. The items' rows are their server paths,
/// with a row menu (<c>view/row</c>, <c>viewRowContext</c> <c>file</c> or <c>folder</c>) whose commands are
/// <c>tfvc.sce.*</c>, as the toolbar's buttons.
/// </summary>
internal sealed partial class SourceControlExplorer(IPluginContext context, ITfvcHost host, IOutputChannel output)
{
    /// <summary>The document's view id: the <c>view</c> context key of its row menus.</summary>
    public const string ViewId = "tfvc.sourceControlExplorer";

    public const string FoldersTree = "folders";
    public const string ItemsTable = "items";
    public const string Root = "$/";

    /// <summary>The actions of the toolbar and the row menu: <c>tfvc.sce.&lt;action&gt;</c>.</summary>
    internal static readonly string[] Actions =
    [
        "open", "getLatest", "getSpecificVersion", "checkOut", "checkIn", "undo", "compare", "history", "map", "rename",
        "delete", "cloak", "decloak", "properties", "newFolder", "addItems",
        "branch", "merge", "hierarchy",
    ];

    private readonly Lock _lock = new();
    private readonly Dictionary<string, IReadOnlyList<TfItem>> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyDictionary<string, TfProperties>> _properties = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ILookup<string, TfChange>> _changes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The folders whose read failed because tf isn't signed in: their error offers the sign-in.</summary>
    private readonly HashSet<string> _signIn = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase) { Root };
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private string? _current;
    private List<string> _rows = [];
    private List<string> _selected = [];
    private CancellationTokenSource? _details;

    /// <summary>Whether the document is open.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>The folder whose items are shown.</summary>
    public string? Current => _current;

    private TfvcWorkspace? Workspace => host.Workspace;

    /// <summary>Opens the document (or brings it to the front) at <paramref name="serverPath"/>, else where it was, else at the open solution's working folder.</summary>
    public async Task ShowAsync(string? serverPath, CancellationToken cancellationToken)
    {
        IsOpen = true;
        Render();
        await context.Window.ShowViewDocumentAsync(new ViewDocumentOptions(ViewId, "Source Control Explorer") { Icon = "repository", Tooltip = Workspace?.Info.Collection }, cancellationToken).ConfigureAwait(false);
        var folder = serverPath ?? _current ?? StartFolder();
        if (folder is not null)
        {
            await NavigateAsync(folder, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The current workspace changed: what the server has stays, what the workspace has is read again.</summary>
    public void OnWorkspaceChanged()
    {
        lock (_lock)
        {
            _properties.Clear();
            _changes.Clear();
        }

        if (IsOpen && _current is { } current)
        {
            host.Track(LoadDetailsAsync(current, CancellationToken.None));
        }

        Render();
    }

    /// <summary>Draws the document again, when it's open.</summary>
    public void Render()
    {
        if (!IsOpen)
        {
            return;
        }

        ViewNode view;
        lock (_lock)
        {
            view = ViewNodes.Disable(Build(), _running);
        }

        context.Window.SetView(ViewId, host.Activity.Text is { } running ? ViewNodes.WithBusyBar(view, running) : view);
    }

    public async Task OnEventAsync(ViewEvent e, CancellationToken cancellationToken)
    {
        if (e.Kind == "click")
        {
            lock (_lock)
            {
                if (!_running.Add(e.ElementId))
                {
                    return;
                }
            }

            Render();
            try
            {
                await HandleAsync(e, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_lock)
                {
                    _running.Remove(e.ElementId);
                }

                Render();
            }

            return;
        }

        await HandleAsync(e, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleAsync(ViewEvent e, CancellationToken cancellationToken)
    {
        switch (e.ElementId, e.Kind)
        {
            case (ViewId, "close"):
                IsOpen = false;
                break;
            case ("refresh", "click"):
                await RefreshAsync(cancellationToken).ConfigureAwait(false);
                break;
            case ("signIn", "click"):
                if (await host.SignInAsync(cancellationToken).ConfigureAwait(false))
                {
                    await RefreshAsync(cancellationToken).ConfigureAwait(false);
                }

                break;
            case ("connect", "click"):
                await context.Commands.ExecuteAsync("tfvc.connect", cancellationToken).ConfigureAwait(false);
                break;
            case ("workspace", "change") when e.Value is { Length: > 0 } name && name != Workspace?.Info.Name:
                await host.SwitchWorkspaceAsync(name, cancellationToken).ConfigureAwait(false);
                break;
            case ("location", "change") when e.Value?.Trim() is { } location && location.StartsWith('$'):
                await NavigateAsync(Normalize(location), cancellationToken).ConfigureAwait(false);
                break;
            case (FoldersTree, "expand") when e.Value is { } folder:
                lock (_lock)
                {
                    _expanded.Add(folder);
                }

                await LoadFolderAsync(folder, cancellationToken).ConfigureAwait(false);
                break;
            case (FoldersTree, "collapse") when e.Value is { } folder:
                lock (_lock)
                {
                    _expanded.Remove(folder);
                }

                break;
            case (FoldersTree, "select") when e.Value?.Split('\n')[0] is { Length: > 0 } folder && folder != _current:
                await NavigateAsync(folder, cancellationToken, expand: false).ConfigureAwait(false);
                break;
            case (ItemsTable, "select"):
                lock (_lock)
                {
                    var rows = _rows;
                    IEnumerable<int> indexes = e.Value is { Length: > 0 } value
                        ? value.Split(',').Select(i => int.TryParse(i, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1)
                        : e.Row is { } row ? [row] : [];
                    _selected = [.. indexes.Where(i => i >= 0 && i < rows.Count).Select(i => rows[i])];
                }

                break;
            case (ItemsTable, "activate") when e.Row is { } row && row < _rows.Count:
                var item = _rows[row];
                if (IsFolder(item))
                {
                    await NavigateAsync(item, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await RunCommandAsync("open", [item], cancellationToken).ConfigureAwait(false);
                }

                break;
            case ("openLocal", "click") when LocalPathOf(_current) is { } local && Directory.Exists(local):
                await context.Commands.ExecuteAsync("workbench.openFolder", cancellationToken, local).ConfigureAwait(false);
                break;
            case (var action, "click") when Actions.Contains(action):
                await RunCommandAsync(action, Targets(action), cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Runs a toolbar button's action through its command (<c>tfvc.sce.&lt;action&gt;</c>), as the row menu does.</summary>
    private async Task RunCommandAsync(string action, IReadOnlyList<string> items, CancellationToken cancellationToken) =>
        await context.Commands.ExecuteAsync("tfvc.sce." + action, cancellationToken, ViewId, ItemsTable, items.ToArray()).ConfigureAwait(false);

    /// <summary>What a toolbar button acts on: the selected items, else the folder shown.</summary>
    private List<string> Targets(string action)
    {
        lock (_lock)
        {
            return action is "newFolder" or "addItems" || _selected.Count == 0
                ? _current is { } current ? [current] : []
                : [.. _selected];
        }
    }

    /// <summary>
    /// Shows a folder's items: their names first, then what the workspace and everyone else has of them. The tree shows the
    /// folder, expanded unless the user picked it there.
    /// </summary>
    public async Task NavigateAsync(string folder, CancellationToken cancellationToken, bool expand = true)
    {
        folder = Normalize(folder);
        CancellationTokenSource details;
        lock (_lock)
        {
            _current = folder;
            _selected = [];
            if (expand)
            {
                _expanded.Add(folder);
            }

            for (var parent = Parent(folder); parent is not null; parent = Parent(parent))
            {
                _expanded.Add(parent);
            }

            details = new CancellationTokenSource();
            Interlocked.Exchange(ref _details, details)?.Cancel();
        }

        Render();

        // The folder and the ones above it (for the tree), at once: reads of the server don't wait for each other.
        List<string> chain = [folder];
        for (var parent = Parent(folder); parent is not null; parent = Parent(parent))
        {
            chain.Add(parent);
        }

        await Task.WhenAll(chain.Select(f => LoadFolderAsync(f, cancellationToken))).ConfigureAwait(false);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, details.Token);
        await LoadDetailsAsync(folder, both.Token).ConfigureAwait(false);
    }

    /// <summary>Refresh: the folders and their items are read again, and the workspace's changes.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _items.Clear();
            _properties.Clear();
            _changes.Clear();
            _errors.Clear();
            _signIn.Clear();
        }

        if (Workspace is { } workspace)
        {
            await workspace.RefreshQuietlyAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_current is { } current)
        {
            await NavigateAsync(current, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reads a folder's items again after a change to them (a new folder, an add, a delete…).</summary>
    public async Task ReloadAsync(string folder, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _items.Remove(folder);
            _properties.Remove(folder);
            _changes.Remove(folder);
        }

        if (Workspace is { } workspace)
        {
            await workspace.RefreshQuietlyAsync(cancellationToken).ConfigureAwait(false);
        }

        await LoadFolderAsync(folder, cancellationToken).ConfigureAwait(false);
        await LoadDetailsAsync(folder, cancellationToken).ConfigureAwait(false);
    }

    private async Task LoadFolderAsync(string folder, CancellationToken cancellationToken)
    {
        if (Workspace is not { } workspace)
        {
            return;
        }

        lock (_lock)
        {
            if (_items.ContainsKey(folder))
            {
                return;
            }
        }

        try
        {
            var items = await workspace.Tf.GetItemsAsync(workspace.Info.Collection, folder, workspace.Root, cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                _items[folder] = items;
                _errors.Remove(folder);
                _signIn.Remove(folder);
            }
        }
        catch (TfException ex)
        {
            lock (_lock)
            {
                _errors[folder] = ex.Message;
                if (ex.SignIn)
                {
                    _signIn.Add(folder);
                }
                else
                {
                    _signIn.Remove(folder);
                }
            }
        }

        Render();
    }

    /// <summary>The folder's items' properties and pending changes, each as tf answers.</summary>
    private async Task LoadDetailsAsync(string folder, CancellationToken cancellationToken)
    {
        if (Workspace is not { } workspace)
        {
            return;
        }

        var items = folder.TrimEnd('/') + "/*";
        var properties = Task.Run(() => workspace.Tf.GetPropertiesAsync(workspace.Info.Collection, workspace.Info.Name, [items], workspace.Root, cancellationToken), cancellationToken);
        var changes = Task.Run(() => workspace.Tf.GetEveryonesChangesAsync(workspace.Info.Collection, [items], workspace.Root, cancellationToken), cancellationToken);
        try
        {
            var read = await properties.ConfigureAwait(false);
            lock (_lock)
            {
                _properties[folder] = read.GroupBy(p => p.ServerPath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            }

            Render();
        }
        catch (TfException ex)
        {
            output.AppendLine(ex.Message);
        }

        try
        {
            var read = await changes.ConfigureAwait(false);
            lock (_lock)
            {
                _changes[folder] = read.Where(c => c.ServerPath is not null).ToLookup(c => c.ServerPath!, StringComparer.OrdinalIgnoreCase);
            }

            Render();
        }
        catch (TfException ex)
        {
            output.AppendLine(ex.Message);
        }
    }

    private ViewNode Build()
    {
        if (Workspace is not { } workspace)
        {
            return ViewNode.Stack(
                ViewNode.Heading("Source Control Explorer"),
                ViewNode.Label(host.Problem ?? "The open solution or folder isn't in a TFVC workspace.", "muted"),
                ViewNode.Button("connect", "Connect to TFVC Workspace…", primary: true));
        }

        var current = _current;
        var toolbar = ViewNode.Toolbar(
            ViewNode.IconButton("refresh", "refresh", "Refresh"),
            ViewNode.Separator(),
            ViewNode.IconButton("newFolder", "folder", "New Folder…"),
            ViewNode.IconButton("addItems", "file-add", "Add Items to Folder…"),
            ViewNode.Separator(),
            ViewNode.IconButton("getLatest", "download", "Get Latest Version"),
            ViewNode.IconButton("checkOut", "edit", "Check Out for Edit"),
            ViewNode.IconButton("checkIn", "upload", "Check In Pending Changes…"),
            ViewNode.IconButton("undo", "undo", "Undo Pending Changes…"),
            ViewNode.Separator(),
            ViewNode.IconButton("compare", "compare", "Compare with Latest Version"),
            ViewNode.IconButton("history", "history", "View History"),
            ViewNode.Separator(),
            ViewNode.MenuButton(
                "branching",
                "Branching and Merging",
                ViewNode.Button("branch", "Branch…"),
                ViewNode.Button("merge", "Merge…"),
                ViewNode.Separator(),
                ViewNode.Button("hierarchy", "View Hierarchy…")),
            ViewNode.MenuButton(
                "advanced",
                "Advanced",
                ViewNode.Button("getSpecificVersion", "Get Specific Version…"),
                ViewNode.Button("map", "Map to Local Folder…"),
                ViewNode.Button("open", "Open"),
                ViewNode.Separator(),
                ViewNode.Button("rename", "Rename…"),
                ViewNode.Button("delete", "Delete…"),
                ViewNode.Separator(),
                ViewNode.Button("cloak", "Cloak"),
                ViewNode.Button("decloak", "Decloak"),
                ViewNode.Separator(),
                ViewNode.Button("properties", "Properties…")));
        var workspaces = host.Workspaces.Contains(workspace.Info.Name) ? host.Workspaces : [workspace.Info.Name, .. host.Workspaces];
        var location = ViewNode.Row(
            ViewNode.Label("Workspace:"),
            ViewNode.Dropdown("workspace", workspaces, workspace.Info.Name),
            ViewNode.Label("Source location:"),
            ViewNode.TextBox("location", current ?? Root, "$/"));
        var tree = ViewNode.Tree(FoldersTree, Folder(Root, workspace.Info.Collection ?? Root)) with { Fill = true, Value = current };
        return ViewNode.Stack(toolbar, location, ViewNode.Split("panes", tree, Items(workspace, current), 260));
    }

    /// <summary>A folder of the tree: its folders once read, else a lazy item that reads them when expanded.</summary>
    private ViewNode Folder(string path, string? text = null)
    {
        var name = text ?? NameOf(path);
        var item = ViewNode.TreeItem(path, name) with
        {
            Icon = path == Root ? "repository" : "folder:" + name,
            Expanded = _expanded.Contains(path),
            Context = "folder",
        };
        if (_errors.ContainsKey(path))
        {
            // Not a lazy item that says Loading… for ever: selecting this shows the folder and tf's error, and Refresh
            // reads it again.
            return item with { Children = [ViewNode.TreeItem(path + "\nerror", "Couldn't read this folder") with { Icon = "error" }] };
        }

        if (!_items.TryGetValue(path, out var items))
        {
            return item with { HasChildren = true };
        }

        return item with { Children = [.. items.Where(i => i.IsFolder).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Select(i => Folder(i.ServerPath))] };
    }

    /// <summary>
    /// tf's date (English: tf.exe runs in English, "Friday, November 27, 2026 11:40:05 AM") as a short date and time in the
    /// user's format, as the classic IDE shows it; tf's text when it isn't one. The invariant culture reads it: it has the
    /// English names, and the IDE runs plugins in globalization-invariant mode, where no other culture can be looked up.
    /// </summary>
    internal static string ShortDate(string? text) =>
        text is null ? string.Empty
        : DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var date) ? date.ToString("g", CultureInfo.CurrentCulture)
        : text;

    /// <summary>The right pane: the folder's local path over its items.</summary>
    private ViewNode Items(TfvcWorkspace workspace, string? folder)
    {
        if (folder is null)
        {
            return ViewNode.Label("Select a folder.", "muted");
        }

        var local = workspace.LocalPathOf(folder);
        var cloaked = workspace.Info.Cloaked.Any(c => IsUnder(folder, c));
        var header = ViewNode.Row(
            ViewNode.Label("Local Path:"),
            cloaked ? ViewNode.Label("Cloaked", "muted")
            : local is null ? ViewNode.Link("map", "Not mapped")
            : ViewNode.Link("openLocal", local));
        if (_errors.TryGetValue(folder, out var error))
        {
            return _signIn.Contains(folder)
                ? ViewNode.Stack(header, ViewNode.Label(error, "error"), ViewNode.Link("signIn", TfSignIn.SignInInTerminal))
                : ViewNode.Stack(header, ViewNode.Label(error, "error"));
        }

        if (!_items.TryGetValue(folder, out var items))
        {
            return ViewNode.Stack(header, ViewNode.Progress("Reading " + folder)) with { Fill = true };
        }

        var properties = _properties.GetValueOrDefault(folder);
        var changes = _changes.GetValueOrDefault(folder);

        // A pending add (or a rename's new name) isn't on the server yet: the workspace's changes show it.
        var listed = items.Select(i => i.ServerPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = workspace.Status.Pending
            .Where(c => c.ServerPath is { } server && !listed.Contains(server) && string.Equals(Parent(server), folder, StringComparison.OrdinalIgnoreCase))
            .Select(c => new TfItem(c.ServerPath!, Directory.Exists(c.LocalPath)));
        var all = items.Concat(added).OrderBy(i => !i.IsFolder).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();

        List<IReadOnlyList<string>> rows = [];
        foreach (var item in all)
        {
            var mine = workspace.Status.Pending.FirstOrDefault(c => string.Equals(c.ServerPath, item.ServerPath, StringComparison.OrdinalIgnoreCase));
            var theirs = changes?[item.ServerPath].ToList() ?? [];
            var kinds = theirs.SelectMany(c => c.ChangeTypes).Concat(mine?.ChangeTypes ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var users = theirs.Select(c => c.Owner).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var property = properties?.GetValueOrDefault(item.ServerPath);
            rows.Add(
            [
                item.Name,
                string.Join(", ", kinds),
                users.Count switch { 0 => string.Empty, 1 => users[0], _ => $"{users[0]} (+{users.Count - 1})" },
                cloaked ? "Cloaked" : property?.Latest ?? (mine is { IsNew: true } ? "Yes" : string.Empty),
                ShortDate(property?.LastModified),
            ]);
        }

        _rows = [.. all.Select(i => i.ServerPath)];
        var selected = _selected.Select(s => _rows.IndexOf(s)).Where(i => i >= 0).Select(i => i.ToString(CultureInfo.InvariantCulture));
        var table = ViewNode.Table(ItemsTable, ["Name", "Pending Change", "User", "Latest", "Last Check-in"], rows) with
        {
            RowIds = _rows,
            RowContexts = [.. all.Select(i => i.IsFolder ? "folder" : "file")],
            RowIcons = [.. all.Select(i => (i.IsFolder ? "folder:" : "file:") + i.Name)],
            ColumnWidths = [0, 110, 120, 120, 160],
            MultiSelect = true,
            Fill = true,
            Value = string.Join(',', selected),
        };
        return ViewNode.Stack(header, all.Count == 0 ? ViewNode.Label("This folder is empty.", "muted") : table) with { Fill = all.Count > 0 };
    }

    /// <summary>The folder the explorer opens at: the open solution's working folder's server folder.</summary>
    private string? StartFolder() =>
        Workspace is not { } workspace ? null
        : workspace.Info.Mappings.Where(m => TfvcWorkspace.IsUnder(workspace.Root, m.LocalPath)).MaxBy(m => m.LocalPath.Length)?.ServerPath
            ?? workspace.Info.Mappings[0].ServerPath;

    private string? LocalPathOf(string? serverPath) => serverPath is null ? null : Workspace?.LocalPathOf(serverPath);

    /// <summary>Whether an item is a folder, as the server (or the workspace's pending add) says.</summary>
    public bool IsFolder(string serverPath)
    {
        if (serverPath == Root)
        {
            return true;
        }

        lock (_lock)
        {
            if (Parent(serverPath) is { } parent && _items.TryGetValue(parent, out var items) && items.FirstOrDefault(i => string.Equals(i.ServerPath, serverPath, StringComparison.OrdinalIgnoreCase)) is { } item)
            {
                return item.IsFolder;
            }
        }

        return LocalPathOf(serverPath) is { } local && Directory.Exists(local);
    }

    /// <summary>The server folder an item is in; null for <c>$/</c>.</summary>
    public static string? Parent(string serverPath)
    {
        var path = serverPath.TrimEnd('/');
        if (path is "$" or "")
        {
            return null;
        }

        var slash = path.LastIndexOf('/');
        return slash <= 1 ? Root : path[..slash];
    }

    public static string NameOf(string serverPath) => serverPath.TrimEnd('/') is var path && path.LastIndexOf('/') is >= 0 and var slash ? path[(slash + 1)..] : serverPath;

    public static bool IsUnder(string serverPath, string folder) =>
        string.Equals(serverPath.TrimEnd('/'), folder.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
        || serverPath.StartsWith(folder.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>$/Contoso/Main/</c> as <c>$/Contoso/Main</c>, and <c>$</c> as <c>$/</c>.</summary>
    public static string Normalize(string serverPath)
    {
        var path = serverPath.Trim().Replace('\\', '/').TrimEnd('/');
        return path is "$" or "" ? Root : path;
    }
}
