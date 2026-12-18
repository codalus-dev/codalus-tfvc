using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// TFVC through the user's tf. When a solution (or folder) opens, <c>tf workfold</c> says whether it's in a workspace; if
/// it is, the working folder that holds it becomes a source control provider. Editing or saving a read-only file (a
/// server workspace's) checks it out first, or asks, as <c>tfvc.editing</c> and <c>tfvc.saving</c> say (<see cref="Tfvc.CheckOut"/>).
/// </summary>
public sealed class TfvcPlugin : ICodalusPlugin
{
    private readonly IProcessRunner _runner;
    private readonly Func<IProcessRunner, TfLocator> _locator;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _detecting = new(1, 1);
    private readonly List<Task> _background = [];
    private IPluginContext _context = null!;
    private IOutputChannel _output = null!;
    private WorkspaceConnector _connector = null!;
    private WorkspaceManager _manager = null!;
    private TfSignIn _signIn = null!;
    private CheckOut _checkOut = null!;
    private PendingChangesWindow _window = null!;
    private IDisposable? _registration;
    private TfvcWorkspace? _workspace;
    private TfClient? _tf;
    private bool _looked;
    private string? _folder;
    private string? _problem;
    private CancellationTokenSource? _refreshDelay;

    public TfvcPlugin()
        : this(new ProcessRunner(), TfLocator.ForThisMachine)
    {
    }

    internal TfvcPlugin(IProcessRunner runner, Func<IProcessRunner, TfLocator> locator)
    {
        _runner = runner;
        _locator = locator;
    }

    /// <summary>The plugin's own data folder (the excluded changes); tests use their own.</summary>
    internal string DataFolder { get; set; } = ExcludedChanges.DefaultDataFolder;

    /// <summary>How long edits settle before the changes are read again.</summary>
    internal TimeSpan RefreshDelay { get; set; } = TimeSpan.FromSeconds(1.5);

    /// <summary>The workspace's provider, when the open solution is in one.</summary>
    internal TfvcWorkspace? Workspace => Volatile.Read(ref _workspace);

    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        _context = context;
        _output = context.Window.CreateOutputChannel("TFVC");
        _manager = new WorkspaceManager(context);
        _signIn = new TfSignIn(context);
        _connector = new WorkspaceConnector(context, _manager);
        _checkOut = new CheckOut(context, Report);
        _window = new PendingChangesWindow(context, () => Workspace, () => _problem);
        try
        {
            context.Subscriptions.Add(context.Window.OnViewEvent(
                PendingChangesWindow.ViewId,
                (e, ct) => GuardAsync<object?>(async ct => { await _window.OnEventAsync(e, ct).ConfigureAwait(false); return null; }, ct)));
        }
        catch (NotSupportedException)
        {
            // No declarative views here: the Source Control Providers window still shows the changes.
        }

        _window.Render();

        Register("tfvc.refresh", async (_, ct) =>
        {
            _looked = false; // tf may have been installed since
            _folder = null;
            return (await RequireWorkspaceAsync(ct).ConfigureAwait(false)).Status.Pending.Count;
        });
        Register("tfvc.getLatest", GetLatestAsync);
        Register("tfvc.connect", ConnectAsync);
        Register("tfvc.manageWorkspaces", ManageWorkspacesAsync);
        Register("tfvc.checkOut", CheckOutAsync);
        Register("tfvc.undo", UndoAsync);
        Register("tfvc.include", IncludeAsync);
        Register("tfvc.history", HistoryAsync);
        Register("tfvc.compare", CompareAsync);
        Register("tfvc.exclude", (invocation, ct) => SetExcludedAsync(invocation, excluded: true, ct));
        Register("tfvc.includeExcluded", (invocation, ct) => SetExcludedAsync(invocation, excluded: false, ct));
        Register("tfvc.showPendingChanges", async (_, ct) => await ShowWindowAsync(PendingChangesWindow.Page.Pending, ct).ConfigureAwait(false));
        Register("tfvc.shelve", async (_, ct) =>
        {
            await RequireWorkspaceAsync(ct).ConfigureAwait(false);
            return await ShowWindowAsync(PendingChangesWindow.Page.Shelve, ct).ConfigureAwait(false);
        });
        Register("tfvc.findShelvesets", async (_, ct) =>
        {
            await RequireWorkspaceAsync(ct).ConfigureAwait(false);
            await ShowWindowAsync(PendingChangesWindow.Page.Shelvesets, ct).ConfigureAwait(false);
            await _window.OnEventAsync(new ViewEvent("find", "click"), ct).ConfigureAwait(false);
            return null;
        });

