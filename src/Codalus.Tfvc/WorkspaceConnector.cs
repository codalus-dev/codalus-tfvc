using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// Connect to TFVC Workspace…: a collection, then one of the user's workspaces on it or a new one (local or server); a
/// server folder browsed level by level and a local folder for it; then <c>tf get</c> and the folder opens. When tf
/// isn't signed in, tf's own sign-in runs in a terminal and Connect goes on: the plugin never sees credentials.
/// </summary>
internal sealed class WorkspaceConnector(IPluginContext context, WorkspaceManager? manager = null)
{
    internal const string NewWorkspace = "New workspace…";
    internal const string ManageWorkspaces = "Manage workspaces…";
    internal const string MapThisFolder = "Map this folder";
    internal const string MapAnother = "Map another server folder…";
    internal const string UseIt = "Use It";
    internal const string ChooseAnother = "Choose Another";
    internal const string SignInInTerminal = "Sign In in a Terminal";

    private string? _lastCollection;

    /// <summary>Connects, and returns the folder it opened; null when the user cancelled.</summary>
    /// <param name="tf">The user's tf.</param>
    /// <param name="currentCollection">The collection of the workspace the open folder is in, if any.</param>
    /// <param name="cancellationToken">Stops it.</param>
    public async Task<string?> ConnectAsync(TfClient tf, string? currentCollection, CancellationToken cancellationToken)
    {
        if (await AskCollectionAsync(currentCollection, cancellationToken).ConfigureAwait(false) is not { } collection)
        {
            return null;
        }

        _lastCollection = collection;
        while (true)
        {
            try
            {
                return await ConnectToAsync(tf, collection, cancellationToken).ConfigureAwait(false);
            }
            catch (TfException ex) when (ex.SignIn)
            {
                if (!await SignInAsync(tf, collection, cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }
            }
        }
    }

    private async Task<string?> ConnectToAsync(TfClient tf, string collection, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> workspaces;
        QuickPickItem? chosen;
        while (true)
        {
            workspaces = await tf.GetWorkspacesAsync(collection, cancellationToken).ConfigureAwait(false);
            List<QuickPickItem> choices = [new(NewWorkspace) { Description = "Create one on this computer" }];
            choices.AddRange(workspaces.Select(w => new QuickPickItem(w) { Tag = w }));
            if (manager is not null)
            {
                choices.Add(new QuickPickItem(ManageWorkspaces) { Description = "Edit, add or remove workspaces and their working folders", Tag = manager });
            }

            chosen = await context.Window.ShowQuickPickAsync(choices, $"A workspace on {collection}", cancellationToken).ConfigureAwait(false);
            if (chosen?.Tag is not WorkspaceManager)
            {
                break;
            }

            await manager!.ManageAsync(tf, collection, cancellationToken).ConfigureAwait(false); // then the list again
        }

        if (chosen is null)
        {
            return null;
        }

        string? workspace = chosen.Tag as string;
        bool? local = null;
        if (workspace is not null)
        {
            var info = await tf.GetWorkspaceAsync(collection, workspace, cancellationToken).ConfigureAwait(false);
            if (info is { Mappings.Count: > 0 })
            {
                var mapping = info.Mappings.Count == 1 ? info.Mappings[0] : await PickMappingAsync(info, cancellationToken).ConfigureAwait(false);
                if (mapping is null)
                {
                    return null;
                }

                if (mapping.LocalPath.Length > 0)
                {
                    return await OpenAsync(mapping.LocalPath, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        else
        {
            var location = await context.Window.ShowQuickPickAsync(
                [
                    new QuickPickItem("Local") { Description = "Edit files freely; tf finds your changes. Works offline.", Tag = true },
                    new QuickPickItem("Server") { Description = "Files are read-only until checked out (on edit). For very large trees.", Tag = false },
                ],
                "The new workspace's kind",
                cancellationToken).ConfigureAwait(false);
            if (location?.Tag is not bool isLocal)
            {
                return null;
            }

            local = isLocal;
        }

        if (await BrowseServerAsync(tf, collection, cancellationToken).ConfigureAwait(false) is not { } serverPath
            || await AskFolderAsync(serverPath, cancellationToken).ConfigureAwait(false) is not { } folder)
        {
            return null;
        }

        if (workspace is null)
        {
            workspace = UniqueName($"{Environment.MachineName}-{LastSegment(serverPath)}", workspaces);
            await tf.CreateWorkspaceAsync(collection, workspace, local!.Value, cancellationToken).ConfigureAwait(false);
        }

        Directory.CreateDirectory(folder);
        await tf.MapAsync(collection, workspace, serverPath, folder, cancellationToken).ConfigureAwait(false);
        try
        {
            await context.Window.WithProgressAsync(
                $"Getting {serverPath}",
                (_, ct) => tf.GetLatestAsync(folder, ct),
                cancellable: true,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The user stopped the get: the folder opens with what came, and Get Latest Version finishes it.
        }

        return await OpenAsync(folder, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The collection's URL, asked with the last one (or the open workspace's) filled in; null when cancelled.</summary>
    internal async Task<string?> AskCollectionAsync(string? currentCollection, CancellationToken cancellationToken)
    {
        var value = currentCollection ?? _lastCollection ?? context.Settings.GetValue("tfvc.collection", string.Empty);
        while (true)
        {
            var typed = await context.Window.ShowInputBoxAsync(
                new InputBoxOptions("Collection URL") { Prompt = "Azure DevOps: https://dev.azure.com/<organization>/. A server: its collection's URL.", Value = value },
                cancellationToken).ConfigureAwait(false);
            if (typed is null)
            {
                return null;
            }

            if (Uri.TryCreate(typed.Trim(), UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp))
            {
                return _lastCollection = url.AbsoluteUri;
            }

            value = typed;
            await context.Window.ShowNotificationAsync(NotificationSeverity.Warning, $"TFVC: {typed} isn't a collection's URL (https://…).", cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<TfMapping?> PickMappingAsync(TfWorkspaceInfo info, CancellationToken cancellationToken)
    {
        List<QuickPickItem> items = [.. info.Mappings.Select(m => new QuickPickItem(m.LocalPath) { Description = m.ServerPath, Tag = m })];
        items.Add(new QuickPickItem(MapAnother) { Tag = new TfMapping(string.Empty, string.Empty) });
        var picked = await context.Window.ShowQuickPickAsync(items, $"A folder of {info.Name}", cancellationToken).ConfigureAwait(false);
        return picked?.Tag as TfMapping;
    }

    /// <summary>The team projects, then a folder's folders, until the user maps one.</summary>
    private async Task<string?> BrowseServerAsync(TfClient tf, string collection, CancellationToken cancellationToken)
    {
        var path = "$/";
        while (true)
        {
            var folders = await tf.GetFoldersAsync(collection, path, cancellationToken).ConfigureAwait(false);
            List<QuickPickItem> items = [];
            if (path != "$/")
            {
                items.Add(new QuickPickItem(MapThisFolder) { Description = path, Tag = path });
            }

            items.AddRange(folders.Select(f => new QuickPickItem(f) { Tag = (path == "$/" ? "$/" : path + "/") + f + "/" }));
            var picked = await context.Window.ShowQuickPickAsync(items, path == "$/" ? "A team project" : $"A folder of {path}", cancellationToken).ConfigureAwait(false);
            switch (picked?.Tag)
            {
                case null:
                    return null;
                case string tag when tag.EndsWith('/'):
                    path = tag.TrimEnd('/');
                    break;
                case string chosen:
                    return chosen;
            }
        }
    }

    private async Task<string?> AskFolderAsync(string serverPath, CancellationToken cancellationToken)
    {
        var value = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "source", "repos", LastSegment(serverPath));
        while (true)
        {
            var typed = await context.Window.ShowInputBoxAsync(
                new InputBoxOptions("Local folder") { Prompt = $"Where the files of {serverPath} go.", Value = value, Browse = InputBoxBrowse.Folder },
                cancellationToken).ConfigureAwait(false);
            if (typed is null)
            {
                return null;
            }

            value = typed.Trim();
            if (!Path.IsPathFullyQualified(value))
            {
                await context.Window.ShowNotificationAsync(NotificationSeverity.Warning, $"TFVC: {value} isn't a full path.", cancellationToken: cancellationToken).ConfigureAwait(false);
                continue;
            }

            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            if (!Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                return folder;
            }

            var choice = await context.Window.ShowMessageAsync(
                new MessageOptions($"{folder} isn't empty. Use it anyway?", [UseIt, ChooseAnother])
                {
                    Title = "Connect to TFVC Workspace",
                    Detail = "tf get leaves the files it doesn't know, and reports conflicts where one has a server file's name.",
                    Severity = NotificationSeverity.Warning,
                    DefaultButton = ChooseAnother,
                },
                cancellationToken).ConfigureAwait(false);
            if (choice == UseIt)
            {
                return folder;
            }
        }
    }

    /// <summary>tf's own sign-in, in a terminal; true when it finished well (Connect goes on).</summary>
    private async Task<bool> SignInAsync(TfClient tf, string collection, CancellationToken cancellationToken)
    {
        var choice = await context.Window.ShowMessageAsync(
            new MessageOptions($"tf isn't signed in to {collection}.", [SignInInTerminal, "Cancel"])
            {
                Title = "Connect to TFVC Workspace",
                Detail = "Sign in with tf in a terminal; Connect goes on when it's done.",
                Severity = NotificationSeverity.Warning,
            },
            cancellationToken).ConfigureAwait(false);
        if (choice != SignInInTerminal)
        {
            return false;
        }

        ITerminal terminal;
        try
        {
            terminal = await context.Terminals.CreateAsync(
                new TerminalOptions { Name = "TFVC sign-in", Program = tf.Tool.Path, Arguments = ["workspaces", "-collection:" + collection] },
                cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            await context.Window.ShowNotificationAsync(NotificationSeverity.Error, $"TFVC: run \"tf workspaces -collection:{collection}\" in a terminal to sign in, then connect again.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return false;
        }

        var exitCode = await terminal.Exited.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (exitCode is 0 or 1)
        {
            return true;
        }

        await context.Window.ShowNotificationAsync(NotificationSeverity.Error, $"TFVC: tf's sign-in didn't finish (exit code {exitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}).", cancellationToken: cancellationToken).ConfigureAwait(false);
        return false;
    }

    private async Task<string> OpenAsync(string folder, CancellationToken cancellationToken)
    {
        await context.Commands.ExecuteAsync("workbench.openFolder", cancellationToken, folder).ConfigureAwait(false);
        return folder;
    }

    internal static string UniqueName(string name, IReadOnlyList<string> taken)
    {
        var unique = name;
        for (var i = 2; taken.Contains(unique, StringComparer.OrdinalIgnoreCase); i++)
        {
            unique = $"{name}-{i}";
        }

        return unique;
    }

    private static string LastSegment(string serverPath) => serverPath.TrimEnd('/').Split('/')[^1] is { Length: > 0 } last and not "$" ? last : "tfvc";
}
