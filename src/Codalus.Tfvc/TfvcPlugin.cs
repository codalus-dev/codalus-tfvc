using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// TFVC through the user's tf. When a solution (or folder) opens, <c>tf workfold</c> says whether it's in a workspace; if
/// it is, the workspace becomes a source control provider, with the pending changes of all of its working folders, and the
/// current workspace of Team Explorer and the Source Control Explorer (their Workspace drop-downs switch to another).
/// Editing or saving a read-only file (a server workspace's) checks it out first, or asks, as <c>tfvc.editing</c> and
/// <c>tfvc.saving</c> say (<see cref="Tfvc.CheckOut"/>).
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
    private ConflictResolver _conflicts = null!;
    private TeamExplorer _window = null!;
    private SourceControlExplorer _explorer = null!;
    private HistoryWindow _history = null!;
    private readonly TfActivity _activity = new();
    private readonly SolutionScanner _solutions = new();
    private IReadOnlyList<string> _workspaces = [];
    private IDisposable? _registration;
    private TfvcWorkspace? _workspace;
    private TfClient? _tf;
    private bool _looked;
    private string? _folder;
    private string? _problem;
    private CancellationTokenSource? _refreshDelay;
    private FolderWatcher? _watcher;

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

    /// <summary>The solutions Team Explorer's Home lists. For tests.</summary>
    internal SolutionScanner Solutions => _solutions;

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
        var host = new Host(this);
        _conflicts = new ConflictResolver(context, host);
        _window = new TeamExplorer(context, host);
        _history = new HistoryWindow(context, host, (work, ct) => GuardAsync<object?>(async ct => { await work(ct).ConfigureAwait(false); return null; }, ct));
        _explorer = new SourceControlExplorer(context, host, _output, _history);
        try
        {
            context.Subscriptions.Add(context.Window.OnViewEvent(TeamExplorer.ViewId, (e, ct) => GuardAsync<object?>(async ct => { await _window.OnEventAsync(e, ct).ConfigureAwait(false); return null; }, ct)));
            context.Subscriptions.Add(context.Window.OnViewEvent(SourceControlExplorer.ViewId, (e, ct) => GuardAsync<object?>(async ct => { await _explorer.OnEventAsync(e, ct).ConfigureAwait(false); return null; }, ct)));
        }
        catch (NotSupportedException)
        {
            // No declarative views here: the Source Control Providers window still shows the changes.
        }

        _activity.Changed += OnActivity;
        _solutions.Changed += OnSolutionsFound;
        context.Subscriptions.Add(new Unsubscribe(() =>
        {
            _activity.Changed -= OnActivity;
            _solutions.Changed -= OnSolutionsFound;
        }));
        _window.Render();

        Register("tfvc.refresh", async (_, ct) =>
        {
            _looked = false; // tf may have been installed since
            _folder = null;
            Workspace?.Tf.ForgetWorkspaceFiles(); // another tf may have got files since
            var workspace = await RequireWorkspaceAsync(ct).ConfigureAwait(false);
            if (_window.Current == TeamExplorer.Page.Conflicts || workspace.Conflicts.Count > 0)
            {
                await workspace.ReadConflictsAsync(ct).ConfigureAwait(false);
            }

            return workspace.Status.Pending.Count;
        });
        Register("tfvc.getLatest", GetLatestAsync);
        Register("tfvc.resolveConflicts", async (_, ct) =>
        {
            var workspace = await RequireWorkspaceAsync(ct).ConfigureAwait(false);
            await ShowWindowAsync(TeamExplorer.Page.Conflicts, ct).ConfigureAwait(false);
            await workspace.RefreshAsync(ct).ConfigureAwait(false);
            return (await workspace.ReadConflictsAsync(ct).ConfigureAwait(false)).Count;
        });
        foreach (var action in TeamExplorer.ConflictActions)
        {
            Register("tfvc.conflict." + action, async (invocation, ct) =>
            {
                await _window.ResolveAsync(action, _window.Expand(TeamExplorer.ConflictsTable, invocation.Arg<string[]>(2) ?? []), ct).ConfigureAwait(false);
                return null;
            });
        }

        Register("tfvc.connect", ConnectAsync);
        Register("tfvc.manageWorkspaces", ManageWorkspacesAsync);
        Register("tfvc.checkOut", CheckOutAsync);
        Register("tfvc.undo", UndoAsync);
        Register("tfvc.include", IncludeAsync);
        Register("tfvc.history", HistoryAsync);
        Register("tfvc.compare", CompareAsync);
        Register("tfvc.exclude", (invocation, ct) => SetExcludedAsync(invocation, excluded: true, ct));
        Register("tfvc.includeExcluded", (invocation, ct) => SetExcludedAsync(invocation, excluded: false, ct));
        Register("tfvc.showPendingChanges", async (_, ct) => await ShowWindowAsync(TeamExplorer.Page.Pending, ct).ConfigureAwait(false));
        Register("tfvc.showTeamExplorer", async (_, ct) => await ShowWindowAsync(TeamExplorer.Page.Home, ct).ConfigureAwait(false));
        Register("tfvc.showSourceControlExplorer", async (invocation, ct) =>
        {
            if (Workspace is null)
            {
                await DetectAsync(force: false, report: false, ct).ConfigureAwait(false);
            }

            await _explorer.ShowAsync(invocation.Arg<string>(0) is { } path && path.StartsWith('$') ? path : null, ct).ConfigureAwait(false);
            return _explorer.Current;
        });
        foreach (var action in SourceControlExplorer.Actions)
        {
            Register("tfvc.sce." + action, (invocation, ct) => _explorer.ActAsync(action, invocation.Arg<string[]>(2) ?? (invocation.Arg<string>(0) is { } item && item.StartsWith('$') ? [item] : []), ct));
        }

        foreach (var action in HistoryWindow.Actions)
        {
            Register("tfvc.changeset." + action, async (invocation, ct) =>
            {
                await _history.ActAsync(action, invocation.Arg<string>(0), invocation.Arg<string>(1), invocation.Arg<string[]>(2) ?? [], ct).ConfigureAwait(false);
                return null;
            });
        }

        Register("tfvc.shelve", async (_, ct) =>
        {
            await RequireWorkspaceAsync(ct).ConfigureAwait(false);
            return await ShowWindowAsync(TeamExplorer.Page.Shelve, ct).ConfigureAwait(false);
        });
        Register("tfvc.findShelvesets", async (_, ct) =>
        {
            await RequireWorkspaceAsync(ct).ConfigureAwait(false);
            await ShowWindowAsync(TeamExplorer.Page.Shelvesets, ct).ConfigureAwait(false);
            await _window.OnEventAsync(new ViewEvent("find", "click"), ct).ConfigureAwait(false);
            return null;
        });

        Register("tfvc.myWork", async (_, ct) =>
        {
            await RequireWorkspaceAsync(ct).ConfigureAwait(false);
            await ShowWindowAsync(TeamExplorer.Page.MyWork, ct).ConfigureAwait(false);
            await _window.ShowMyWorkAsync(ct).ConfigureAwait(false);
            return null;
        });
        Register("tfvc.resume", async (invocation, ct) =>
        {
            await _window.ResumeAsync(ShelvesetArgument(invocation), ct).ConfigureAwait(false);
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
            await _window.CompareShelvedAsync(_window.Expand(TeamExplorer.ShelvedTable, invocation.Arg<string[]>(2) ?? []), ct).ConfigureAwait(false);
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
        Interlocked.Exchange(ref _watcher, null)?.Dispose();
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

    /// <summary>A tf command started or ended: the busy bars.</summary>
    private void OnActivity(object? sender, EventArgs e)
    {
        _window.Render();
        _explorer.Render();
    }

    private void OnSolutionsFound(object? sender, EventArgs e) => _window.Render();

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
            var folder = FolderOf(solution);
            if (!force && string.Equals(folder, _folder, StringComparison.Ordinal))
            {
                await FollowProjectsAsync(cancellationToken).ConfigureAwait(false);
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
            if (workspace is null || workspace.Tf != tf || !string.Equals(workspace.Root, root, StringComparison.Ordinal) || workspace.Info != info)
            {
                workspace = Use(tf, info, root);
                _output.AppendLine($"{root} ({mapping.ServerPath}) is in the workspace {info.Name}{(info.Collection is null ? string.Empty : " on " + info.Collection)}.");
            }

            await ReadAsync(workspace, solution, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Makes a workspace current: the source control provider, Team Explorer's and the Source Control Explorer's.</summary>
    private TfvcWorkspace Use(TfClient tf, TfWorkspaceInfo info, string root)
    {
        Close(null);
        var workspace = new TfvcWorkspace(tf, info, root, _context.SourceControl, DataFolder) { CheckOut = _checkOut, PendNewFiles = () => _context.Settings.GetValue("tfvc.pendNewFiles", true) };
        workspace.Changed += (_, _) =>
        {
            _window.Render();
            _explorer.Render();
        };
        _registration = _context.SourceControl.RegisterProvider(TfvcWorkspace.ProviderId, $"TFVC: {info.Name}", root, workspace);
        workspace.Publish();
        Volatile.Write(ref _workspace, workspace);
        _explorer.OnWorkspaceChanged();
        if (info.Collection is { } collection)
        {
            Track(ReadWorkspacesAsync(tf, collection, _lifetime.Token));
        }

        return workspace;
    }

    /// <summary>The user's workspaces on the collection, for the Workspace drop-downs.</summary>
    private async Task ReadWorkspacesAsync(TfClient tf, string collection, CancellationToken cancellationToken)
    {
        try
        {
            _workspaces = await tf.GetWorkspacesAsync(collection, cancellationToken).ConfigureAwait(false);
            _window.Render();
            _explorer.Render();
        }
        catch (TfException ex)
        {
            _context.Log.Info($"No workspaces to switch to: {ex.Message}");
        }
    }

    /// <summary>
    /// Makes another of the user's workspaces on the collection current (or reads the current one again, after its working
    /// folders changed). The open solution stays open; its working folder leads if it's in the workspace.
    /// </summary>
    private async Task SwitchWorkspaceAsync(string name, CancellationToken cancellationToken)
    {
        var current = Workspace;
        var tf = current?.Tf ?? _tf ?? throw new TfvcMessage(_problem ?? "No tf command-line client was found.");
        var collection = current?.Info.Collection ?? _connector.LastCollection ?? throw new TfvcMessage("The workspace's collection isn't known.");
        var info = await tf.GetWorkspaceAsync(collection, name, cancellationToken).ConfigureAwait(false)
            ?? throw new TfvcMessage($"The workspace {name} has no working folders.");
        info = info with { Collection = info.Collection ?? collection };
        var mapping = (_folder is { } folder ? info.Mappings.Where(m => TfvcWorkspace.IsUnder(folder, m.LocalPath)).MaxBy(m => m.LocalPath.Length) : null)
            ?? info.Mappings.FirstOrDefault(m => Directory.Exists(m.LocalPath))
            ?? info.Mappings[0];
        var workspace = Use(tf, info, Path.TrimEndingDirectorySeparator(Path.GetFullPath(mapping.LocalPath)));
        _output.AppendLine($"The workspace {info.Name} is current.");
        await ReadAsync(workspace, await SolutionAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    private async Task<WorkspaceSolution?> SolutionAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _context.Workspace.GetSolutionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null; // a host without solutions
        }
    }

    /// <summary>
    /// Reads a workspace's changes. In a server workspace tf finds no new files, so the plugin looks for them in the
    /// solution's folders, now and whenever a file appears or goes there.
    /// </summary>
    private async Task ReadAsync(TfvcWorkspace workspace, WorkspaceSolution? solution, CancellationToken cancellationToken)
    {
        var server = workspace.DetectIn is null ? IsServerAsync(workspace, cancellationToken) : Task.FromResult(true);
        await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        if (await server.ConfigureAwait(false) && Follow(workspace, solution))
        {
            await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> IsServerAsync(TfvcWorkspace workspace, CancellationToken cancellationToken)
    {
        if (workspace.Info.Collection is not { } collection || HasLocalWorkspaceFolder(workspace.Root))
        {
            return false;
        }

        try
        {
            return await workspace.Tf.IsServerWorkspaceAsync(collection, workspace.Info.Name, cancellationToken).ConfigureAwait(false);
        }
        catch (TfException ex)
        {
            _context.Log.Info($"Whether {workspace.Info.Name} is a server workspace isn't known: {ex.Message}");
            return false;
        }
    }

    /// <summary>Looks for a server workspace's new files in the solution's folders, and watches them; true when these are new.</summary>
    private bool Follow(TfvcWorkspace workspace, WorkspaceSolution? solution)
    {
        List<string> folders =
        [
            .. new[] { FolderOf(solution) }.Concat((solution?.Projects ?? []).Select(p => Path.GetDirectoryName(p.Path)))
                .OfType<string>()
                .Where(f => workspace.Contains(f) && Directory.Exists(f))
                .Distinct(ExcludedChanges.PathComparer)
                .Order(ExcludedChanges.PathComparer),
        ];
        if (workspace.DetectIn is { } before && before.SequenceEqual(folders))
        {
            return false;
        }

        workspace.DetectIn = folders;
        var watcher = new FolderWatcher(workspace, folders, ScheduleRefresh, _context.Log);
        Interlocked.Exchange(ref _watcher, watcher)?.Dispose();
        return true;
    }

    private static string? FolderOf(WorkspaceSolution? solution) =>
        solution is null ? null : Directory.Exists(solution.Path) ? solution.Path : Path.GetDirectoryName(solution.Path);

    /// <summary>The open solution's projects were read: those outside its folder have new files too.</summary>
    private async Task FollowProjectsAsync(CancellationToken cancellationToken)
    {
        if (Workspace is { DetectIn: not null } workspace && Follow(workspace, await SolutionAsync(cancellationToken).ConfigureAwait(false)))
        {
            ScheduleRefresh();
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
        _tf = tool is null ? null : new TfClient(tool, _runner, _output, _activity);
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
        Interlocked.Exchange(ref _watcher, null)?.Dispose();
        Interlocked.Exchange(ref _registration, null)?.Dispose();
        Volatile.Write(ref _workspace, null);
        _problem = why ?? _problem;
        if (why is not null)
        {
            _output.AppendLine(why);
        }

        _window.Render();
        _explorer.Render();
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
        return await _conflicts.GetAsync(
            workspace,
            "Getting the latest version",
            ct => workspace.Tf.GetLatestAsync(workspace.Roots, ct, _conflicts.AutoMerge),
            cancellationToken).ConfigureAwait(false);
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
            await _context.Commands.ExecuteAsync("workbench.view." + TeamExplorer.ViewId, cancellationToken).ConfigureAwait(false);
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
        var (_, paths) = await FilesArgumentAsync(invocation, cancellationToken).ConfigureAwait(false);
        await _history.ShowAsync(paths[0], Directory.Exists(paths[0]), cancellationToken).ConfigureAwait(false);
        return paths[0];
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
    /// menu) first, or Team Explorer's row menu's arguments (its view id, a table, the rows' paths).
    /// </summary>
    private async Task<(TfvcWorkspace Workspace, List<string> Paths)> FilesArgumentAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        List<string> paths = invocation.Arg<string>(0) == TeamExplorer.ViewId
            ? [.. _window.Expand(invocation.Arg<string>(1) ?? string.Empty, invocation.Arg<string[]>(2) ?? []).Select(ToPath).OfType<string>()]
            : ToPath(invocation.Arg<string>(0)) is { } path ? [path] : [];
        if (paths.Count == 0)
        {
            throw new TfvcMessage("Run it from a file's menu.");
        }

        var workspace = await RequireWorkspaceAsync(cancellationToken).ConfigureAwait(false);
        return paths.FirstOrDefault(p => !workspace.Contains(p)) is { } outside
            ? throw new TfvcMessage($"{Path.GetFileName(outside)} isn't in the workspace {workspace.Info.Name}'s working folders.")
            : (workspace, paths);
    }

    /// <summary>The window's shelveset a row menu's command is for: its first row's <c>name;owner</c>.</summary>
    private Tf.TfShelveset? ShelvesetArgument(CommandInvocation invocation) =>
        (invocation.Arg<string[]>(2) ?? []).FirstOrDefault() is { } spec ? _window.ShelvesetOf(spec) : null;

    /// <summary>Opens Team Explorer on a page.</summary>
    private async Task<object?> ShowWindowAsync(TeamExplorer.Page page, CancellationToken cancellationToken)
    {
        _window.Show(page);
        await _context.Commands.ExecuteAsync("workbench.view." + TeamExplorer.ViewId, cancellationToken).ConfigureAwait(false);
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
    /// Runs what the user asked for (a command, a click in Team Explorer or the Source Control Explorer) and shows its failure: a message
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
        var conflicts = Workspace is not null && ex.Details.Contains("conflict", StringComparison.OrdinalIgnoreCase);
        string[] actions = signIn ? [TfSignIn.SignInInTerminal, "Show Output"] : conflicts ? [ConflictResolver.Resolve, "Show Output"] : ["Show Output"];
        switch (await _context.Window.ShowNotificationAsync(NotificationSeverity.Error, "TFVC: " + ex.Message, actions, _lifetime.Token).ConfigureAwait(false))
        {
            case "Show Output":
                _output.Show();
                break;
            case ConflictResolver.Resolve:
                await _context.Commands.ExecuteAsync("tfvc.resolveConflicts", _lifetime.Token).ConfigureAwait(false);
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

    /// <summary>What the windows read from the plugin.</summary>
    private sealed class Host(TfvcPlugin plugin) : ITfvcHost
    {
        public TfvcWorkspace? Workspace => plugin.Workspace;

        public string DataFolder => plugin.DataFolder;

        public string? Problem => plugin._problem;

        public TfActivity Activity => plugin._activity;

        public IReadOnlyList<string> Workspaces => plugin._workspaces;

        public SolutionScanner Solutions => plugin._solutions;

        public Task SwitchWorkspaceAsync(string name, CancellationToken cancellationToken) => plugin.SwitchWorkspaceAsync(name, cancellationToken);

        public Task<bool> SignInAsync(CancellationToken cancellationToken) =>
            plugin._tf is { } tf && plugin.SignInCollection is { } collection
                ? plugin._signIn.SignInAsync(tf, collection, "Sign In to TFVC", string.Empty, cancellationToken, ask: false)
                : Task.FromResult(false);

        public ConflictResolver Conflicts => plugin._conflicts;

        public CancellationToken Lifetime => plugin._lifetime.Token;

        public void Run(Func<CancellationToken, Task> work) => plugin.Track(plugin.GuardAsync<object?>(
            async ct =>
            {
                await work(ct).ConfigureAwait(false);
                return null;
            },
            plugin._lifetime.Token));

        public void Track(Task task) => plugin.Track(task);
    }
}

/// <summary>Something the user can act on, shown as a warning (no file, no workspace).</summary>
internal sealed class TfvcMessage(string message) : Exception(message);
