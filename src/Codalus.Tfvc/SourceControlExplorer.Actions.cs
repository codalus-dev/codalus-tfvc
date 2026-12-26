using System.Globalization;
using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>The Source Control Explorer's actions, on server paths: its toolbar's and its row menu's (<c>tfvc.sce.*</c>).</summary>
internal sealed partial class SourceControlExplorer
{
    /// <summary>Runs <paramref name="action"/> on <paramref name="items"/> (server paths); a <see cref="TfvcMessage"/> says what's wrong.</summary>
    public async Task<object?> ActAsync(string action, IReadOnlyList<string> items, CancellationToken cancellationToken)
    {
        var workspace = Workspace ?? throw new TfvcMessage(host.Problem ?? "The open solution isn't in a TFVC workspace.");
        if (items.Count == 0)
        {
            throw new TfvcMessage("Select the items first.");
        }

        switch (action)
        {
            case "open":
                await OpenAsync(workspace, items, cancellationToken).ConfigureAwait(false);
                return null;
            case "getLatest":
                return await GetAsync(workspace, items, null, force: false, overwrite: false, cancellationToken).ConfigureAwait(false);
            case "getSpecificVersion":
                return await GetSpecificVersionAsync(workspace, items, cancellationToken).ConfigureAwait(false);
            case "checkOut":
                await workspace.Tf.CheckOutAsync(Mapped(workspace, items), cancellationToken).ConfigureAwait(false);
                await ReloadAsync(_current ?? Root, cancellationToken).ConfigureAwait(false);
                return null;
            case "checkIn":
                await context.Commands.ExecuteAsync("tfvc.showPendingChanges", cancellationToken).ConfigureAwait(false);
                return null;
            case "undo":
                return await UndoAsync(workspace, items, cancellationToken).ConfigureAwait(false);
            case "compare":
                await CompareAsync(workspace, items, cancellationToken).ConfigureAwait(false);
                return null;
            case "history":
                var history = await workspace.Tf.GetServerHistoryAsync(workspace.Info.Collection, items[0], workspace.Root, cancellationToken).ConfigureAwait(false);
                output.Show();
                return history;
            case "map":
                return await MapAsync(workspace, items[0], cancellationToken).ConfigureAwait(false);
            case "rename":
                return await RenameAsync(workspace, items[0], cancellationToken).ConfigureAwait(false);
            case "delete":
                return await DeleteAsync(workspace, items, cancellationToken).ConfigureAwait(false);
            case "cloak" or "decloak":
                return await CloakAsync(workspace, items, action == "cloak", cancellationToken).ConfigureAwait(false);
            case "properties":
                await PropertiesAsync(workspace, items[0], cancellationToken).ConfigureAwait(false);
                return null;
            case "branch":
                return await BranchAsync(workspace, items[0], cancellationToken).ConfigureAwait(false);
            case "merge":
                return await MergeAsync(workspace, items[0], cancellationToken).ConfigureAwait(false);
            case "hierarchy":
                await HierarchyAsync(workspace, items[0], cancellationToken).ConfigureAwait(false);
                return null;
            case "newFolder":
                return await NewFolderAsync(workspace, FolderOf(items[0]), cancellationToken).ConfigureAwait(false);
            case "addItems":
                return await AddItemsAsync(workspace, FolderOf(items[0]), cancellationToken).ConfigureAwait(false);
            default:
                return null;
        }
    }

    /// <summary>Where the workspace has the items: they must be mapped.</summary>
    private static List<string> Mapped(TfvcWorkspace workspace, IReadOnlyList<string> items)
    {
        List<string> paths = [];
        foreach (var item in items)
        {
            paths.Add(workspace.LocalPathOf(item) ?? throw new TfvcMessage($"{item} isn't mapped in the workspace {workspace.Info.Name}: map it to a local folder first."));
        }

        return paths;
    }

    /// <summary>A file's folder, or the folder itself.</summary>
    private string FolderOf(string item) => IsFolder(item) ? item : Parent(item) ?? Root;

