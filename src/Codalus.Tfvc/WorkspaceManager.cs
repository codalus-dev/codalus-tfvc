using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// Manage Workspaces (plugin API 1.6.0), as the classic IDE's: the user's workspaces on a collection (on this computer, or
/// on every one), and Add…, Edit… and Remove. Edit Workspace changes the name, the comment and the working folders, each
/// added or edited in a dialog of its own with the server folders to browse and the OS's folder picker; nothing reaches tf
/// until OK.
/// </summary>
internal sealed class WorkspaceManager(IPluginContext context)
{
    private readonly TfSignIn _signIn = new(context);

    public const string ManageId = "tfvc.workspaces";
    public const string EditId = "tfvc.editWorkspace";
    public const string FolderId = "tfvc.workingFolder";
    public const string BrowseId = "tfvc.browseServerFolder";
    public const string Close = "close";
    public const string Remove = "Remove";
    public const string Active = "Active";
    public const string Cloaked = "Cloaked";
    public const string Local = "Local";
    public const string Server = "Server";
    public const string Up = "..";

    /// <summary>Shows Manage Workspaces; true when it changed a workspace (the open folder's may be among them).</summary>
    public async Task<bool> ManageAsync(TfClient tf, string collection, CancellationToken cancellationToken)
    {
        var changed = false;
        var everywhere = false;
        var rows = await tf.GetWorkspaceRowsAsync(collection, everywhere, cancellationToken).ConfigureAwait(false);
        int? selected = null;
        string? error = null;

        ViewNode Content() => ViewNode.Stack(
        [
            ViewNode.Label(collection, "muted"),
            ViewNode.CheckBox("remote", "Show remote workspaces", everywhere),
            rows.Count == 0
                ? ViewNode.Label("No workspaces.", "muted")
                : ViewNode.Table("workspaces", ["Name", "Computer", "Owner", "Comment"], [.. rows.Select(r => (IReadOnlyList<string>)[r.Name, r.Computer, r.Owner, r.Comment])])
                    with { RowIds = [.. rows.Select(r => r.Name + "@" + r.Computer)] },
            ViewNode.Row(ViewNode.Button("add", "Add…"), ViewNode.Button("edit", "Edit…"), ViewNode.Button("remove", Remove)),
            .. Error(error),
        ]);

        void Show(string? message = null)
        {
            error = message;
            context.Window.SetView(ManageId, Content());
        }

        async Task ReloadAsync()
        {
            rows = await tf.GetWorkspaceRowsAsync(collection, everywhere, cancellationToken).ConfigureAwait(false);
            selected = null;
            Show();
        }

        TfWorkspaceRow? Selected() => selected is int row && row < rows.Count ? rows[row] : null;

        using var events = context.Window.OnViewEvent(ManageId, async (e, _) =>
        {
            try
            {
                switch (e.ElementId, e.Kind)
                {
                    case ("remote", "change"):
                        everywhere = e.Value == "true";
                        await ReloadAsync().ConfigureAwait(false);
                        break;
                    case ("workspaces", "select"):
                        selected = e.Row is >= 0 ? e.Row : null;
                        break;
                    case ("workspaces", "activate") or ("edit", "click"):
                        if (Selected() is { } edited && await EditAsync(tf, collection, edited, [.. rows.Select(r => r.Name)], cancellationToken).ConfigureAwait(false))
                        {
                            changed = true;
                            await ReloadAsync().ConfigureAwait(false);
                        }

                        break;
                    case ("add", "click"):
                        if (await EditAsync(tf, collection, null, [.. rows.Select(r => r.Name)], cancellationToken).ConfigureAwait(false))
                        {
                            changed = true;
                            await ReloadAsync().ConfigureAwait(false);
                        }

                        break;
                    case ("remove", "click") when Selected() is { } removed:
                        var answer = await context.Window.ShowMessageAsync(
                            new MessageOptions($"Remove the workspace {removed.Name}?", [Remove, "Cancel"])
                            {
                                Title = "Remove Workspace",
                                Detail = "Its pending changes are lost. Its files stay on disk.",
                                Severity = NotificationSeverity.Warning,
                                DefaultButton = "Cancel",
                            },
                            cancellationToken).ConfigureAwait(false);
                        if (answer == Remove)
                        {
                            await tf.DeleteWorkspaceAsync(collection, removed.Name, cancellationToken).ConfigureAwait(false);
                            changed = true;
                            await ReloadAsync().ConfigureAwait(false);
                        }

                        break;
                }
            }
            catch (TfException ex) when (ex.SignIn)
            {
                try
                {
                    if (await _signIn.SignInAsync(tf, collection, "Manage Workspaces", "the list is read again when it's done.", cancellationToken).ConfigureAwait(false))
                    {
                        await ReloadAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        Show(ex.Message);
                    }
                }
                catch (TfException again)
                {
                    Show(again.Message);
                }
            }
            catch (TfException ex)
            {
                Show(ex.Message);
            }
        });
        await context.Window.ShowDialogAsync(
            new DialogOptions(ManageId, "Manage Workspaces", Content()) { Buttons = [new DialogButton(Close, "Close") { IsDefault = true, IsCancel = true }], Width = 680 },
            cancellationToken).ConfigureAwait(false);
        return changed;
    }