        // The shelveset pages' row menus: the shelvesets' name;owner, the shelved files' server paths.
        Register("tfvc.openShelveset", async (invocation, ct) =>
        {
            if (ShelvesetArgument(invocation) is { } shelveset)
            {
                await _window.OpenShelvesetAsync(shelveset.Spec, ct).ConfigureAwait(false);
            }

            return null;
        });
        Register("tfvc.unshelve", async (invocation, ct) =>
        {
            if (ShelvesetArgument(invocation) is { } shelveset)
            {
                await _window.UnshelveAsync(shelveset, ct).ConfigureAwait(false);
            }

            return null;
        });
        Register("tfvc.deleteShelveset", async (invocation, ct) =>
        {
            if (ShelvesetArgument(invocation) is { } shelveset)
            {
                await _window.DeleteShelvesetAsync(shelveset, ct).ConfigureAwait(false);
            }

            return null;
        });
        Register("tfvc.compareShelved", async (invocation, ct) =>
        {
            await _window.CompareShelvedAsync(_window.Expand(PendingChangesWindow.ShelvedTable, invocation.Arg<string[]>(2) ?? []), ct).ConfigureAwait(false);
            return null;
        });
        context.Subscriptions.Add(context.Commands.Register("tfvc.showOutput", () => _output.Show()));

        context.Settings.Changed += OnSettingsChanged;
        context.Subscriptions.Add(new Unsubscribe(() => context.Settings.Changed -= OnSettingsChanged));
        try
        {
            var workspace = context.Workspace;
            workspace.SolutionChanged += OnSolutionChanged;
            workspace.DocumentsChanged += OnDocumentsChanged;
            context.Subscriptions.Add(new Unsubscribe(() =>
            {
                workspace.SolutionChanged -= OnSolutionChanged;
                workspace.DocumentsChanged -= OnDocumentsChanged;
            }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A host without solutions (NotSupportedException here, a remote error from the plugin host): nothing to track.
            _problem = "This window has no solution to track.";
            context.Log.Info($"No workspace events: {ex.Message}");
            return Task.CompletedTask;
        }

        Track(DetectAsync(force: false, report: false, _lifetime.Token));
        return Task.CompletedTask;
    }

    public async Task DeactivateAsync(CancellationToken cancellationToken)
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        Interlocked.Exchange(ref _registration, null)?.Dispose();
    }

