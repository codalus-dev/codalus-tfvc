using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// TFVC through the user's tf. When a solution (or folder) opens, <c>tf workfold</c> says whether it's in a workspace; if
/// it is, the working folder that holds it becomes a source control provider. Editing a read-only file (a server
/// workspace's) checks it out first, unless <c>tfvc.checkOutOnEdit</c> is off.
/// </summary>
public sealed class TfvcPlugin : ICodalusPlugin
{
    private readonly IProcessRunner _runner;
    private readonly Func<IProcessRunner, TfLocator> _locator;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _detecting = new(1, 1);
    private readonly HashSet<string> _checkingOut = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Task> _background = [];
    private IPluginContext _context = null!;
    private IOutputChannel _output = null!;
    private WorkspaceConnector _connector = null!;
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

    /// <summary>How long edits settle before the changes are read again.</summary>
    internal TimeSpan RefreshDelay { get; set; } = TimeSpan.FromSeconds(1.5);

    /// <summary>The workspace's provider, when the open solution is in one.</summary>
    internal TfvcWorkspace? Workspace => Volatile.Read(ref _workspace);

    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        _context = context;
        _output = context.Window.CreateOutputChannel("TFVC");
        _connector = new WorkspaceConnector(context);

        Register("tfvc.refresh", async (_, ct) =>
        {
            _looked = false; // tf may have been installed since
            _folder = null;
            return (await RequireWorkspaceAsync(ct).ConfigureAwait(false)).Status.Pending.Count;
        });
        Register("tfvc.getLatest", GetLatestAsync);
        Register("tfvc.connect", ConnectAsync);
        Register("tfvc.checkOut", CheckOutAsync);
        Register("tfvc.undo", UndoAsync);
        Register("tfvc.include", IncludeAsync);
        Register("tfvc.history", HistoryAsync);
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
                workspace = new TfvcWorkspace(tf, info, root, _context.SourceControl);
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
    }

    /// <summary>
    /// Edited files: a read-only one (a server workspace's) is checked out first, and a file that isn't pending yet may be
    /// now (a local workspace's), so the changes are read again once edits settle.
    /// </summary>
    private async Task OnEditedAsync(IReadOnlyList<string> uris, CancellationToken cancellationToken)
    {
        if (Workspace is not { } workspace)
        {
            return;
        }

        var paths = uris.Select(ToPath).OfType<string>().Where(workspace.Contains).Where(p => workspace.PendingChange(p) is null).Distinct().ToList();
        if (paths.Count == 0)
        {
            return;
        }

        if (_context.Settings.GetValue("tfvc.checkOutOnEdit", true))
        {
            List<string> readOnly;
            lock (_checkingOut)
            {
                readOnly = [.. paths.Where(p => File.Exists(p) && File.GetAttributes(p).HasFlag(FileAttributes.ReadOnly) && _checkingOut.Add(p))];
            }

            if (readOnly.Count > 0)
            {
                try
                {
                    await workspace.Tf.CheckOutAsync(readOnly, cancellationToken).ConfigureAwait(false);
                    _output.AppendLine("Checked out for edit: " + string.Join(", ", readOnly.Select(Path.GetFileName)));
                }
                catch (TfException ex)
                {
                    Report(ex);
                }
                finally
                {
                    lock (_checkingOut)
                    {
                        _checkingOut.ExceptWith(readOnly);
                    }
                }
            }
        }

        ScheduleRefresh();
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
        return await _connector.ConnectAsync(tf, Workspace?.Info.Collection, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object?> CheckOutAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var (workspace, path) = await FileArgumentAsync(invocation, cancellationToken).ConfigureAwait(false);
        await workspace.Tf.CheckOutAsync([path], cancellationToken).ConfigureAwait(false);
        await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        return path;
    }

    private async Task<object?> UndoAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var (workspace, path) = await FileArgumentAsync(invocation, cancellationToken).ConfigureAwait(false);
        if (workspace.PendingChange(path) is null)
        {
            await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
            if (workspace.PendingChange(path) is null)
            {
                throw new TfvcMessage($"{Path.GetFileName(path)} has no pending changes.");
            }
        }

        var choice = await _context.Window.ShowNotificationAsync(
            NotificationSeverity.Warning,
            $"Undo the pending changes to {Path.GetFileName(path)}? Your edits to it are lost.",
            ["Undo"],
            cancellationToken).ConfigureAwait(false);
        if (choice != "Undo")
        {
            return false;
        }

        await workspace.Tf.UndoAsync([path], cancellationToken).ConfigureAwait(false);
        await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>A detected change becomes pending: a new file is added, a missing one deleted.</summary>
    private async Task<object?> IncludeAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var (workspace, path) = await FileArgumentAsync(invocation, cancellationToken).ConfigureAwait(false);
        if (workspace.DetectedChange(path) is { } change && change.ChangeTypes.Contains("delete"))
        {
            await workspace.Tf.DeleteAsync([path], cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await workspace.Tf.AddAsync([path], cancellationToken).ConfigureAwait(false);
        }

        await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        return path;
    }

    private async Task<object?> HistoryAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var (workspace, path) = await FileArgumentAsync(invocation, cancellationToken).ConfigureAwait(false);
        var history = await workspace.Tf.GetHistoryAsync(path, cancellationToken).ConfigureAwait(false);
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
    /// The file a command is for: its first argument, a path (the Source Control Providers window's menu) or a <c>file:</c>
    /// URI (the editor's menu).
    /// </summary>
    private async Task<(TfvcWorkspace Workspace, string Path)> FileArgumentAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var path = ToPath(invocation.Arg<string>(0)) ?? throw new TfvcMessage("Run it from a file's menu.");
        var workspace = await RequireWorkspaceAsync(cancellationToken).ConfigureAwait(false);
        return workspace.Contains(path) ? (workspace, path) : throw new TfvcMessage($"{Path.GetFileName(path)} isn't in the workspace's folder {workspace.Root}.");
    }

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
        _context.Subscriptions.Add(_context.Commands.Register(id, async (invocation, ct) =>
        {
            try
            {
                return await handler(invocation, ct).ConfigureAwait(false);
            }
            catch (TfvcMessage ex)
            {
                Track(_context.Window.ShowNotificationAsync(NotificationSeverity.Warning, "TFVC: " + ex.Message, cancellationToken: _lifetime.Token));
                return null;
            }
            catch (TfException ex)
            {
                Report(ex);
                return null;
            }
        }));

    /// <summary>Shows a tf failure, with the way to its whole output.</summary>
    private void Report(TfException ex)
    {
        _context.Log.Warning(ex.Message);
        Track(ShowFailureAsync(ex.Message));
    }

    private async Task ShowFailureAsync(string message)
    {
        if (await _context.Window.ShowNotificationAsync(NotificationSeverity.Error, "TFVC: " + message, ["Show Output"], _lifetime.Token).ConfigureAwait(false) == "Show Output")
        {
            _output.Show();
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