    /// <summary>Add Workspace (<paramref name="existing"/> null) or Edit Workspace; true when tf changed it.</summary>
    internal async Task<bool> EditAsync(TfClient tf, string collection, TfWorkspaceRow? existing, IReadOnlyList<string> taken, CancellationToken cancellationToken)
    {
        // What the server has now: OK applies the difference, and after a failure it applies what's left.
        var name = existing?.Name;
        var comment = existing?.Comment ?? string.Empty;
        var current = existing is null ? [] : (await tf.GetWorkingFoldersAsync(collection, existing.Name, cancellationToken).ConfigureAwait(false)).ToList();
        var folders = current.ToList();
        var applied = false;
        int? selected = null;
        string? error = null;

        ViewNode Content() => ViewNode.Stack(
        [
            ViewNode.Label("Name:"),
            ViewNode.TextBox("name", existing?.Name ?? WorkspaceConnector.UniqueName(Environment.MachineName, taken)),
            .. existing is null ? Array.Empty<ViewNode>() : [ViewNode.Label($"Owner: {existing.Owner}    Computer: {existing.Computer}", "muted")],
            .. existing is null ? [ViewNode.Label("Location:"), ViewNode.Dropdown("location", [Local, Server], Local)] : Array.Empty<ViewNode>(),
            ViewNode.Label("Comment:"),
            ViewNode.TextBox("comment", existing?.Comment ?? string.Empty),
            ViewNode.Label("Working folders:"),
            folders.Count == 0
                ? ViewNode.Label("No working folders.", "muted")
                : ViewNode.Table("folders", ["Status", "Source Control Folder", "Local Folder"], [.. folders.Select(f => (IReadOnlyList<string>)[f.Cloaked ? Cloaked : Active, f.ServerPath, f.LocalPath])])
                    with { RowIds = [.. folders.Select(f => f.ServerPath)] },
            ViewNode.Row(ViewNode.Button("addFolder", "Add…"), ViewNode.Button("editFolder", "Edit…"), ViewNode.Button("removeFolder", Remove)),
            .. Error(error),
        ]);

        void Show(string? message = null)
        {
            error = message;
            context.Window.SetView(EditId, Content());
        }

        using var events = context.Window.OnViewEvent(EditId, async (e, _) =>
        {
            switch (e.ElementId, e.Kind)
            {
                case ("folders", "select"):
                    selected = e.Row is >= 0 ? e.Row : null;
                    break;
                case ("addFolder", "click"):
                    if (await FolderAsync(tf, collection, null, cancellationToken).ConfigureAwait(false) is { } added)
                    {
                        folders.RemoveAll(f => f.ServerPath == added.ServerPath);
                        folders.Add(added);
                        selected = null;
                        Show();
                    }

                    break;
                case ("folders", "activate") or ("editFolder", "click") when selected is int row && row < folders.Count:
                    if (await FolderAsync(tf, collection, folders[row], cancellationToken).ConfigureAwait(false) is { } edited)
                    {
                        folders[row] = edited;
                        Show();
                    }

                    break;
                case ("removeFolder", "click") when selected is int row && row < folders.Count:
                    folders.RemoveAt(row);
                    selected = null;
                    Show();
                    break;
            }
        });

        var result = await context.Window.ShowDialogAsync(
            new DialogOptions(EditId, existing is null ? "Add Workspace" : "Edit Workspace", Content())
            {
                Width = 680,
                OnButton = async (r, token) =>
                {
                    var newName = r.Value("name")?.Trim() ?? string.Empty;
                    if (newName.Length == 0)
                    {
                        Show("A workspace needs a name.");
                        return false;
                    }

                    var newComment = r.Value("comment") ?? string.Empty;
                    try
                    {
                        if (name is null)
                        {
                            await tf.CreateWorkspaceAsync(collection, newName, r.Value("location") != Server, token, newComment).ConfigureAwait(false);
                            (name, comment, applied) = (newName, newComment, true);
                        }
                        else if (newName != name || newComment != comment)
                        {
                            await tf.EditWorkspaceAsync(collection, name, newName != name ? newName : null, newComment != comment ? newComment : null, token).ConfigureAwait(false);
                            (name, comment, applied) = (newName, newComment, true);
                        }

                        foreach (var removed in current.Except(folders).ToList())
                        {
                            await tf.RemoveWorkingFolderAsync(collection, name, removed, token).ConfigureAwait(false);
                            current.Remove(removed);
                            applied = true;
                        }

                        foreach (var added in folders.Except(current).ToList())
                        {
                            if (!added.Cloaked)
                            {
                                Directory.CreateDirectory(added.LocalPath);
                            }

                            await tf.AddWorkingFolderAsync(collection, name, added, token).ConfigureAwait(false);
                            current.Add(added);
                            applied = true;
                        }

                        return true;
                    }
                    catch (Exception ex) when (ex is TfException or IOException or UnauthorizedAccessException)
                    {
                        Show(ex.Message);
                        return false;
                    }
                },
            },
            cancellationToken).ConfigureAwait(false);
        return result.Button is not null || applied;
    }