    /// <summary>Waits until the work the plugin started by itself (detection, check-outs, refreshes) is done. For tests.</summary>
    internal async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_background)
            {
                _background.RemoveAll(t => t.IsCompleted);
                running = [.. _background];
            }

            if (running.Length == 0)
            {
                return;
            }

            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }

    private void OnSolutionChanged(object? sender, EventArgs e) => Track(DetectAsync(force: false, report: false, _lifetime.Token));

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (e.Affects("tfvc.location"))
        {
            _looked = false;
            Track(DetectAsync(force: true, report: false, _lifetime.Token));
        }
    }

    /// <summary>Manage Workspaces…: on the open workspace's collection, or one the user names; true when one changed.</summary>
    private async Task<object?> ManageWorkspacesAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (_tf is null)
        {
            _looked = false; // tf may have been installed since
        }

        var tf = await GetTfAsync(null, cancellationToken).ConfigureAwait(false) ?? throw new TfvcMessage(_problem ?? "No tf command-line client was found.");
        var collection = Workspace?.Info.Collection ?? await _connector.AskCollectionAsync(null, cancellationToken).ConfigureAwait(false);
        if (collection is null)
        {
            return false;
        }

        var changed = await _manager.ManageAsync(tf, collection, cancellationToken).ConfigureAwait(false);
        if (changed)
        {
            await DetectAsync(force: true, report: false, cancellationToken).ConfigureAwait(false); // the open folder's mapping may have changed
        }

        return changed;
    }

    private void OnDocumentsChanged(object? sender, DocumentsChangedEventArgs e) => Track(OnEditedAsync(e.Uris, _lifetime.Token));

    /// <summary>
    /// Finds the workspace of the open solution's folder and shows its changes. Unless <paramref name="force"/>, nothing
    /// is run when the folder is the one already looked at.
    /// </summary>
    private async Task DetectAsync(bool force, bool report, CancellationToken cancellationToken)
    {
        await _detecting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var solution = await _context.Workspace.GetSolutionAsync(cancellationToken).ConfigureAwait(false);
            var folder = solution is null ? null : Directory.Exists(solution.Path) ? solution.Path : Path.GetDirectoryName(solution.Path);
            if (!force && string.Equals(folder, _folder, StringComparison.Ordinal))
            {
                return;
            }

            _folder = folder;
            if (folder is null)
            {
                Close("No solution or folder is open.");
                return;
            }

            if (await GetTfAsync(folder, cancellationToken).ConfigureAwait(false) is not { } tf)
            {
                Close(null); // GetTfAsync said why
                return;
            }

            var info = await tf.GetWorkspaceAsync(folder, cancellationToken).ConfigureAwait(false);
            var mapping = info?.Mappings.Where(m => TfvcWorkspace.IsUnder(folder, m.LocalPath)).MaxBy(m => m.LocalPath.Length);
            if (info is null || mapping is null)
            {
                Close($"{folder} isn't in a TFVC workspace.");
                return;
            }

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mapping.LocalPath));
            var workspace = Workspace;
            if (workspace is null || workspace.Tf != tf || !string.Equals(workspace.Root, root, StringComparison.Ordinal))
            {
                Close(null);
                workspace = new TfvcWorkspace(tf, info, root, _context.SourceControl, DataFolder) { CheckOut = _checkOut };
                workspace.Changed += (_, _) => _window.Render();
                _registration = _context.SourceControl.RegisterProvider(TfvcWorkspace.ProviderId, $"TFVC: {info.Name}", root, workspace);
                workspace.Publish();
                Volatile.Write(ref _workspace, workspace);
                _output.AppendLine($"{root} ({mapping.ServerPath}) is in the workspace {info.Name}{(info.Collection is null ? string.Empty : " on " + info.Collection)}.");
            }

            await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TfException ex)
        {
            if (report)
            {
                throw;
            }

            Report(ex);
        }
        finally
        {
            _detecting.Release();
        }
    }

    /// <summary>The user's tf, looked for once (again when <c>tfvc.location</c> changes).</summary>
    private async Task<TfClient?> GetTfAsync(string? folder, CancellationToken cancellationToken)
    {
        if (_looked)
        {
            return _tf;
        }

        var configured = _context.Settings.GetValue("tfvc.location", string.Empty);
        var tool = await _locator(_runner).FindAsync(configured, cancellationToken).ConfigureAwait(false);
        _looked = true;
        _tf = tool is null ? null : new TfClient(tool, _runner, _output);
        if (tool is not null)
        {
            _output.AppendLine($"Using {tool.Path}.");
            _problem = null;
            return _tf;
        }

        _problem = string.IsNullOrWhiteSpace(configured)
            ? "No tf command-line client was found: install the classic IDE's Team Explorer (Windows) or Team Explorer Everywhere (any system), or set tfvc.location."
            : $"tfvc.location is {configured}, which doesn't exist.";
        _output.AppendLine(_problem);

        // A local workspace leaves a $tf (or .tf) folder above its files: then the user surely expects TFVC to work.
        if (!string.IsNullOrWhiteSpace(configured) || (folder is not null && HasLocalWorkspaceFolder(folder)))
        {
            Track(_context.Window.ShowNotificationAsync(NotificationSeverity.Warning, "TFVC: " + _problem, cancellationToken: _lifetime.Token));
        }

        return null;
    }

    private static bool HasLocalWorkspaceFolder(string folder)
    {
        for (var current = new DirectoryInfo(folder); current is not null; current = current.Parent)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "$tf")) || Directory.Exists(Path.Combine(current.FullName, ".tf")))
            {
                return true;
            }
        }

        return false;
    }

    private void Close(string? why)
    {
        Interlocked.Exchange(ref _registration, null)?.Dispose();
        Volatile.Write(ref _workspace, null);
        _problem = why ?? _problem;
        if (why is not null)
        {
            _output.AppendLine(why);
        }

        _window.Render();
    }

    /// <summary>
    /// Edited files: one that isn't pending yet may be now (a local workspace's), so the changes are read again once edits
    /// settle. A server workspace's read-only files are checked out before they're edited (<see cref="Tfvc.CheckOut"/>).
    /// </summary>
    private Task OnEditedAsync(IReadOnlyList<string> uris, CancellationToken cancellationToken)
    {
        if (Workspace is { } workspace && uris.Select(ToPath).OfType<string>().Any(p => workspace.Contains(p) && workspace.PendingChange(p) is null))
        {
            ScheduleRefresh();
        }

        return Task.CompletedTask;
    }

    private void ScheduleRefresh()
    {
        var delay = new CancellationTokenSource();
        Interlocked.Exchange(ref _refreshDelay, delay)?.Cancel();
        Track(RefreshLaterAsync(delay.Token));
    }

    private async Task RefreshLaterAsync(CancellationToken delayToken)
    {
        try
        {
            await Task.Delay(RefreshDelay, delayToken).ConfigureAwait(false);
            if (Workspace is { } workspace)
            {
                await workspace.RefreshAsync(_lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (TfException ex)
        {
            Report(ex);
        }
    }

    private async Task<object?> GetLatestAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var workspace = await RequireWorkspaceAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var done = await _context.Window.WithProgressAsync(
                "Getting the latest version",
                (_, ct) => workspace.Tf.GetLatestAsync(workspace.Root, ct),
                cancellable: true,
                cancellationToken).ConfigureAwait(false);
            Track(_context.Window.ShowNotificationAsync(NotificationSeverity.Info, "TFVC: " + (done.Length > 0 ? done : "Got the latest version."), cancellationToken: _lifetime.Token));
            return done;
        }
        finally
        {
            await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Connect to TFVC Workspace…: the folder it opened, or null.</summary>
    private async Task<object?> ConnectAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (_tf is null)
        {
            _looked = false; // tf may have been installed since
        }

        var tf = await GetTfAsync(null, cancellationToken).ConfigureAwait(false) ?? throw new TfvcMessage(_problem ?? "No tf command-line client was found.");
        var folder = await _connector.ConnectAsync(tf, Workspace?.Info.Collection, cancellationToken).ConfigureAwait(false);
        if (folder is not null)
        {
            await _context.Commands.ExecuteAsync("workbench.view." + PendingChangesWindow.ViewId, cancellationToken).ConfigureAwait(false);
        }

        return folder;
    }

    private async Task<object?> CheckOutAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var (workspace, paths) = await FilesArgumentAsync(invocation, cancellationToken).ConfigureAwait(false);
        await workspace.Tf.CheckOutAsync(paths, cancellationToken).ConfigureAwait(false);
        await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        return Result(paths);
    }

    private async Task<object?> UndoAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var (workspace, paths) = await FilesArgumentAsync(invocation, cancellationToken).ConfigureAwait(false);
        if (paths.Any(p => workspace.PendingChange(p) is null))
        {
            await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
            paths = [.. paths.Where(p => workspace.PendingChange(p) is not null)];
            if (paths.Count == 0)
            {
                throw new TfvcMessage("They have no pending changes.");
            }
        }

        var what = paths.Count == 1 ? Path.GetFileName(paths[0]) : $"{paths.Count} files";
        var choice = await _context.Window.ShowMessageAsync(
            new MessageOptions($"Undo pending changes to {what}?", ["Undo Changes", "Cancel"])
            {
                Title = "Undo Pending Changes",
                Detail = $"Your edits to {(paths.Count == 1 ? "it" : "them")} are lost.",
                Severity = NotificationSeverity.Warning,
                DefaultButton = "Cancel",
            },
            cancellationToken).ConfigureAwait(false);
        if (choice != "Undo Changes")
        {
            return false;
        }

        await workspace.Tf.UndoAsync(paths, cancellationToken).ConfigureAwait(false);
        await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Detected changes become pending: new files are added, missing ones deleted.</summary>
    private async Task<object?> IncludeAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var (workspace, paths) = await FilesArgumentAsync(invocation, cancellationToken).ConfigureAwait(false);
        var deleted = paths.Where(p => workspace.DetectedChange(p) is { } change && change.ChangeTypes.Contains("delete")).ToList();
        var added = paths.Except(deleted).ToList();
        if (deleted.Count > 0)
        {
            await workspace.Tf.DeleteAsync(deleted, cancellationToken).ConfigureAwait(false);
        }

        if (added.Count > 0)
        {
            await workspace.Tf.AddAsync(added, cancellationToken).ConfigureAwait(false);
        }

        await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        return Result(paths);
    }

    /// <summary>Pending changes leave the next check-in (Exclude), or come back to it (Include).</summary>
    private async Task<object?> SetExcludedAsync(CommandInvocation invocation, bool excluded, CancellationToken cancellationToken)
    {
        var (workspace, paths) = await FilesArgumentAsync(invocation, cancellationToken).ConfigureAwait(false);
        workspace.SetExcluded(paths, excluded);
        return Result(paths);
    }

    /// <summary>Each file compared with its workspace version, in the IDE's diff (sourceControl.openChange, API 1.4.0).</summary>
    private async Task<object?> CompareAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var (_, paths) = await FilesArgumentAsync(invocation, cancellationToken).ConfigureAwait(false);
        foreach (var path in paths)
        {
            await _context.Commands.ExecuteAsync("sourceControl.openChange", cancellationToken, TfvcWorkspace.ProviderId, path).ConfigureAwait(false);
        }

        return Result(paths);
    }

    private async Task<object?> HistoryAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var (workspace, paths) = await FilesArgumentAsync(invocation, cancellationToken).ConfigureAwait(false);
        var history = await workspace.Tf.GetHistoryAsync(paths[0], cancellationToken).ConfigureAwait(false);
        _output.Show();
        return history;
    }

    private async Task<TfvcWorkspace> RequireWorkspaceAsync(CancellationToken cancellationToken)
    {
        if (Workspace is null || _folder is null)
        {
            try
            {
                await DetectAsync(force: false, report: true, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (TfException or TfvcMessage or OperationCanceledException))
            {
                _context.Log.Info($"No solution: {ex.Message}");
                _problem = "This window has no solution to track.";
            }
        }

        return Workspace ?? throw new TfvcMessage(_problem ?? "The open solution isn't in a TFVC workspace.");
    }

    /// <summary>
    /// The files a command is for: a path (the Source Control Providers window's menu) or a <c>file:</c> URI (the editor's
    /// menu) first, or the Pending Changes window's row menu's arguments (its view id, a table, the rows' paths).
    /// </summary>
    private async Task<(TfvcWorkspace Workspace, List<string> Paths)> FilesArgumentAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        List<string> paths = invocation.Arg<string>(0) == PendingChangesWindow.ViewId
            ? [.. _window.Expand(invocation.Arg<string>(1) ?? string.Empty, invocation.Arg<string[]>(2) ?? []).Select(ToPath).OfType<string>()]
            : ToPath(invocation.Arg<string>(0)) is { } path ? [path] : [];
        if (paths.Count == 0)
        {
            throw new TfvcMessage("Run it from a file's menu.");
        }

        var workspace = await RequireWorkspaceAsync(cancellationToken).ConfigureAwait(false);
        return paths.FirstOrDefault(p => !workspace.Contains(p)) is { } outside
            ? throw new TfvcMessage($"{Path.GetFileName(outside)} isn't in the workspace's folder {workspace.Root}.")
            : (workspace, paths);
    }

    /// <summary>The window's shelveset a row menu's command is for: its first row's <c>name;owner</c>.</summary>
    private Tf.TfShelveset? ShelvesetArgument(CommandInvocation invocation) =>
        (invocation.Arg<string[]>(2) ?? []).FirstOrDefault() is { } spec ? _window.ShelvesetOf(spec) : null;

    /// <summary>Opens the Pending Changes window on a page.</summary>
    private async Task<object?> ShowWindowAsync(PendingChangesWindow.Page page, CancellationToken cancellationToken)
    {
        _window.Show(page);
        await _context.Commands.ExecuteAsync("workbench.view." + PendingChangesWindow.ViewId, cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>A command's result: the path, or the paths when there are several.</summary>
    private static object Result(List<string> paths) => paths.Count == 1 ? paths[0] : paths;

    private static string? ToPath(string? argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            return null;
        }

        if (argument.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(argument, UriKind.Absolute, out var uri) && uri.IsFile ? Path.GetFullPath(uri.LocalPath) : null;
        }

        return Path.IsPathFullyQualified(argument) ? Path.GetFullPath(argument) : null;
    }

    /// <summary>Registers a command whose failures the user sees as a notification, not as an error of the IDE.</summary>
    private void Register(string id, Func<CommandInvocation, CancellationToken, Task<object?>> handler) =>
        _context.Subscriptions.Add(_context.Commands.Register(id, (invocation, ct) => GuardAsync(ct => handler(invocation, ct), ct)));

    /// <summary>
    /// Runs what the user asked for (a command, a click in the Pending Changes window) and shows its failure: a message
    /// as a warning, a sign-in tf needs in a terminal and then once more, any other tf failure with its output.
    /// </summary>
    private async Task<T?> GuardAsync<T>(Func<CancellationToken, Task<T?>> handler, CancellationToken ct)
    {
        for (var signedIn = false; ; signedIn = true)
        {
            try
            {
                return await handler(ct).ConfigureAwait(false);
            }
            catch (TfvcMessage ex)
            {
                Track(_context.Window.ShowNotificationAsync(NotificationSeverity.Warning, "TFVC: " + ex.Message, cancellationToken: _lifetime.Token));
                return default;
            }
            catch (TfException ex) when (ex.SignIn && !signedIn && _tf is { } tf && SignInCollection is { } collection)
            {
                // tf's sign-in in a terminal, then the command once more.
                if (!await _signIn.SignInAsync(tf, collection, "Sign In to TFVC", "the command runs again when it's done.", ct).ConfigureAwait(false))
                {
                    return default;
                }
            }
            catch (TfException ex)
            {
                Report(ex);
                return default;
            }
        }
    }

    /// <summary>The collection to sign in to: the open workspace's, else the one the user last named.</summary>
    private string? SignInCollection => Workspace?.Info.Collection ?? _connector.LastCollection;

    /// <summary>Shows a tf failure, with the way to its whole output.</summary>
    private void Report(TfException ex)
    {
        _context.Log.Warning(ex.Message);
        Track(ShowFailureAsync(ex));
    }

    private async Task ShowFailureAsync(TfException ex)
    {
        // A refresh in the background isn't the user's doing: its sign-in is a notification's button, not a question.
        var signIn = ex.SignIn && _tf is not null && SignInCollection is not null;
        string[] actions = signIn ? [TfSignIn.SignInInTerminal, "Show Output"] : ["Show Output"];
        switch (await _context.Window.ShowNotificationAsync(NotificationSeverity.Error, "TFVC: " + ex.Message, actions, _lifetime.Token).ConfigureAwait(false))
        {
            case "Show Output":
                _output.Show();
                break;
            case TfSignIn.SignInInTerminal when _tf is { } tf && SignInCollection is { } collection:
                if (await _signIn.SignInAsync(tf, collection, "Sign In to TFVC", string.Empty, _lifetime.Token, ask: false).ConfigureAwait(false))
                {
                    await DetectAsync(force: true, report: false, _lifetime.Token).ConfigureAwait(false);
                }

                break;
        }
    }

    private void Track(Task task)
    {
        lock (_background)
        {
            _background.RemoveAll(t => t.IsCompleted);
            _background.Add(task.ContinueWith(
                t =>
                {
                    if (t.Exception?.InnerException is { } ex and not OperationCanceledException)
                    {
                        _context.Log.Error(ex.ToString());
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default));
        }
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

/// <summary>Something the user can act on, shown as a warning (no file, no workspace).</summary>
internal sealed class TfvcMessage(string message) : Exception(message);
