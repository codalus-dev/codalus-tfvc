using System.Globalization;
using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// The Source Control Explorer's Branching and Merging: Branch…, Merge… (the classic IDE's wizard in one dialog) and View
/// Hierarchy…. Each leaves pending changes, which reach the server when they're checked in. Convert to Branch isn't here:
/// tf has no command for it.
/// </summary>
internal sealed partial class SourceControlExplorer
{
    internal const string BranchDialog = "tfvc.branch";
    internal const string MergeDialog = "tfvc.merge";
    internal const string HierarchyDialog = "tfvc.hierarchy";
    internal const string UpToVersion = "All changes up to a specific version";
    internal const string SelectedChangesets = "Selected changesets";

    private static ViewNode[] ErrorOf(string? error) => error is null ? [] : [ViewNode.Label(error, "error")];

    private static string? CheckPath(string what, string path) =>
        !path.StartsWith("$/", StringComparison.Ordinal) || Parent(path) is null or Root ? $"{what} is a server path in a team project, as $/Project/Main." : null;

    private static string NotMapped(TfvcWorkspace workspace, string path) =>
        $"{path} isn't mapped in the workspace {workspace.Info.Name}, and its changes are pended there: map it, or a folder above it, first (Map to Local Folder…).";

    /// <summary>Branch…: copies an item with its history to a new server path, as pending changes.</summary>
    private async Task<object?> BranchAsync(TfvcWorkspace workspace, string item, CancellationToken cancellationToken)
    {
        if (CheckPath("What you branch", item) is { } wrong)
        {
            throw new TfvcMessage(wrong);
        }

        var collection = workspace.Info.Collection;
        var folder = IsFolder(item);
        var target = folder ? item + "-branch" : Parent(item) + "/" + Path.GetFileNameWithoutExtension(NameOf(item)) + "-branch" + Path.GetExtension(NameOf(item));
        var kind = VersionKinds[0];
        var version = string.Empty;
        var download = true;
        string? error = null;

        ViewNode Content() => ViewNode.Stack(
        [
            ViewNode.Label("Source:"),
            ViewNode.Label(item),
            ViewNode.Label("Target:"),
            ViewNode.Row(ViewNode.TextBox("target", target), ViewNode.Button("browseTarget", "Browse…")),
            ViewNode.Label("Branch from version:"),
            ViewNode.Dropdown("kind", VersionKinds, kind),
            .. NeedsValue(kind) ? [ViewNode.TextBox("version", version, VersionHint)] : Array.Empty<ViewNode>(),
            ViewNode.CheckBox("download", "Download the target item to your workspace", download),
            ViewNode.Label("The branch is a pending change until you check it in.", "muted"),
            .. ErrorOf(error),
        ]);

        void Show(string? message = null)
        {
            error = message;
            context.Window.SetView(BranchDialog, Content());
        }

        using var events = context.Window.OnViewEvent(BranchDialog, async (e, _) =>
        {
            switch (e.ElementId, e.Kind)
            {
                case ("target", "change"):
                    target = e.Value ?? string.Empty;
                    break;
                case ("version", "change"):
                    version = e.Value ?? string.Empty;
                    break;
                case ("download", "change"):
                    download = e.Value == "true";
                    break;
                case ("kind", "change"):
                    kind = e.Value ?? kind;
                    Show();
                    break;
                case ("browseTarget", "click"):
                    // The folder the branch goes in; its name stays.
                    if (await BrowseAsync(workspace, Parent(target.Trim()) ?? Root, Show, cancellationToken).ConfigureAwait(false) is { } picked)
                    {
                        target = picked.TrimEnd('/') + "/" + NameOf(target.Trim());
                        Show();
                    }

                    break;
            }
        });

        string? spec = null;
        var result = await context.Window.ShowDialogAsync(
            new DialogOptions(BranchDialog, "Branch", Content())
            {
                Width = 620,
                Buttons = [new DialogButton("branch", "_Branch") { IsDefault = true }, DialogButton.Cancel],
                OnButton = async (r, token) =>
                {
                    target = Normalize(r.Value("target") ?? target);
                    kind = r.Value("kind") ?? kind;
                    version = r.Value("version") ?? version;
                    download = r.IsChecked("download");
                    spec = VersionSpec(kind, version);
                    var problem = CheckPath("The target", target)
                        ?? (spec is null ? "Enter the version to branch from." : null)
                        ?? (IsUnder(target, item) ? "The target can't be the source, or inside it." : null)
                        ?? (workspace.LocalPathOf(target) is null ? NotMapped(workspace, target) : null);
                    if (problem is null)
                    {
                        // Into a folder that exists, tf would branch the item inside it.
                        try
                        {
                            var beside = await workspace.Tf.GetItemsAsync(collection, Parent(target)!, workspace.Root, token).ConfigureAwait(false);
                            problem = beside.Any(i => string.Equals(i.ServerPath, target, StringComparison.OrdinalIgnoreCase)) ? $"{target} exists already: enter a new name." : null;
                        }
                        catch (TfException ex) when (!ex.SignIn)
                        {
                            // The folder it goes in isn't there yet: the branch makes it.
                        }
                        catch (TfException ex)
                        {
                            problem = ex.Message;
                        }
                    }

                    if (problem is not null)
                    {
                        Show(problem);
                    }

                    return problem is null;
                },
            },
            cancellationToken).ConfigureAwait(false);
        if (result.Button is null)
        {
            return null;
        }

        try
        {
            await context.Window.WithProgressAsync(
                $"Branching {NameOf(item)} to {NameOf(target)}",
                async (_, ct) =>
                {
                    await workspace.Tf.BranchAsync(item, target, spec == "T" ? null : spec, download, workspace.Root, ct).ConfigureAwait(false);
                    return true;
                },
                cancellable: true,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await workspace.RefreshQuietlyAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await ReloadAsync(_current ?? Root, cancellationToken).ConfigureAwait(false);
        host.Track(ShowBranchedAsync($"TFVC: {NameOf(item)} is branched to {target}. Check it in to create the branch on the server."));
        return target;
    }

    private async Task ShowBranchedAsync(string message)
    {
        if (await context.Window.ShowNotificationAsync(NotificationSeverity.Info, message, ["Pending Changes"], host.Lifetime).ConfigureAwait(false) == "Pending Changes")
        {
            await context.Commands.ExecuteAsync("tfvc.showPendingChanges", host.Lifetime).ConfigureAwait(false);
        }
    }

    private static bool NeedsValue(string kind) => kind is "Changeset" or "Date" or "Label";

    /// <summary>
    /// Merge…: the classic IDE's Source Control Merge Wizard in one dialog. The branches related to the source are offered as
    /// targets; the changes are every one up to a version, or changesets picked from those the target doesn't have.
    /// </summary>
    private async Task<object?> MergeAsync(TfvcWorkspace workspace, string item, CancellationToken cancellationToken)
    {
        if (CheckPath("What you merge", item) is { } wrong)
        {
            throw new TfvcMessage(wrong);
        }

        var collection = workspace.Info.Collection;
        var source = item;
        var target = string.Empty;
        string? suggested = null; // the target filled in, until the user enters another
        var changes = UpToVersion;
        var kind = VersionKinds[0];
        var version = string.Empty;
        var baseless = false;
        var selected = string.Empty;
        var reading = true;
        IReadOnlyList<string> related = [];
        (string Source, string Target, bool Baseless)? listed = null;
        IReadOnlyList<TfCandidate> candidates = [];
        string? error = null;

        ViewNode Content() => ViewNode.Stack(
        [
            ViewNode.Label("Source branch:"),
            ViewNode.Row(ViewNode.TextBox("source", source), ViewNode.Button("browseSource", "Browse…")),
            ViewNode.Label("Target branch:"),
            ViewNode.Row(ViewNode.TextBox("target", target, "$/Project/Branch"), ViewNode.Button("browseTarget", "Browse…")),
            .. reading ? [ViewNode.Progress("Reading the branches")]
                : related.Count > 1 ? [ViewNode.Label("Related branches:"), ViewNode.Dropdown("related", related, related.Contains(target) ? target : null)]
                : related.Count == 0 && error is null ? [ViewNode.Label("tf knows no branch of the source: enter the target.", "muted")]
                : Array.Empty<ViewNode>(),
            ViewNode.CheckBox("baseless", "The branches aren't related (baseless merge)", baseless),
            ViewNode.Label("Changes to merge:"),
            ViewNode.Dropdown("changes", [UpToVersion, SelectedChangesets], changes),
            .. changes == UpToVersion
                ? [ViewNode.Dropdown("kind", VersionKinds, kind), .. NeedsValue(kind) ? [ViewNode.TextBox("version", version, VersionHint)] : Array.Empty<ViewNode>()]
                : new[] { ViewNode.Button("list", "List Changesets") },
            .. ErrorOf(error),
            .. changes == UpToVersion ? Array.Empty<ViewNode>() : Candidates(), // last: the list can be long
        ]);

        ViewNode[] Candidates() =>
        [
            listed is null ? ViewNode.Label("List the changesets the target doesn't have.", "muted")
            : candidates.Count == 0 ? ViewNode.Label($"{listed.Value.Target} has every change of {listed.Value.Source}.", "muted")
            : ViewNode.Table("candidates", ["Changeset", "User", "Date", "Comment"], [.. candidates.Select(c => (IReadOnlyList<string>)[c.Changeset.ToString(CultureInfo.InvariantCulture) + (c.Partial ? " (partly)" : string.Empty), c.Author, c.Date, c.Comment])])
                with { MultiSelect = true, RowIds = [.. candidates.Select(c => c.Changeset.ToString(CultureInfo.InvariantCulture))], ColumnWidths = [110, 130, 100, 0], Value = selected },
        ];

        void Show(string? message = null)
        {
            error = message;
            context.Window.SetView(MergeDialog, Content());
        }

        string? CheckBranches() =>
            CheckPath("The source", source) ?? CheckPath("The target", target)
            ?? (IsUnder(source, target) || IsUnder(target, source) ? "The source and the target can't be the same, or inside one another." : null)
            ?? (workspace.LocalPathOf(target) is null ? NotMapped(workspace, target) : null);

        async Task ReadBranchesAsync()
        {
            var of = source;
            reading = true;
            Show();
            string? problem = null;
            IReadOnlyList<string> read = [];
            try
            {
                read = CheckPath("The source", of) is null
                    ? TfOutput.RelatedBranches(await workspace.Tf.GetBranchesAsync(collection, of, workspace.Root, cancellationToken).ConfigureAwait(false))
                    : [];
            }
            catch (TfException ex)
            {
                problem = ex.Message;
            }

            if (of != source)
            {
                return; // another source was picked meanwhile
            }

            (reading, related) = (false, read);
            if (target.Length == 0 || target == suggested)
            {
                target = suggested = related.Count > 0 ? related[0] : string.Empty;
            }

            Show(problem);
        }

        // The changesets the target doesn't have, read once per pair of branches.
        async Task<string?> ListAsync(CancellationToken token)
        {
            (source, target) = (Normalize(source), Normalize(target));
            if (CheckBranches() is { } problem)
            {
                return problem;
            }

            var pair = (source, target, baseless);
            if (listed != pair)
            {
                try
                {
                    var read = await workspace.Tf.GetMergeCandidatesAsync(collection, source, target, baseless, workspace.Root, token).ConfigureAwait(false);
                    (candidates, listed, selected) = (read, pair, string.Empty);
                }
                catch (TfException ex)
                {
                    return ex.Message;
                }
            }

            return null;
        }

        using var events = context.Window.OnViewEvent(MergeDialog, async (e, _) =>
        {
            switch (e.ElementId, e.Kind)
            {
                case ("source", "change"):
                    source = Normalize(e.Value ?? string.Empty);
                    await ReadBranchesAsync().ConfigureAwait(false);
                    break;
                case ("target", "change"):
                    target = e.Value ?? string.Empty;
                    break;
                case ("version", "change"):
                    version = e.Value ?? string.Empty;
                    break;
                case ("baseless", "change"):
                    baseless = e.Value == "true";
                    break;
                case ("candidates", "select"):
                    selected = e.Value ?? string.Empty;
                    break;
                case ("related", "change"):
                    target = e.Value ?? target;
                    Show();
                    break;
                case ("kind", "change"):
                    kind = e.Value ?? kind;
                    Show();
                    break;
                case ("changes", "change"):
                    changes = e.Value ?? changes;
                    Show(changes == SelectedChangesets && target.Length > 0 ? await ListAsync(cancellationToken).ConfigureAwait(false) : null);
                    break;
                case ("list", "click"):
                    listed = null;
                    Show(await ListAsync(cancellationToken).ConfigureAwait(false));
                    break;
                case ("browseSource", "click"):
                    if (await BrowseAsync(workspace, source, Show, cancellationToken).ConfigureAwait(false) is { } from)
                    {
                        source = from;
                        await ReadBranchesAsync().ConfigureAwait(false);
                    }

                    break;
                case ("browseTarget", "click"):
                    if (await BrowseAsync(workspace, target.Length > 0 ? target : source, Show, cancellationToken).ConfigureAwait(false) is { } to)
                    {
                        target = to;
                        Show();
                    }

                    break;
            }
        });

        string? spec = null;
        TfMergeSource? merge = null;
        var dialog = context.Window.ShowDialogAsync(
            new DialogOptions(MergeDialog, "Merge", Content())
            {
                Width = 680,
                Buttons = [new DialogButton("merge", "_Merge") { IsDefault = true }, DialogButton.Cancel],
                OnButton = async (r, token) =>
                {
                    source = r.Value("source") ?? source;
                    target = r.Value("target") ?? target;
                    changes = r.Value("changes") ?? changes;
                    kind = r.Value("kind") ?? kind;
                    version = r.Value("version") ?? version;
                    baseless = r.IsChecked("baseless");
                    selected = r.Value("candidates") ?? selected;
                    var problem = await ListAsync(token).ConfigureAwait(false);
                    if (problem is null)
                    {
                        (spec, merge, problem) = Range();
                    }

                    if (problem is not null)
                    {
                        Show(problem);
                    }

                    return problem is null;
                },
            },
            cancellationToken);

        // What tf merges, and where its conflicts' versions are: a problem when nothing can be.
        (string? Spec, TfMergeSource? Merge, string? Problem) Range()
        {
            if (candidates.Count == 0)
            {
                return (null, null, $"{target} has every change of {source}: there's nothing to merge.");
            }

            if (changes == UpToVersion)
            {
                // The latest is pinned to the newest changeset listed, so the merge and its conflicts read the same version.
                var upTo = kind == VersionKinds[0] ? "C" + candidates[^1].Changeset.ToString(CultureInfo.InvariantCulture) : VersionSpec(kind, version);
                return upTo is null ? (null, null, "Enter the version to merge up to.") : (upTo, new TfMergeSource(source, target, upTo, candidates[0].Changeset - 1), null);
            }

            var rows = selected.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(i => int.TryParse(i, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1).Where(i => i >= 0 && i < candidates.Count).Order().ToList();
            if (rows.Count == 0)
            {
                return (null, null, "Select the changesets to merge.");
            }

            if (rows[^1] - rows[0] != rows.Count - 1)
            {
                return (null, null, "tf merges one range at a time: select changesets that follow each other in the list, check the merge in, then merge the others.");
            }

            var (first, last) = (candidates[rows[0]].Changeset, candidates[rows[^1]].Changeset);
            var to = "C" + last.ToString(CultureInfo.InvariantCulture);
            return ($"C{first.ToString(CultureInfo.InvariantCulture)}~{to}", new TfMergeSource(source, target, to, first - 1), null);
        }

        host.Track(ReadBranchesAsync());
        if ((await dialog.ConfigureAwait(false)).Button is null || merge is null || spec is null)
        {
            return null;
        }

        var merged = await host.Conflicts.MergeBranchAsync(workspace, merge, ct => workspace.Tf.MergeAsync(source, target, spec, baseless, workspace.Root, ct), cancellationToken).ConfigureAwait(false);
        await ReloadAsync(_current ?? Root, cancellationToken).ConfigureAwait(false);
        return merged;
    }

    /// <summary>View Hierarchy…: the branches of an item, each under the one it was branched from.</summary>
    private async Task HierarchyAsync(TfvcWorkspace workspace, string item, CancellationToken cancellationToken)
    {
        var branches = await workspace.Tf.GetBranchesAsync(workspace.Info.Collection, item, workspace.Root, cancellationToken).ConfigureAwait(false);
        if (branches.Count < 2)
        {
            throw new TfvcMessage($"{item} has no branches, and isn't one.");
        }

        var at = 0;
        List<ViewNode> Level(int depth)
        {
            List<ViewNode> nodes = [];
            while (at < branches.Count && branches[at].Depth >= depth)
            {
                var branch = branches[at++];
                nodes.Add(ViewNode.TreeItem(branch.ServerPath, branch.ServerPath) with
                {
                    Icon = "branch",
                    Expanded = true,
                    Description = string.Join(", ", new[] { branch.FromVersion is { } from ? $"from C{from.ToString(CultureInfo.InvariantCulture)}" : null, branch.IsCurrent ? "this one" : null }.OfType<string>()),
                    Children = Level(branch.Depth + 1),
                });
            }

            return nodes;
        }

        await context.Window.ShowDialogAsync(
            new DialogOptions(HierarchyDialog, "Hierarchy: " + NameOf(item), ViewNode.Tree("branches", [.. Level(0)]) with { Value = branches.FirstOrDefault(b => b.IsCurrent)?.ServerPath })
            {
                Buttons = [new DialogButton("close", "Close") { IsDefault = true, IsCancel = true }],
                Width = 560,
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Browse for Folder over a dialog; tf's failure is shown in the dialog.</summary>
    private async Task<string?> BrowseAsync(TfvcWorkspace workspace, string start, Action<string?> show, CancellationToken cancellationToken)
    {
        if (workspace.Info.Collection is not { } collection)
        {
            show("The workspace's collection isn't known: enter the path.");
            return null;
        }

        try
        {
            return await new WorkspaceManager(context).BrowseAsync(workspace.Tf, collection, start, cancellationToken).ConfigureAwait(false);
        }
        catch (TfException ex)
        {
            show(ex.Message);
            return null;
        }
    }
}