    /// <summary>Add Working Folder or Edit Working Folder: the folder, or null when cancelled.</summary>
    internal async Task<TfWorkingFolder?> FolderAsync(TfClient tf, string collection, TfWorkingFolder? existing, CancellationToken cancellationToken)
    {
        var server = existing?.ServerPath ?? "$/";
        var local = existing?.LocalPath ?? string.Empty;
        string? error = null;

        ViewNode Content() => ViewNode.Stack(
        [
            ViewNode.Label("Status:"),
            ViewNode.Dropdown("status", [Active, Cloaked], existing?.Cloaked == true ? Cloaked : Active),
            ViewNode.Label("Source control folder:"),
            ViewNode.Row(ViewNode.TextBox("server", server), ViewNode.Button("browseServer", "Browse…")),
            ViewNode.Label("Local folder:"),
            ViewNode.Row(ViewNode.TextBox("local", local), ViewNode.Button("browseLocal", "Browse…")),
            .. Error(error),
        ]);

        void Show(string? message = null)
        {
            error = message;
            context.Window.SetView(FolderId, Content());
        }

        using var events = context.Window.OnViewEvent(FolderId, async (e, _) =>
        {
            switch (e.ElementId, e.Kind)
            {
                case ("server", "change"):
                    server = e.Value ?? string.Empty;
                    break;
                case ("local", "change"):
                    local = e.Value ?? string.Empty;
                    break;
                case ("browseServer", "click"):
                    try
                    {
                        if (await BrowseAsync(tf, collection, server, cancellationToken).ConfigureAwait(false) is { } browsed)
                        {
                            server = browsed;
                            Show();
                        }
                    }
                    catch (TfException ex)
                    {
                        Show(ex.Message);
                    }

                    break;
                case ("browseLocal", "click"):
                    if (await context.Window.PickFolderAsync("Local Folder", local.Length > 0 ? local : null, cancellationToken).ConfigureAwait(false) is { } picked)
                    {
                        local = picked;
                        Show();
                    }

                    break;
            }
        });

        TfWorkingFolder? folder = null;
        var result = await context.Window.ShowDialogAsync(
            new DialogOptions(FolderId, existing is null ? "Add Working Folder" : "Edit Working Folder", Content())
            {
                OnButton = (r, _) =>
                {
                    var serverPath = (r.Value("server") ?? string.Empty).Trim();
                    var cloaked = r.Value("status") == Cloaked;
                    var localPath = (r.Value("local") ?? string.Empty).Trim();
                    if (!serverPath.StartsWith("$/", StringComparison.Ordinal))
                    {
                        Show("The source control folder starts with $/.");
                        return Task.FromResult(false);
                    }

                    if (!cloaked && !Path.IsPathFullyQualified(localPath))
                    {
                        Show("The local folder is a full path.");
                        return Task.FromResult(false);
                    }

                    folder = new TfWorkingFolder(
                        serverPath.Length > 2 ? serverPath.TrimEnd('/') : serverPath,
                        cloaked ? string.Empty : Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath)),
                        cloaked);
                    return Task.FromResult(true);
                },
            },
            cancellationToken).ConfigureAwait(false);
        return result.Button is null ? null : folder;
    }

    /// <summary>Browse for Folder: the server's folders level by level; the folder chosen, or null when cancelled.</summary>
    internal async Task<string?> BrowseAsync(TfClient tf, string collection, string start, CancellationToken cancellationToken)
    {
        var path = start.StartsWith("$/", StringComparison.Ordinal) && start.Length > 2 ? start.TrimEnd('/') : "$/";
        IReadOnlyList<string> folders;
        try
        {
            folders = await tf.GetFoldersAsync(collection, path, cancellationToken).ConfigureAwait(false);
        }
        catch (TfException) when (path != "$/")
        {
            // A folder that isn't there (yet): start at the team projects.
            path = "$/";
            folders = await tf.GetFoldersAsync(collection, path, cancellationToken).ConfigureAwait(false);
        }

        string? selected = null;
        string? error = null;

        ViewNode Content() => ViewNode.Stack(
        [
            ViewNode.Label(path, "muted"),
            ViewNode.Tree(
                "folders",
                [
                    .. path == "$/" ? Array.Empty<ViewNode>() : [ViewNode.TreeItem(Up, Up) with { Icon = "folder" }],
                    .. folders.Select(f => ViewNode.TreeItem(Child(path, f), f) with { Icon = "folder" }),
                ]),
            ViewNode.Label(path == "$/" ? "Double-click a team project to open it." : "Double-click a folder to open it; OK takes the selected one, or this one.", "muted"),
            .. Error(error),
        ]);

        using var events = context.Window.OnViewEvent(BrowseId, async (e, _) =>
        {
            switch (e.ElementId, e.Kind)
            {
                case ("folders", "select"):
                    selected = e.Value is { Length: > 0 } value && value != Up ? value.Split('\n')[0] : null;
                    break;
                case ("folders", "activate") when e.Value is { Length: > 0 } item:
                    var next = item == Up ? Parent(path) : item;
                    try
                    {
                        folders = await tf.GetFoldersAsync(collection, next, cancellationToken).ConfigureAwait(false);
                        (path, selected, error) = (next, null, null);
                    }
                    catch (TfException ex)
                    {
                        error = ex.Message;
                    }

                    context.Window.SetView(BrowseId, Content());
                    break;
            }
        });

        var result = await context.Window.ShowDialogAsync(new DialogOptions(BrowseId, "Browse for Folder", Content()), cancellationToken).ConfigureAwait(false);
        return result.Button is null ? null : selected ?? path;
    }

    private static string Child(string path, string name) => (path == "$/" ? "$/" : path + "/") + name;

    private static string Parent(string path) => path.LastIndexOf('/') is var slash and > 1 ? path[..slash] : "$/";

    private static ViewNode[] Error(string? error) => error is null ? [] : [ViewNode.Label(error, "error")];
}
