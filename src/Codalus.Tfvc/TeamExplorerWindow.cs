using System.Globalization;
using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// The Team Explorer tool window, as the classic IDE's: pages under a Back and a Home button, and a busy bar while tf runs.
/// <list type="bullet">
/// <item>Home: the team project and its collection, tiles to the other pages, the Source Control Explorer and the web
/// portal's work items and builds, and the workspace's solutions.</item>
/// <item>Pending Changes (plugin API 1.5.0): Check In, Shelve and Actions at the top, the workspace, the comment, then
/// Included and Excluded Changes as folder trees with the icon theme's icons, Exclude All, Include All, View Options and a
/// "Detected" link. Its other pages: Promote Candidate Changes (the detected ones), Shelve, Find Shelvesets and a
/// shelveset's details (compare a file, unshelve, delete).</item>
/// <item>Settings: the workspaces and the plugin's settings.</item>
/// </list>
/// The trees' rows are files (their paths are the ids) and folders (<c>folder:&lt;path&gt;</c>), with a row menu
/// (<c>view/row</c>). A button stays disabled while what it started runs.
/// </summary>
internal sealed partial class TeamExplorer(IPluginContext context, ITfvcHost host)
{
    /// <summary>The tool window's id: the <c>view</c> context key of its row menus.</summary>
    public const string ViewId = "tfvc.teamExplorer";

    public const string IncludedTable = "included";
    public const string ExcludedTable = "excluded";
    public const string DetectedTable = "detected";
    public const string ShelvesetsTable = "shelvesets";
    public const string ShelvedTable = "shelved";
    public const string ConflictsTable = "conflicts";
    public const string FolderPrefix = "folder:";

    /// <summary>The links to related work items' pages: <c>workItem:123</c>.</summary>
    private const string WorkItemPrefix = "workItem:";

    internal enum Page
    {
        Home,
        Settings,
        Pending,
        Promote,
        Shelve,
        Shelvesets,
        Shelveset,
        Conflicts,
        MyWork,
    }

    /// <summary>A conflict's resolutions: the page's buttons, and its row menu's <c>tfvc.conflict.*</c> commands.</summary>
    public static readonly string[] ConflictActions = ["merge", "takeServer", "keepLocal"];

    private readonly Dictionary<string, List<string>> _selected = new(StringComparer.Ordinal);
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly Stack<Page> _back = new();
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

    internal Page Current { get; private set; } = Page.Home;

    private TfvcWorkspace? Workspace => host.Workspace;

    /// <summary>The boxes' ids change after a check-in or a shelve, so they start empty.</summary>
    private string Generation => _generation.ToString(CultureInfo.InvariantCulture);

    /// <summary>Draws the window again.</summary>
    public void Render()
    {
        try
        {
            ViewNode page;
            lock (_lock)
            {
                page = ViewNodes.Disable(Build(), _running);
            }

            context.Window.SetView(ViewId, host.Activity.Text is { } running ? ViewNodes.WithBusyBar(page, running) : page);
        }
        catch (NotSupportedException)
        {
            // A host without declarative views: the Source Control Providers window still shows the changes.
        }
    }

    /// <summary>Goes to <paramref name="page"/>; Back returns to the page before it.</summary>
    public void Show(Page page)
    {
        lock (_lock)
        {
            if (page != Current)
            {
                _back.Push(Current);
            }

            if (page == Page.Home)
            {
                _back.Clear();
            }
        }

        Current = page;
        Render();
    }

