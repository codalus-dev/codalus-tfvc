using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// My Work, as the classic IDE's: In Progress Work (the included changes, to suspend) and Suspended Work (to resume).
/// Suspended work is a shelveset (<see cref="SuspendedWork"/>): Suspend shelves the included changes with the comment and
/// takes them out of the workspace, Resume brings both back and deletes the shelveset once every change is back.
/// </summary>
internal sealed partial class TeamExplorer
{
    public const string SuspendedTable = "suspended";

    private const string SuspendFirst = "Suspend It First";
    private const string ResumeBeside = "Resume Beside It";

    private string _suspendName = string.Empty;
    private IReadOnlyList<TfShelveset>? _suspended;

    /// <summary>Opens the page and reads the suspended work.</summary>
    public async Task ShowMyWorkAsync(CancellationToken cancellationToken)
    {
        Show(Page.MyWork);
        await FindSuspendedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the suspended work again when the page shows it (Refresh).</summary>
    public Task RefreshMyWorkAsync(CancellationToken cancellationToken) => Current == Page.MyWork ? FindSuspendedAsync(cancellationToken) : Task.CompletedTask;

    private async Task FindSuspendedAsync(CancellationToken cancellationToken)
    {
        if (Workspace is not { } current)
        {
            return;
        }

        try
        {
            _suspended = [.. (await current.Tf.GetShelvesetsAsync(current.Root, null, cancellationToken).ConfigureAwait(false)).Where(SuspendedWork.Is)];
        }
        catch (TfException)
        {
            _suspended ??= []; // the failure is shown; the page doesn't wait for ever
            Render();
            throw;
        }

        Render();
    }

    private async Task<bool> SuspendAsync(CancellationToken cancellationToken)
    {
        if (Workspace is not { } current)
        {
            return false;
        }

        var included = current.IncludedChanges;
        if (included.Count == 0)
        {
            await context.Window.ShowNotificationAsync(NotificationSeverity.Warning, "TFVC: there are no included changes to suspend.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return false;
        }

        string description, comment;
        lock (_lock)
        {
            (description, comment) = (_suspendName.Trim(), _comment);
        }

        await FindSuspendedAsync(cancellationToken).ConfigureAwait(false); // the names that are taken
        var name = SuspendedWork.Name(description.Length > 0 ? description : SuspendedWork.Suggest(comment, included.Count), (_suspended ?? []).Select(s => s.Name));
        IReadOnlyList<string>? paths = current.ExcludedPending.Count == 0 ? null : [.. included.Select(c => c.LocalPath)];
        await context.Window.WithProgressAsync("Suspending", (_, ct) => current.Tf.ShelveAsync(current.Roots, name, comment, paths, preserve: false, ct), cancellationToken: cancellationToken).ConfigureAwait(false);
        SuspendedWork.KeepComment(host.DataFolder, current.Info.Collection, name, comment.Trim());
        lock (_lock)
        {
            _suspendName = string.Empty;
            _comment = string.Empty;
            _stopped = null;
            _generation++;
        }

        await current.RefreshAsync(cancellationToken).ConfigureAwait(false);
        await FindSuspendedAsync(cancellationToken).ConfigureAwait(false);
        await context.Window.ShowNotificationAsync(NotificationSeverity.Info, $"TFVC: Suspended {name[SuspendedWork.Prefix.Length..]}. Resume it from My Work.", cancellationToken: cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task ResumeAsync(TfShelveset? shelveset, CancellationToken cancellationToken)
    {
        if (Workspace is not { } current)
        {
            return;
        }

        if (shelveset is null)
        {
            throw new TfvcMessage(_suspended is { Count: > 0 } ? "Select the work to resume first." : "There is no suspended work.");
        }

        var description = SuspendedWork.Description(shelveset);
        if (current.IncludedChanges is { Count: > 0 } inProgress)
        {
            var choice = await context.Window.ShowMessageAsync(
                new MessageOptions($"You have work in progress: {(inProgress.Count == 1 ? "1 included change" : $"{inProgress.Count} included changes")}.", [SuspendFirst, ResumeBeside, "Cancel"])
                {
                    Title = "Resume " + description,
                    Detail = "Suspend it first, or bring the suspended changes in beside it: the two are then checked in together unless you exclude some.",
                    DefaultButton = SuspendFirst,
                },
                cancellationToken).ConfigureAwait(false);
            if (choice is not (SuspendFirst or ResumeBeside) || (choice == SuspendFirst && !await SuspendAsync(cancellationToken).ConfigureAwait(false)))
            {
                return;
            }
        }

        var comment = SuspendedWork.CommentOf(host.DataFolder, current.Info.Collection, shelveset);
        var left = await BringBackAsync(current, shelveset, "Resuming " + description, cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            _comment = _comment.Trim().Length == 0 ? comment : comment.Length == 0 || _comment.Contains(comment, StringComparison.Ordinal) ? _comment : _comment.TrimEnd() + "\n" + comment;
        }

        // Conflicts are resolved over the shelveset's versions: it stays until the user deletes it.
        if (left)
        {
            Render();
            await context.Window.ShowNotificationAsync(NotificationSeverity.Warning, $"TFVC: {description} is back, with conflicts to resolve. Its shelveset stays in My Work: delete it when you don't need it any more.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        await current.Tf.DeleteShelvesetAsync(current.Root, shelveset, cancellationToken).ConfigureAwait(false);
        SuspendedWork.KeepComment(host.DataFolder, current.Info.Collection, shelveset.Name, string.Empty);
        _suspended = [.. (_suspended ?? []).Where(s => s.Spec != shelveset.Spec)];
        Show(Page.Pending);
        await context.Window.ShowNotificationAsync(NotificationSeverity.Info, $"TFVC: Resumed {description}.", cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The suspended work the page's buttons are for: the selected row, or the only one.</summary>
    private TfShelveset? SelectedSuspended()
    {
        var selected = Selected(SuspendedTable);
        return _suspended?.FirstOrDefault(s => selected.Contains(s.Spec)) ?? (_suspended is [var only] ? only : null);
    }

    private ViewNode MyWorkPage(TfvcWorkspace current)
    {
        var included = current.IncludedChanges.Count;
        var excluded = current.ExcludedPending.Count;
        string name, comment;
        List<string> selected;
        lock (_lock)
        {
            (name, comment) = (_suspendName, _comment);
            selected = _selected.GetValueOrDefault(SuspendedTable) ?? [];
        }

        List<ViewNode> nodes =
        [
            ViewNode.Heading("In Progress Work"),
            ViewNode.Row(
                ViewNode.Label(included switch { 0 => "No included changes.", 1 => "1 included change", _ => $"{included} included changes" }, included == 0 ? "muted" : null),
                ViewNode.Link("pendingChanges", "View Changes")),
        ];
        if (included > 0)
        {
            nodes.Add(ViewNode.TextBox("suspendName:" + Generation, name, SuspendedWork.Suggest(comment, included)));
            nodes.Add(ViewNode.Row(ViewNode.Button("suspend", "Suspend", primary: true)));
            nodes.Add(ViewNode.Label(
                "Suspend moves the included changes and their comment to a shelveset on the server, and takes them out of your workspace."
                + (excluded > 0 ? $" The {(excluded == 1 ? "excluded change stays" : $"{excluded} excluded changes stay")}." : string.Empty),
                "muted"));
        }

        var suspended = _suspended;
        nodes.Add(ViewNode.Heading(suspended is null ? "Suspended Work" : $"Suspended Work ({suspended.Count})"));
        nodes.Add(suspended switch
        {
            null => ViewNode.Progress("Looking for suspended work"),
            { Count: 0 } => ViewNode.Label("No suspended work.", "muted"),
            _ => ViewNode.Tree(SuspendedTable, [.. suspended.Select(s => ViewNode.TreeItem(s.Spec, SuspendedWork.Description(s)) with
            {
                Icon = "archive",
                Description = s.Comment is { Length: > 0 } c && c != SuspendedWork.Description(s) ? c : null,
                Context = "suspended",
            })]) with { Value = string.Join('\n', selected) },
        });
        if (suspended is { Count: > 0 })
        {
            nodes.Add(ViewNode.Row(ViewNode.Button("resume", "Resume", primary: included == 0), ViewNode.Button("viewSuspended", "View Changes"), ViewNode.Button("deleteSuspended", "Delete…")));
        }

        return ViewNode.Stack([.. nodes]);
    }
}