    /// <summary>Files open in the editor: the workspace's copy, or the server's latest version in a temporary file.</summary>
    private async Task OpenAsync(TfvcWorkspace workspace, IReadOnlyList<string> items, CancellationToken cancellationToken)
    {
        foreach (var item in items)
        {
            if (IsFolder(item))
            {
                await NavigateAsync(item, cancellationToken).ConfigureAwait(false);
                return;
            }

            var path = workspace.LocalPathOf(item);
            if (path is null || !File.Exists(path))
            {
                var text = await workspace.Tf.GetServerTextAsync(workspace.Info.Collection, item, "T", workspace.Root, cancellationToken).ConfigureAwait(false);
                var folder = Path.Combine(Path.GetTempPath(), "codalus-tfvc", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                path = Path.Combine(folder, NameOf(item));
                await File.WriteAllTextAsync(path, text, cancellationToken).ConfigureAwait(false);
                File.SetAttributes(path, FileAttributes.ReadOnly);
            }

            await context.Commands.ExecuteAsync("workbench.openFile", cancellationToken, path).ConfigureAwait(false);
        }
    }

    /// <summary>Gets the items (folders with what's in them) at a version: null for the latest.</summary>
    private async Task<string?> GetAsync(TfvcWorkspace workspace, IReadOnlyList<string> items, string? version, bool force, bool overwrite, CancellationToken cancellationToken)
    {
        _ = Mapped(workspace, items);
        var what = items.Count == 1 ? NameOf(items[0]) : $"{items.Count} items";
        var done = await host.Conflicts.GetAsync(
            workspace,
            version is null ? $"Getting the latest version of {what}" : $"Getting {what}",
            ct => workspace.Tf.GetAsync(items, version, recursive: true, force, overwrite, workspace.Root, ct, host.Conflicts.AutoMerge),
            cancellationToken).ConfigureAwait(false);
        await ReloadAsync(_current ?? Root, cancellationToken).ConfigureAwait(false);
        return done;
    }

    private const string VersionHint = "A changeset number, a date (2026-12-01) or a label";

    private static readonly string[] VersionKinds = ["Latest Version", "Changeset", "Date", "Label", "Workspace Version"];

    /// <summary>tf's versionspec of a version the user picked by its kind; null when its value is missing.</summary>
    private static string? VersionSpec(string kind, string? text)
    {
        var value = text?.Trim() ?? string.Empty;
        return kind switch
        {
            "Latest Version" => "T",
            "Workspace Version" => "W",
            _ when value.Length == 0 => null,
            "Date" => "D" + value,
            "Label" => "L" + value,
            _ => value.TrimStart('C', 'c') is { Length: > 0 } changeset ? "C" + changeset : null,
        };
    }

    /// <summary>
    /// Get Specific Version…, as the classic IDE's dialog: a version by changeset, date, label, the workspace's or the latest,
    /// and whether writable files and files that are up to date are got again.
    /// </summary>
    private async Task<string?> GetSpecificVersionAsync(TfvcWorkspace workspace, IReadOnlyList<string> items, CancellationToken cancellationToken)
    {
        var result = await context.Window.ShowDialogAsync(
            new DialogOptions(
                "tfvc.getSpecificVersion",
                "Get",
                ViewNode.Stack(
                    ViewNode.Label(items.Count == 1 ? items[0] : $"{items.Count} items"),
                    ViewNode.Label("Version"),
                    ViewNode.Dropdown("kind", VersionKinds, VersionKinds[1]),
                    ViewNode.TextBox("version", null, VersionHint),
                    ViewNode.CheckBox("overwrite", "Overwrite writable files that are not checked out", false),
                    ViewNode.CheckBox("force", "Overwrite all files even if the local version matches the specified version", false)))
            {
                Buttons = [new DialogButton("get", "_Get") { IsDefault = true }, DialogButton.Cancel],
            },
            cancellationToken).ConfigureAwait(false);
        if (result.Button != "get")
        {
            return null;
        }

        var spec = VersionSpec(result.Value("kind") ?? VersionKinds[1], result.Value("version")) ?? throw new TfvcMessage("Enter the version to get.");
        return await GetAsync(workspace, items, spec, result.IsChecked("force"), result.IsChecked("overwrite"), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Undo through Team Explorer's command (its question first): a folder's pending changes are those in it.</summary>
    private async Task<object?> UndoAsync(TfvcWorkspace workspace, IReadOnlyList<string> items, CancellationToken cancellationToken)
    {
        if (workspace.Status.Pending.Count == 0)
        {
            await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        var pending = workspace.Status.Pending
            .Where(c => c.ServerPath is { } server && items.Any(i => IsUnder(server, i)))
            .Select(c => c.LocalPath)
            .ToArray();
        if (pending.Length == 0)
        {
            throw new TfvcMessage("They have no pending changes in this workspace.");
        }

        var undone = await context.Commands.ExecuteAsync("tfvc.undo", cancellationToken, TeamExplorer.ViewId, TeamExplorer.IncludedTable, pending).ConfigureAwait(false);
        await ReloadAsync(_current ?? Root, cancellationToken).ConfigureAwait(false);
        return undone is { ValueKind: System.Text.Json.JsonValueKind.True };
    }

    /// <summary>
    /// A file against the server's latest version: a pending edit in the IDE's diff of the change, else the latest version
    /// against the workspace's copy (or alone, when there's none).
    /// </summary>
    private async Task CompareAsync(TfvcWorkspace workspace, IReadOnlyList<string> items, CancellationToken cancellationToken)
    {
        foreach (var item in items.Where(i => !IsFolder(i)))
        {
            var local = workspace.LocalPathOf(item);
            if (local is not null && workspace.PendingChange(local) is { IsNew: false })
            {
                await context.Commands.ExecuteAsync("sourceControl.openChange", cancellationToken, TfvcWorkspace.ProviderId, local).ConfigureAwait(false);
                continue;
            }

            var latest = await workspace.Tf.GetServerTextAsync(workspace.Info.Collection, item, "T", workspace.Root, cancellationToken).ConfigureAwait(false);
            var mine = local is not null && File.Exists(local) ? await File.ReadAllTextAsync(local, cancellationToken).ConfigureAwait(false) : string.Empty;
            var name = NameOf(item);
            await context.Commands.ExecuteAsync(
                "workbench.openDiff",
                cancellationToken,
                local ?? name,
                $"{name};T",
                latest,
                local is not null && File.Exists(local) ? $"{name} (workspace)" : $"{name} (not downloaded)",
                mine).ConfigureAwait(false);
        }
    }

    /// <summary>Map to Local Folder…: the folder's working folder, then (if wanted) its files.</summary>
    private async Task<object?> MapAsync(TfvcWorkspace workspace, string item, CancellationToken cancellationToken)
    {
        var folder = FolderOf(item);
        var collection = workspace.Info.Collection ?? throw new TfvcMessage("The workspace's collection isn't known: map folders in Manage Workspaces….");
        var suggested = workspace.LocalPathOf(folder) ?? Path.Combine(Path.GetDirectoryName(workspace.Root) ?? workspace.Root, NameOf(folder));
        var local = await context.Window.PickFolderAsync($"Map {folder} to a local folder", suggested, cancellationToken).ConfigureAwait(false);
        if (local is null)
        {
            return null;
        }

        await workspace.Tf.MapAsync(collection, workspace.Info.Name, folder, local, cancellationToken).ConfigureAwait(false);
        await host.SwitchWorkspaceAsync(workspace.Info.Name, cancellationToken).ConfigureAwait(false); // its working folders changed
        var choice = await context.Window.ShowMessageAsync(
            new MessageOptions($"{folder} is mapped to {local}. Get its files now?", ["Get", "Not Now"]) { Title = "Map to Local Folder" },
            cancellationToken).ConfigureAwait(false);
        if (choice == "Get" && Workspace is { } mapped)
        {
            await GetAsync(mapped, [folder], null, force: false, overwrite: false, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            Render();
        }

        return local;
    }

    /// <summary>Rename…: a pending rename to the name the user gives, in the same folder.</summary>
    private async Task<object?> RenameAsync(TfvcWorkspace workspace, string item, CancellationToken cancellationToken)
    {
        if (item == Root || Parent(item) == Root)
        {
            throw new TfvcMessage("A team project can't be renamed here.");
        }

        var name = await AskNameAsync("tfvc.rename", "Rename", $"New name for {NameOf(item)}", NameOf(item), cancellationToken).ConfigureAwait(false);
        if (name is null || name == NameOf(item))
        {
            return null;
        }

        var target = Parent(item)!.TrimEnd('/') + "/" + name;
        var from = workspace.LocalPathOf(item);
        var to = workspace.LocalPathOf(target);
        if (from is null || to is null)
        {
            throw new TfvcMessage($"{item} isn't mapped in the workspace {workspace.Info.Name}: map it to a local folder first.");
        }

        await workspace.Tf.RenameAsync(from, to, Path.GetDirectoryName(from), cancellationToken).ConfigureAwait(false);
        await ReloadAsync(_current ?? Root, cancellationToken).ConfigureAwait(false);
        return target;
    }

    /// <summary>Delete…: pending deletes, after the user says so.</summary>
    private async Task<object?> DeleteAsync(TfvcWorkspace workspace, IReadOnlyList<string> items, CancellationToken cancellationToken)
    {
        var paths = Mapped(workspace, items);
        var what = items.Count == 1 ? NameOf(items[0]) : $"{items.Count} items";
        var choice = await context.Window.ShowMessageAsync(
            new MessageOptions($"Delete {what}?", ["Delete", "Cancel"])
            {
                Title = "Delete",
                Detail = "The delete is a pending change: it reaches the server when you check it in.",
                Severity = NotificationSeverity.Warning,
                DefaultButton = "Cancel",
            },
            cancellationToken).ConfigureAwait(false);
        if (choice != "Delete")
        {
            return false;
        }

        await workspace.Tf.DeleteAsync(paths, Path.GetDirectoryName(paths[0]), cancellationToken).ConfigureAwait(false);
        await ReloadAsync(_current ?? Root, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Cloak or Decloak: a folder left out of the workspace, or back in it.</summary>
    private async Task<object?> CloakAsync(TfvcWorkspace workspace, IReadOnlyList<string> items, bool cloak, CancellationToken cancellationToken)
    {
        var collection = workspace.Info.Collection ?? throw new TfvcMessage("The workspace's collection isn't known: cloak folders in Manage Workspaces….");
        var folders = items.Where(IsFolder).ToList();
        if (folders.Count == 0)
        {
            throw new TfvcMessage(cloak ? "Only folders can be cloaked." : "Only folders can be decloaked.");
        }

        foreach (var folder in folders)
        {
            var working = new TfWorkingFolder(folder, string.Empty, Cloaked: true);
            if (cloak)
            {
                await workspace.Tf.AddWorkingFolderAsync(collection, workspace.Info.Name, working, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await workspace.Tf.RemoveWorkingFolderAsync(collection, workspace.Info.Name, working, cancellationToken).ConfigureAwait(false);
            }
        }

        await host.SwitchWorkspaceAsync(workspace.Info.Name, cancellationToken).ConfigureAwait(false);
        return folders.Count;
    }

    /// <summary>Properties…: what the server and the workspace have of the item.</summary>
    private async Task PropertiesAsync(TfvcWorkspace workspace, string item, CancellationToken cancellationToken)
    {
        var properties = await workspace.Tf.GetPropertiesAsync(workspace.Info.Collection, workspace.Info.Name, [item], workspace.Root, cancellationToken).ConfigureAwait(false);
        var p = (properties.Count > 0 ? properties[0] : null) ?? throw new TfvcMessage($"tf has no properties of {item}.");
        string Changeset(int? changeset) => changeset is null or 0 ? "—" : changeset.Value.ToString(CultureInfo.InvariantCulture);
        (string Label, string? Value)[] rows =
        [
            ("Server name", p.ServerPath),
            ("Local name", p.LocalPath ?? "Not mapped"),
            ("Latest version", Changeset(p.ServerChangeset)),
            ("Workspace version", Changeset(p.LocalChangeset)),
            ("Latest", p.Latest),
            ("Pending change", p.Change is null or "none" ? "None" : p.Change),
            ("Last check-in", p.LastModified),
            ("Lock", p.Lock is null or "none" ? "None" : p.LockOwner is null ? p.Lock : $"{p.Lock} ({p.LockOwner})"),
            ("Encoding", p.FileType),
            ("Size", p.Size is { } size ? size.ToString("N0", CultureInfo.CurrentCulture) + " bytes" : null),
        ];
        await context.Window.ShowDialogAsync(
            new DialogOptions(
                "tfvc.properties",
                "Properties: " + NameOf(item),
                ViewNode.Table("properties", ["Property", "Value"], [.. rows.Where(r => r.Value is not null).Select(r => (IReadOnlyList<string>)[r.Label, r.Value!])]))
            {
                Buttons = [DialogButton.Ok],
                Width = 560,
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>New Folder…: made in the folder's working folder and added.</summary>
    private async Task<object?> NewFolderAsync(TfvcWorkspace workspace, string folder, CancellationToken cancellationToken)
    {
        var parent = workspace.LocalPathOf(folder) ?? throw new TfvcMessage($"{folder} isn't mapped in the workspace {workspace.Info.Name}: map it to a local folder first.");
        var name = await AskNameAsync("tfvc.newFolder", "New Folder", $"A new folder in {folder}", "NewFolder", cancellationToken).ConfigureAwait(false);
        if (name is null)
        {
            return null;
        }

        var path = Path.Combine(parent, name);
        Directory.CreateDirectory(path);
        await workspace.Tf.AddAsync([path], recursive: false, cancellationToken).ConfigureAwait(false);
        await ReloadAsync(folder, cancellationToken).ConfigureAwait(false);
        return path;
    }

    /// <summary>
    /// Add Items to Folder…: the files and folders in the folder's working folder that the server doesn't have and aren't
    /// pending adds, to check; a folder is added with what's in it.
    /// </summary>
    private async Task<object?> AddItemsAsync(TfvcWorkspace workspace, string folder, CancellationToken cancellationToken)
    {
        var local = workspace.LocalPathOf(folder);
        if (local is null || !Directory.Exists(local))
        {
            throw new TfvcMessage($"{folder} isn't mapped in the workspace {workspace.Info.Name}, or isn't on disk: map it and get it first.");
        }

        await LoadFolderAsync(folder, cancellationToken).ConfigureAwait(false);
        HashSet<string> known;
        lock (_lock)
        {
            known = (_items.GetValueOrDefault(folder) ?? []).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        known.UnionWith(workspace.Status.Pending.Where(c => string.Equals(Path.GetDirectoryName(c.LocalPath), local, StringComparison.OrdinalIgnoreCase)).Select(c => Path.GetFileName(c.LocalPath)));
        var candidates = Directory.EnumerateFileSystemEntries(local)
            .Where(p => !known.Contains(Path.GetFileName(p)) && Path.GetFileName(p) is not ("$tf" or ".tf" or "bin" or "obj" or ".vs"))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0)
        {
            throw new TfvcMessage($"Everything in {local} is on the server or pending already.");
        }

        var result = await context.Window.ShowDialogAsync(
            new DialogOptions(
                "tfvc.addItems",
                "Add to Source Control",
                ViewNode.Stack(
                    [
                        ViewNode.Label($"Items in {local} to add to {folder}:"),
                        .. candidates.Select((p, i) => ViewNode.CheckBox("add:" + i.ToString(CultureInfo.InvariantCulture), Directory.Exists(p) ? Path.GetFileName(p) + Path.DirectorySeparatorChar : Path.GetFileName(p), true)),
                    ]))
            {
                Buttons = [new DialogButton("add", "_Add") { IsDefault = true }, DialogButton.Cancel],
            },
            cancellationToken).ConfigureAwait(false);
        if (result.Button != "add")
        {
            return null;
        }

        var chosen = candidates.Where((_, i) => result.IsChecked("add:" + i.ToString(CultureInfo.InvariantCulture))).ToList();
        if (chosen.Count == 0)
        {
            return null;
        }

        var files = chosen.Where(File.Exists).ToList();
        var folders = chosen.Where(Directory.Exists).ToList();
        if (files.Count > 0)
        {
            await workspace.Tf.AddAsync(files, recursive: false, cancellationToken).ConfigureAwait(false);
        }

        if (folders.Count > 0)
        {
            await workspace.Tf.AddAsync(folders, recursive: true, cancellationToken).ConfigureAwait(false);
        }

        await ReloadAsync(folder, cancellationToken).ConfigureAwait(false);
        return chosen.Count;
    }

    /// <summary>Asks for a file or folder name; null when cancelled.</summary>
    private async Task<string?> AskNameAsync(string id, string title, string prompt, string value, CancellationToken cancellationToken)
    {
        var result = await context.Window.ShowDialogAsync(
            new DialogOptions(id, title, ViewNode.Stack(ViewNode.Label(prompt), ViewNode.TextBox("name", value)))
            {
                OnButton = (r, ct) =>
                {
                    var name = r.Value("name")?.Trim() ?? string.Empty;
                    var valid = name.Length > 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '$']) < 0;
                    if (!valid)
                    {
                        context.Window.SetView(id, ViewNode.Stack(ViewNode.Label(prompt), ViewNode.TextBox("name", name), ViewNode.Label("Enter a name without / \\ : * ? \" < > | or $.", "error")));
                    }

                    return Task.FromResult(valid);
                },
            },
            cancellationToken).ConfigureAwait(false);
        return result.Button == DialogButton.Ok.Id ? result.Value("name")?.Trim() : null;
    }
}