    /// <summary>Handles a click with its button disabled until it's done.</summary>
    public async Task OnEventAsync(ViewEvent e, CancellationToken cancellationToken)
    {
        if (e.Kind != "click")
        {
            await HandleAsync(e, cancellationToken).ConfigureAwait(false);
            return;
        }

        lock (_lock)
        {
            if (!_running.Add(e.ElementId))
            {
                return; // already running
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
    }

    private async Task HandleAsync(ViewEvent e, CancellationToken cancellationToken)
    {
        switch (e.ElementId, e.Kind)
        {
            case ("navBack", "click"):
                lock (_lock)
                {
                    Current = _back.TryPop(out var previous) ? previous : Page.Home;
                }

                Render();
                break;
            case ("navRefresh", "click"):
                host.Solutions.Forget();
                await context.Commands.ExecuteAsync("tfvc.refresh", cancellationToken).ConfigureAwait(false);
                await RefreshMyWorkAsync(cancellationToken).ConfigureAwait(false);
                break;
            case ("myWork", "click"):
                await ShowMyWorkAsync(cancellationToken).ConfigureAwait(false);
                break;
            case (var id, "change") when id.StartsWith("suspendName:", StringComparison.Ordinal):
                lock (_lock)
                {
                    _suspendName = e.Value ?? string.Empty;
                }

                break;
            case ("suspend", "click"):
                await SuspendAsync(cancellationToken).ConfigureAwait(false);
                break;
            case ("resume", "click"):
                await ResumeAsync(SelectedSuspended(), cancellationToken).ConfigureAwait(false);
                break;
            case ("viewSuspended", "click"):
                await OpenShelvesetAsync((SelectedSuspended() ?? throw new TfvcMessage("Select the suspended work first.")).Spec, cancellationToken).ConfigureAwait(false);
                break;
            case ("deleteSuspended", "click"):
                await DeleteShelvesetAsync(SelectedSuspended() ?? throw new TfvcMessage("Select the suspended work first."), cancellationToken).ConfigureAwait(false);
                break;
            case ("navHome", "click"):
                Show(Page.Home);
                break;
            case ("pendingChanges", "click"):
                Show(Page.Pending);
                break;
            case ("settings", "click"):
                Show(Page.Settings);
                break;
            case ("sourceControlExplorer", "click"):
                await context.Commands.ExecuteAsync("tfvc.showSourceControlExplorer", cancellationToken).ConfigureAwait(false);
                break;
            case ("webPortal" or "taskBoard" or "workItems" or "builds", "click") when ProjectUrl(e.ElementId) is { } url:
                await context.Commands.ExecuteAsync("workbench.openExternal", cancellationToken, url).ConfigureAwait(false);
                break;
            case ("workspace", "change") when e.Value is { Length: > 0 } name && name != Workspace?.Info.Name:
                await host.SwitchWorkspaceAsync(name, cancellationToken).ConfigureAwait(false);
                break;
            case ("newSolution", "click"):
                await context.Commands.ExecuteAsync("templates.newSolution", cancellationToken).ConfigureAwait(false);
                break;
            case ("openSolution", "click"):
                await context.Commands.ExecuteAsync("workbench.openSolution", cancellationToken).ConfigureAwait(false);
                break;
            case ("folderView", "click") when Workspace is { } current:
                await context.Commands.ExecuteAsync("workbench.openFolder", cancellationToken, current.Root).ConfigureAwait(false);
                break;
            case ("solutions", "activate") when e.Value is { } solution && File.Exists(solution):
                await context.Commands.ExecuteAsync("workbench.openSolution", cancellationToken, solution).ConfigureAwait(false);
                break;
            case ("rescanSolutions", "click"):
                host.Solutions.Forget();
                Render();
                break;
            case ("openSettings", "click"):
                await context.Commands.ExecuteAsync("workbench.openSettings", cancellationToken).ConfigureAwait(false);
                break;
            case ("showOutput", "click"):
                await context.Commands.ExecuteAsync("tfvc.showOutput", cancellationToken).ConfigureAwait(false);
                break;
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
            case ("overrideCheckIn", "click"):
                await CheckInAsync(cancellationToken, overriding: true).ConfigureAwait(false);
                break;
            case (var id, "change") when id.StartsWith("overrideReason:", StringComparison.Ordinal):
                lock (_lock)
                {
                    _overrideReason = e.Value ?? string.Empty;
                }

                break;
            case (var id, "change") when id.StartsWith(NotePrefix, StringComparison.Ordinal):
                lock (_lock)
                {
                    _notes[id[NotePrefix.Length..]] = e.Value ?? string.Empty;
                }

                break;
            case (var id, "submit") when id.StartsWith("comment:", StringComparison.Ordinal):
                SetComment(e.Value);
                await CheckInAsync(cancellationToken).ConfigureAwait(false);
                break;
            case (var id, "change") when id.StartsWith("comment:", StringComparison.Ordinal) || id.StartsWith("shelveComment:", StringComparison.Ordinal):
                SetComment(e.Value);
                Render(); // Related Work Items lists the numbers it names
                break;
            case ("relatedWorkItems", "change"):
                await SetWorkItemsAsync(e.Value, cancellationToken).ConfigureAwait(false);
                break;
            case (var id, "click") when id.StartsWith(WorkItemPrefix, StringComparison.Ordinal) && ProjectUrl(id) is { } url:
                await context.Commands.ExecuteAsync("workbench.openExternal", cancellationToken, url).ConfigureAwait(false);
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
            case ("excludeAll", "click") when Workspace is { } current:
                current.SetExcluded([.. current.IncludedChanges.Select(c => c.LocalPath)], excluded: true);
                break;
            case ("includeAll", "click") when Workspace is { } current:
                current.SetExcluded([.. current.ExcludedPending.Select(c => c.LocalPath)], excluded: false);
                break;
            case ("viewTree" or "viewList", "click"):
                _list = e.ElementId == "viewList";
                Render();
                break;
            case ("undoAll", "click") when Workspace is { Status.Pending.Count: > 0 } current:
                await context.Commands.ExecuteAsync("tfvc.undo", cancellationToken, ViewId, IncludedTable, current.Status.Pending.Select(c => c.LocalPath).ToArray()).ConfigureAwait(false);
                break;
            case ("detected", "click"):
                Show(Page.Promote);
                break;
            case ("promote", "click"):
                await PromoteAsync(Selected(DetectedTable), cancellationToken).ConfigureAwait(false);
                break;
            case ("promoteAll", "click") when Workspace is { } current:
                await PromoteAsync([.. current.Status.Detected.Select(c => c.LocalPath)], cancellationToken).ConfigureAwait(false);
                break;
            case ("conflicts", "click"):
                await context.Commands.ExecuteAsync("tfvc.resolveConflicts", cancellationToken).ConfigureAwait(false);
                break;
            case ("autoResolve", "click") when Workspace is { } current:
                await host.Conflicts.AutoResolveAsync(current, cancellationToken).ConfigureAwait(false);
                break;
            case ("merge" or "takeServer" or "keepLocal", "click"):
                await ResolveAsync(e.ElementId, Selected(ConflictsTable), cancellationToken).ConfigureAwait(false);
                break;
            case (ConflictsTable, "activate") when e.Value is { } conflict:
                await ResolveAsync("merge", [conflict], cancellationToken).ConfigureAwait(false);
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
                lock (_lock)
                {
                    _back.Clear();
                    _back.Push(Page.Home);
                }

                Current = Page.Pending;
                Render();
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
            case (IncludedTable or ExcludedTable or DetectedTable or ShelvesetsTable or ShelvedTable or ConflictsTable or SuspendedTable, "select"):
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
            case (ShelvesetsTable or SuspendedTable, "activate") when e.Value is { } spec:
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

    /// <summary>Resolves the conflicts of <paramref name="paths"/>; with none selected, the only one there is.</summary>
    public async Task ResolveAsync(string action, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        if (Workspace is not { } current)
        {
            return;
        }

        List<TfConflict> conflicts = [.. current.Conflicts.Where(c => paths.Contains(c.LocalPath, ExcludedChanges.PathComparer))];
        if (conflicts.Count == 0)
        {
            conflicts = current.Conflicts is [var only] ? [only] : throw new TfvcMessage(current.Conflicts.Count == 0 ? "There are no conflicts." : "Select the files to resolve first.");
        }

        if (action != "merge")
        {
            await host.Conflicts.TakeAsync(current, [.. conflicts.Select(c => c.LocalPath)], action == "takeServer", cancellationToken).ConfigureAwait(false);
            return;
        }

        // Each waits for its merge editor, so the page stays usable meanwhile.
        foreach (var conflict in conflicts)
        {
            host.Run(ct => host.Conflicts.MergeAsync(current, conflict, ct));
        }
    }

    public async Task OpenShelvesetAsync(string spec, CancellationToken cancellationToken)
    {
        if (Workspace is not { } current || ShelvesetOf(spec) is not { } shelveset)
        {
            return;
        }

        _shelveset = shelveset;
        _shelved = await current.Tf.GetShelvedChangesAsync(current.Root, shelveset, cancellationToken).ConfigureAwait(false);
        Show(Page.Shelveset);
    }

    public async Task UnshelveAsync(TfShelveset shelveset, CancellationToken cancellationToken)
    {
        if (Workspace is not { } current || await BringBackAsync(current, shelveset, $"Unshelving {shelveset.Name}", cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await context.Window.ShowNotificationAsync(NotificationSeverity.Info, $"TFVC: Unshelved {shelveset.Name}.", cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Unshelves into the workspace and shows Pending Changes; true when conflicts are left to resolve (said already).</summary>
    private async Task<bool> BringBackAsync(TfvcWorkspace current, TfShelveset shelveset, string title, CancellationToken cancellationToken)
    {
        TfException? failure = null;
        try
        {
            await context.Window.WithProgressAsync(title, async (_, ct) =>
            {
                await current.Tf.UnshelveAsync(current.Root, shelveset, ct).ConfigureAwait(false);
                return true;
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (TfException ex) when (!ex.SignIn)
        {
            failure = ex; // conflicts, or something else: the same exit code
        }

        await current.RefreshAsync(cancellationToken).ConfigureAwait(false);
        bool left;
        try
        {
            left = await host.Conflicts.AfterUnshelveAsync(current, shelveset, cancellationToken).ConfigureAwait(false);
        }
        catch (TfException) when (failure is not null)
        {
            throw failure;
        }

        if (failure is not null && !left)
        {
            throw failure;
        }

        Current = Page.Pending;
        Render();
        return left;
    }

    public async Task DeleteShelvesetAsync(TfShelveset shelveset, CancellationToken cancellationToken)
    {
        if (Workspace is not { } current)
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
        bool fromMyWork;
        lock (_lock)
        {
            fromMyWork = Current == Page.MyWork || _back.Contains(Page.MyWork);
        }

        SuspendedWork.KeepComment(host.DataFolder, current.Info.Collection, shelveset.Name, string.Empty);
        if (fromMyWork)
        {
            await ShowMyWorkAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        Current = Page.Shelvesets;
        await FindShelvesetsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Shelved files against the changesets they're based on, in the IDE's diff (<c>workbench.openDiff</c>).</summary>
    public async Task CompareShelvedAsync(IReadOnlyList<string> serverPaths, CancellationToken cancellationToken)
    {
        if (Workspace is not { } current || _shelveset is not { } shelveset)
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

    public TfShelveset? ShelvesetOf(string spec) => _shelvesets.Concat(_suspended ?? []).FirstOrDefault(s => s.Spec == spec);

    private void SetComment(string? value)
    {
        lock (_lock)
        {
            _comment = value ?? string.Empty;
        }
    }

    /// <summary>Related Work Items was edited: the comment names those numbers.</summary>
    private async Task SetWorkItemsAsync(string? value, CancellationToken cancellationToken)
    {
        if (WorkItemReferences.Parse(value) is not { } numbers)
        {
            await context.Window.ShowNotificationAsync(NotificationSeverity.Warning, "TFVC: Related Work Items takes numbers, such as 123, 456.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        lock (_lock)
        {
            _comment = WorkItemReferences.Set(_comment, numbers);
        }

        Render();
    }

    private List<string> Selected(string table)
    {
        lock (_lock)
        {
            return _selected.GetValueOrDefault(table) is { } ids ? [.. Expand(table, ids)] : [];
        }
    }

    private async Task CheckInAsync(CancellationToken cancellationToken, bool overriding = false)
    {
        if (Workspace is not { } current)
        {
            return;
        }

        TfCheckInDetails details;
        lock (_lock)
        {
            details = new TfCheckInDetails(_comment, overriding ? _overrideReason.Trim() : null, new Dictionary<string, string>(_notes, StringComparer.Ordinal));
        }

        if (Refuse(details) is { } why)
        {
            await context.Window.ShowNotificationAsync(NotificationSeverity.Warning, "TFVC: " + why, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        string done;
        try
        {
            done = await context.Window.WithProgressAsync("Checking in", (_, ct) => current.CheckInAsync(details, ct), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await context.Window.ShowNotificationAsync(NotificationSeverity.Warning, "TFVC: " + ex.Message, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (TfException ex) when (ex.Stopped is { } stopped)
        {
            // The page says why, and takes the reason or the notes.
            lock (_lock)
            {
                _stopped = (current.Info.Name, stopped);
            }

            Show(Page.Pending);
            return;
        }

        lock (_lock)
        {
            _stopped = null;
            _overrideReason = string.Empty;
            _notes.Clear();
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
        if (Workspace is { Status.Detected.Count: 0 })
        {
            Current = Page.Pending;
            Render();
        }
    }

    private async Task ShelveAsync(CancellationToken cancellationToken)
    {
        if (Workspace is not { } current)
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
        var done = await context.Window.WithProgressAsync($"Shelving {name}", (_, ct) => current.Tf.ShelveAsync(current.Roots, name, comment, paths, _preserve, ct), cancellationToken: cancellationToken).ConfigureAwait(false);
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
        Current = Page.Pending;
        Render();
        await context.Window.ShowNotificationAsync(NotificationSeverity.Info, "TFVC: " + (done.Length > 0 ? done : $"Shelved {name}."), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task FindShelvesetsAsync(CancellationToken cancellationToken)
    {
        if (Workspace is not { } current)
        {
            return;
        }

        _shelvesets = await current.Tf.GetShelvesetsAsync(current.Root, _owner, cancellationToken).ConfigureAwait(false);
        Show(Page.Shelvesets);
    }

    private ViewNode Build()
    {
        var page = Current;
        var body = Workspace is not { } current
            ? page == Page.Settings ? SettingsPage(null) : NoWorkspace()
            : page switch
            {
                Page.Home => HomePage(current),
                Page.Settings => SettingsPage(current),
                _ => WorkspacePage(current),
            };
        bool canGoBack;
        lock (_lock)
        {
            canGoBack = _back.Count > 0;
        }

        var title = page switch
        {
            Page.Home => "Home",
            Page.Settings => "Settings",
            Page.Shelve => "Shelve",
            Page.Shelvesets => "Find Shelvesets",
            Page.Shelveset => "Shelveset Details",
            Page.Conflicts => "Resolve Conflicts",
            Page.MyWork => "My Work",
            _ => "Pending Changes",
        };
        var navigation = ViewNode.Toolbar(
            ViewNode.IconButton("navBack", "arrow-left", "Back") with { Disabled = !canGoBack },
            ViewNode.IconButton("navHome", "home", "Home"),
            ViewNode.IconButton("navRefresh", "refresh", "Refresh"),
            ViewNode.Separator(),
            ViewNode.Label(title, "heading"));
        return ViewNode.Stack(navigation, body);
    }

    private ViewNode NoWorkspace() =>
        ViewNode.Stack(
            ViewNode.Label(host.Problem ?? "The open solution or folder isn't in a TFVC workspace.", "muted"),
            ViewNode.Row(ViewNode.Button("connect", "Connect to TFVC Workspace…", primary: true), ViewNode.Link("manageWorkspaces", "Manage Workspaces…")),
            ViewNode.Section("settingsSection", "Settings", ViewNode.Link("settings", "Settings")));

    /// <summary>
    /// Home: the team project (the open working folder's) on its collection, the tiles, the project's links and the
    /// workspace's solutions, found in the background.
    /// </summary>
    private ViewNode HomePage(TfvcWorkspace current)
    {
        var project = Project(current);
        List<ViewNode> projectLinks = [];
        if (current.Info.Collection is not null && project is not null)
        {
            projectLinks.Add(ViewNode.Link("webPortal", "Web Portal"));
            projectLinks.Add(ViewNode.Link("taskBoard", "Task Board"));
        }

        var web = current.Info.Collection is not null && project is not null;
        List<ViewNode> tiles =
        [
            ViewNode.Tile("myWork", "My Work", "account"),
            ViewNode.Tile("pendingChanges", "Pending Changes", "document-check"),
            ViewNode.Tile("sourceControlExplorer", "Source Control Explorer", "repository"),
        ];
        if (web)
        {
            tiles.Add(ViewNode.Tile("workItems", "Work Items", "task-list"));
            tiles.Add(ViewNode.Tile("builds", "Builds", "build"));
        }

        tiles.Add(ViewNode.Tile("settings", "Settings", "gear"));

        var solutions = host.Solutions.Get(current);
        ViewNode list = solutions switch
        {
            null => ViewNode.Progress("Looking for solutions in the workspace"),
            { Count: 0 } => ViewNode.Label("No solutions in the workspace's working folders.", "muted"),
            _ => ViewNode.Tree("solutions", [.. solutions.Select(path => ViewNode.TreeItem(path, Path.GetFileName(path)) with
            {
                Icon = "solution",
                Description = Path.GetDirectoryName(path),
            })]),
        };
        var workspaces = host.Workspaces;
        return ViewNode.Stack(
            ViewNode.Heading(project ?? current.Info.Name),
            ViewNode.Label(current.Info.Collection ?? current.Info.Name, "muted"),
            ViewNode.Row([.. tiles]),
            ViewNode.Section("project", "Project", projectLinks.Count > 0 ? ViewNode.Row([.. projectLinks]) : ViewNode.Label("The collection's address isn't known.", "muted")),
            ViewNode.Section(
                "solutionsSection",
                "Solutions",
                ViewNode.Row(
                    ViewNode.Label("Workspace:"),
                    ViewNode.Dropdown("workspace", workspaces.Contains(current.Info.Name) ? workspaces : [current.Info.Name, .. workspaces], current.Info.Name)),
                ViewNode.Row(
                    ViewNode.Link("newSolution", "New…"),
                    ViewNode.Link("openSolution", "Open…"),
                    ViewNode.Link("folderView", "Show Folder View"),
                    ViewNode.Link("rescanSolutions", "Look Again")),
                list));
    }

    private static ViewNode SettingsPage(TfvcWorkspace? current) =>
        ViewNode.Stack(
            ViewNode.Section(
                "workspaceSettings",
                "Workspace",
                current is null ? ViewNode.Label("No workspace is open.", "muted") : ViewNode.Label($"{current.Info.Name} ({current.Roots.Count} working folder(s))", "muted"),
                ViewNode.Link("manageWorkspaces", "Manage Workspaces…"),
                ViewNode.Link("connect", "Connect to TFVC Workspace…")),
            ViewNode.Section(
                "pluginSettings",
                "Source Control",
                ViewNode.Link("openSettings", "TFVC Settings (tf's location, check-out)"),
                ViewNode.Link("showOutput", "Show tf's Output")));

    private ViewNode WorkspacePage(TfvcWorkspace current)
    {
        return Current switch
        {
            Page.Promote => PromotePage(current),
            Page.Shelve => ShelvePage(current),
            Page.Shelvesets => ShelvesetsPage(),
            Page.Conflicts => ConflictsPage(current),
            Page.MyWork => MyWorkPage(current),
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
            ViewNode.Row(ViewNode.Label("Workspace:"), ViewNode.Dropdown("workspace", host.Workspaces.Contains(current.Info.Name) ? host.Workspaces : [current.Info.Name, .. host.Workspaces], current.Info.Name)),
            ViewNode.Row(
                ViewNode.Button("checkIn", "Check In", primary: true) with { Disabled = included.Count == 0 },
                ViewNode.MenuButton("shelveMenu", "Shelve", ViewNode.Button("shelve", "Shelve…"), ViewNode.Button("findShelvesets", "Find Shelvesets")) with { Style = "link" },
                ViewNode.MenuButton(
                    "actions",
                    "Actions",
                    ViewNode.Button("getLatest", "Get Latest Version"),
                    ViewNode.Button("refresh", "Refresh"),
                    ViewNode.Button("conflicts", "Resolve Conflicts…"),
                    ViewNode.Separator(),
                    ViewNode.Button("undoAll", "Undo All…") with { Disabled = current.Status.Pending.Count == 0 },
                    ViewNode.Separator(),
                    ViewNode.Button("connect", "Connect to TFVC Workspace…"),
                    ViewNode.Button("manageWorkspaces", "Manage Workspaces…")) with { Style = "link" }),
            .. current.Conflicts.Count > 0
                ? [ViewNode.Row(ViewNode.Label(current.Conflicts.Count == 1 ? "1 file has a conflict: resolve it before you check in." : $"{current.Conflicts.Count} files have conflicts: resolve them before you check in.", "error"), ViewNode.Link("conflicts", "Resolve Conflicts"))]
                : Array.Empty<ViewNode>(),
            .. StoppedCheckIn(current),
            ViewNode.Heading("Comment"),
            ViewNode.TextArea("comment:" + Generation, comment, "Enter a check-in comment (Ctrl+Enter checks in)"),
            .. RelatedWorkItems(current, comment),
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

    /// <summary>The work items the comment names, to edit and to open on the web portal.</summary>
    private static ViewNode[] RelatedWorkItems(TfvcWorkspace current, string comment)
    {
        var numbers = WorkItemReferences.Of(comment);
        var linked = current.Info.Collection is not null && numbers.Count > 0;
        return
        [
            ViewNode.Heading($"Related Work Items ({numbers.Count})"),
            ViewNode.TextBox("relatedWorkItems", WorkItemReferences.Format(numbers), "Work item numbers: 123, 456"),
            linked
                ? ViewNode.Row([.. numbers.Select(n => ViewNode.Link(WorkItemPrefix + n.ToString(CultureInfo.InvariantCulture), "#" + n.ToString(CultureInfo.InvariantCulture)))])
                : ViewNode.Label("They go in the comment as #123, and the server links them when you check in.", "muted"),
        ];
    }

    /// <summary>
    /// The classic IDE's Resolve Conflicts page: the files in conflict with what tf says conflicts, and what to do with the
    /// selected ones. A double-click merges.
    /// </summary>
    private ViewNode ConflictsPage(TfvcWorkspace current)
    {
        var conflicts = current.Conflicts;
        var none = conflicts.Count == 0;
        List<string> selected;
        lock (_lock)
        {
            selected = _selected.GetValueOrDefault(ConflictsTable) ?? [];
        }

        return ViewNode.Stack(
            ViewNode.Heading($"Conflicts ({conflicts.Count})"),
            ViewNode.Label(
                none ? "No conflicts."
                    : conflicts.Any(c => c.Merge is not null) ? "Files that changed both here and in the branch you merged (its version is the server version here). They can't be checked in until they're resolved."
                    : "Files that changed on both sides since you got them. They can't be checked in until they're resolved.",
                "muted"),
            none ? ViewNode.Stack() : ViewNode.Tree(ConflictsTable, [.. conflicts.OrderBy(c => c.LocalPath, StringComparer.OrdinalIgnoreCase).Select(c => ViewNode.TreeItem(c.LocalPath, Path.GetFileName(c.LocalPath)) with
            {
                Icon = "file:" + Path.GetFileName(c.LocalPath),
                Description = string.Join(" · ", new[] { Relative(current.Root, Path.GetDirectoryName(c.LocalPath) ?? string.Empty), c.Shelveset is { } s ? "from the shelveset " + s.Name : null, Reason(c) }.Where(t => !string.IsNullOrEmpty(t))),
                Context = "conflict",
            })]) with { MultiSelect = true, Value = string.Join('\n', selected) },
            ViewNode.Row(
                ViewNode.Button("merge", "Merge in Merge Editor", primary: true) with { Disabled = none },
                ViewNode.Button("takeServer", "Take Server Version…") with { Disabled = none },
                ViewNode.Button("keepLocal", "Keep Local Version") with { Disabled = none }),
            ViewNode.Row(
                ViewNode.Link("autoResolve", "Auto-Resolve All") with { Disabled = none },
                ViewNode.Link("getLatest", "Get Latest Version"),
                ViewNode.Link("back", "Back to Pending Changes")));
    }

    /// <summary>What tf says conflicts, unless it's the ordinary case the page explains (both sides edited the text): a long row would scroll sideways.</summary>
    private static string? Reason(TfConflict conflict) =>
        conflict.Description.StartsWith("The item content has changed", StringComparison.OrdinalIgnoreCase) ? null : conflict.Description.TrimEnd('.');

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

    /// <summary>The team project: the first folder of the working folder's server path (<c>$/Contoso/Main</c>: Contoso).</summary>
    internal static string? Project(TfvcWorkspace current)
    {
        var server = current.Info.Mappings.FirstOrDefault(m => TfvcWorkspace.IsUnder(current.Root, m.LocalPath))?.ServerPath ?? current.Info.Mappings[0].ServerPath;
        var parts = server.TrimStart('$', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[0] : null;
    }

    /// <summary>The web portal's pages of the team project, on its collection.</summary>
    private string? ProjectUrl(string page)
    {
        if (Workspace is not { Info.Collection: { } collection } current || Project(current) is not { } project)
        {
            return null;
        }

        var root = collection.TrimEnd('/') + "/" + Uri.EscapeDataString(project) + "/";
        return page switch
        {
            "workItems" => root + "_workitems",
            "builds" => root + "_build",
            "taskBoard" => root + "_backlogs/TaskBoard",
            _ when page.StartsWith(WorkItemPrefix, StringComparison.Ordinal) => root + "_workitems/edit/" + page[WorkItemPrefix.Length..],
            _ => root,
        };
    }

    /// <summary>A table's changes: the window's lists, or a shelveset's (their ids are server paths).</summary>
    private IReadOnlyList<TfChange> Changes(string table) =>
        table == ShelvedTable ? _shelved
        : Workspace is not { } current ? []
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
