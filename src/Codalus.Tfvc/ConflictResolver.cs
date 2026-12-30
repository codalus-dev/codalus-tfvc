using System.Globalization;
using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// Conflicts: the ones a get or an unshelve leaves (merged by tf when their changes don't overlap, unless
/// <c>tfvc.autoMerge</c> is off), and their resolutions, as Team Explorer's Resolve Conflicts page offers them: the
/// server's version, the local one, or a merge of both in the IDE's merge editor (plugin API 1.8.0).
/// </summary>
internal sealed class ConflictResolver(IPluginContext context, ITfvcHost host)
{
    public const string AutoMergeSetting = "tfvc.autoMerge";

    /// <summary>The notifications' button that opens the Resolve Conflicts page.</summary>
    public const string Resolve = "Resolve Conflicts";

    public bool AutoMerge => context.Settings.GetValue(AutoMergeSetting, true);

    /// <summary>
    /// A get, and the conflicts it leaves: merged where they can be, then shown with the way to resolve the rest. Returns
    /// tf's last line (the notification says <paramref name="got"/> when tf wrote nothing), or null when conflicts are left. A get that failed for another reason throws its failure.
    /// </summary>
    public async Task<string?> GetAsync(TfvcWorkspace workspace, string title, Func<CancellationToken, Task<string>> get, CancellationToken cancellationToken, string got = "Got the latest version.")
    {
        async Task<string> RunAsync() =>
            await context.Window.WithProgressAsync(title, (_, ct) => get(ct), cancellable: true, cancellationToken).ConfigureAwait(false);

        string done;
        var merged = 0;
        try
        {
            TfException? failure = null;
            try
            {
                done = await RunAsync().ConfigureAwait(false);
            }
            catch (TfException ex) when (!ex.SignIn)
            {
                (done, failure) = (string.Empty, ex); // tf's exit code is the same for conflicts and for files it couldn't get
            }

            await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<TfConflict> left;
            try
            {
                (merged, left) = await CheckAsync(workspace, null, cancellationToken).ConfigureAwait(false);
            }
            catch (TfException) when (failure is not null)
            {
                throw failure;
            }

            if (left.Count > 0)
            {
                ShowLeft(left, merged);
                return null;
            }

            if (failure is not null)
            {
                // With its conflicts merged, only another get says whether something else was wrong.
                done = merged > 0 ? await RunAsync().ConfigureAwait(false) : throw failure;
            }
        }
        finally
        {
            await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        var message = done.Length > 0 ? done : got;
        host.Track(context.Window.ShowNotificationAsync(NotificationSeverity.Info, "TFVC: " + message + (merged > 0 ? $" {Files(merged)} with changes on both sides {(merged == 1 ? "was" : "were")} merged." : string.Empty), cancellationToken: host.Lifetime));
        return done;
    }

    /// <summary>
    /// A branch merge, and the conflicts it leaves: merged where they can be, then shown with the way to resolve the rest.
    /// Returns whether tf merged something. A merge that failed for another reason throws its failure.
    /// </summary>
    public async Task<bool> MergeBranchAsync(TfvcWorkspace workspace, TfMergeSource source, Func<CancellationToken, Task<string>> merge, CancellationToken cancellationToken)
    {
        TfException? failure = null;
        var name = SourceControlExplorer.NameOf(source.Source);
        // Conflicts from before mustn't pass for this merge's: they'd hide why it failed.
        var before = (await workspace.ReadConflictsAsync(cancellationToken).ConfigureAwait(false)).Select(c => c.LocalPath).ToHashSet(ExcludedChanges.PathComparer);
        try
        {
            await context.Window.WithProgressAsync($"Merging {name} into {SourceControlExplorer.NameOf(source.Target)}", (_, ct) => merge(ct), cancellable: true, cancellationToken).ConfigureAwait(false);
        }
        catch (TfException ex) when (!ex.SignIn)
        {
            failure = ex; // conflicts, or items it couldn't merge: the same exit code
        }
        finally
        {
            await workspace.RefreshQuietlyAsync(CancellationToken.None).ConfigureAwait(false); // cancelled too: what tf merged so far is pending
        }

        int merged;
        IReadOnlyList<TfConflict> left;
        try
        {
            (merged, left) = await CheckAsync(workspace, null, cancellationToken, source).ConfigureAwait(false);
        }
        catch (TfException) when (failure is not null)
        {
            throw failure;
        }

        if (failure is not null && merged == 0 && left.All(c => before.Contains(c.LocalPath)))
        {
            throw failure;
        }

        if (merged > 0)
        {
            await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        if (left.Count > 0)
        {
            ShowLeft(left, merged);
            return true;
        }

        var pending = workspace.Status.Pending.Count(c => c.ServerPath is { } server && SourceControlExplorer.IsUnder(server, source.Target));
        if (pending == 0)
        {
            Notify($"There was nothing to merge from {name}.");
            return false;
        }

        // tf's errors have a code; conflicts, which are resolved by now, don't.
        var errors = failure is not null && System.Text.RegularExpressions.Regex.IsMatch(failure.Details, @"\bTF\d{5,}");
        host.Track(ShowMergedAsync($"TFVC: Merged {name} into {source.Target}: {Changes(pending)} there to check in.{(errors ? " tf couldn't merge some items: the TFVC output says which." : string.Empty)}", errors));
        return true;
    }

    private async Task ShowMergedAsync(string message, bool errors)
    {
        const string PendingChanges = "Pending Changes";
        const string Output = "Show Output";
        var choice = await context.Window.ShowNotificationAsync(errors ? NotificationSeverity.Warning : NotificationSeverity.Info, message, errors ? [Output, PendingChanges] : [PendingChanges], host.Lifetime).ConfigureAwait(false);
        if (choice is PendingChanges or Output)
        {
            await context.Commands.ExecuteAsync(choice == Output ? "tfvc.showOutput" : "tfvc.showPendingChanges", host.Lifetime).ConfigureAwait(false);
        }
    }

    internal static string Changes(int count) => count == 1 ? "1 pending change" : $"{count.ToString(CultureInfo.InvariantCulture)} pending changes";

    /// <summary>The conflicts after an unshelve of <paramref name="shelveset"/>: true when some are left, which it shows.</summary>
    public async Task<bool> AfterUnshelveAsync(TfvcWorkspace workspace, TfShelveset shelveset, CancellationToken cancellationToken)
    {
        var (merged, left) = await CheckAsync(workspace, shelveset, cancellationToken).ConfigureAwait(false);
        if (left.Count > 0)
        {
            ShowLeft(left, merged);
        }

        return left.Count > 0;
    }

    /// <summary>Auto-Resolve All: merges the conflicts whose changes don't overlap, and says how many.</summary>
    public async Task AutoResolveAsync(TfvcWorkspace workspace, CancellationToken cancellationToken)
    {
        var before = workspace.Conflicts.Count;
        await workspace.Tf.AutoMergeAsync(workspace.Roots, cancellationToken).ConfigureAwait(false);
        var left = await workspace.ReadConflictsAsync(cancellationToken).ConfigureAwait(false);
        await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        var merged = Math.Max(before - left.Count, 0);
        Notify(left.Count == 0 ? $"{Files(merged)} merged. No conflicts are left."
            : merged == 0 ? "No conflict could be merged by itself: their changes overlap, or aren't in the text. Merge them in the merge editor, or take one of the versions."
            : $"{Files(merged)} merged. {Files(left.Count)} left to resolve.");
    }

    /// <summary>Takes a whole version of <paramref name="paths"/>: the server's (after a question: the user's edits are lost) or the local one.</summary>
    public async Task TakeAsync(TfvcWorkspace workspace, IReadOnlyList<string> paths, bool server, CancellationToken cancellationToken)
    {
        if (server)
        {
            var what = paths.Count == 1 ? Path.GetFileName(paths[0]) : Files(paths.Count);
            var merges = workspace.Conflicts.Count(c => c.Merge is not null && paths.Contains(c.LocalPath, ExcludedChanges.PathComparer));
            var version = merges == 0 ? "the server version" : merges == paths.Count ? "the source branch's version" : "the other version";
            var take = merges == 0 ? "Take Server Version" : merges == paths.Count ? "Take Source Version" : "Take Other Version";
            var choice = await context.Window.ShowMessageAsync(
                new MessageOptions($"Take {version} of {what}?", [take, "Cancel"])
                {
                    Title = "Resolve Conflicts",
                    Detail = merges == 0 ? $"Your edits to {(paths.Count == 1 ? "it" : "them")} are lost."
                        : $"What your branch changed in {(paths.Count == 1 ? "it" : "them")} is replaced, with any edits you haven't checked in.",
                    Severity = NotificationSeverity.Warning,
                    DefaultButton = "Cancel",
                },
                cancellationToken).ConfigureAwait(false);
            if (choice != take)
            {
                return;
            }
        }

        try
        {
            await workspace.Tf.ResolveAsync(paths, server ? "TakeTheirs" : "KeepYours", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ReadAgainAsync(workspace, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Merges a file in the IDE's merge editor: the local version and the server's (or the shelved one), over the version
    /// the local change is based on. The accepted text is written to the file, in its encoding, and then tf is told that
    /// the local version is the resolution, so a tf that fails there leaves the merge on disk.
    /// </summary>
    public async Task MergeAsync(TfvcWorkspace workspace, TfConflict conflict, CancellationToken cancellationToken)
    {
        var path = conflict.LocalPath;
        var name = Path.GetFileName(path);
        TfvcMessage Cannot(string why) => new($"{name} can't be merged in the editor: {why}. Take the server version or keep yours.");

        if (conflict.Merge is { } branch)
        {
            await MergeFromBranchAsync(workspace, path, branch, Cannot, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (workspace.PendingChange(path) is not { } change)
        {
            await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
            change = workspace.PendingChange(path) ?? throw Cannot("it has no pending change");
        }

        if (change.ChangeTypes is not ["edit"] || change.Version is not > 0 || change.ServerPath is not { } server || !File.Exists(path))
        {
            throw Cannot($"its pending change is \"{string.Join(", ", change.ChangeTypes)}\", not an edit");
        }

        var before = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var local = FileText.Decode(before);
        string theirs, incomingName;
        var baseVersion = change.Version.Value;
        if (conflict.Shelveset is { } shelveset)
        {
            var shelved = (await workspace.Tf.GetShelvedChangesAsync(workspace.Root, shelveset, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(c => server.Equals(c.ServerPath, StringComparison.OrdinalIgnoreCase));
            if (shelved is not { ChangeTypes: ["edit"], Version: > 0 })
            {
                throw Cannot($"the shelveset {shelveset.Name} doesn't edit it");
            }

            baseVersion = shelved.Version.Value;
            theirs = await workspace.Tf.GetShelvedTextAsync(workspace.Root, shelveset, server, cancellationToken).ConfigureAwait(false);
            incomingName = $"shelveset {shelveset.Name}";
        }
        else
        {
            theirs = await workspace.Tf.GetServerTextAsync(workspace.Info.Collection, server, "T", workspace.Root, cancellationToken).ConfigureAwait(false);
            incomingName = "server version";
        }

        var original = await workspace.Tf.GetVersionTextAsync(workspace.Root, server, baseVersion, cancellationToken).ConfigureAwait(false);
        if (!FileText.IsText(local.Text) || !FileText.IsText(theirs) || !FileText.IsText(original))
        {
            throw Cannot("it isn't a text file, or its encoding can't be read");
        }

        if (string.Equals(theirs, original, StringComparison.Ordinal))
        {
            // Nothing new on the server: the conflict comes from elsewhere (an unshelve before the IDE started, a merge).
            throw new TfvcMessage($"{name}'s conflict isn't with the server's latest version, which has no changes to merge. Resolve it with \"tf resolve\" in a terminal, take the other version or keep yours.");
        }

        var merged = await context.Window.ShowMergeEditorAsync(
            new MergeEditorOptions(path, local.Text, theirs)
            {
                Base = original,
                CurrentName = "local version, from C" + baseVersion.ToString(CultureInfo.InvariantCulture),
                IncomingName = incomingName,
            },
            cancellationToken).ConfigureAwait(false);
        if (merged is null)
        {
            return;
        }

        var now = File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false) : null;
        if (now is null || !before.AsSpan().SequenceEqual(now))
        {
            throw new TfvcMessage($"{name} changed on disk while you merged it, so the merge wasn't saved. Merge it again.");
        }

        try
        {
            await File.WriteAllBytesAsync(path, local.Encode(merged), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TfvcMessage($"The merge of {name} wasn't saved: {ex.Message}");
        }

        try
        {
            await workspace.Tf.ResolveAsync([path], "KeepYours", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ReadAgainAsync(workspace, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Merges a branch merge's conflict: the target branch's file on disk and the source branch's merged version, over the
    /// source's version before the merged changesets. tf is told first (it pends the merge, with the local text), then the
    /// file is checked out for the accepted text, as the merge alone pends no edit.
    /// </summary>
    private async Task MergeFromBranchAsync(TfvcWorkspace workspace, string path, TfMergeSource branch, Func<string, TfvcMessage> cannot, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(path);
        if (!File.Exists(path))
        {
            throw cannot("it isn't in your workspace");
        }

        if (workspace.PendingChange(path) is { } change && change.ChangeTypes.Any(t => t is not ("edit" or "merge")))
        {
            throw cannot($"its pending change is \"{string.Join(", ", change.ChangeTypes)}\", not an edit");
        }

        var relative = workspace.LocalPathOf(branch.Target) is { } root ? Path.GetRelativePath(root, path).Replace('\\', '/') : "..";
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            throw cannot($"it isn't in {branch.Target}");
        }

        var source = relative == "." ? branch.Source : branch.Source.TrimEnd('/') + "/" + relative;
        var before = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var local = FileText.Decode(before);
        var theirs = await workspace.Tf.GetServerTextAsync(workspace.Info.Collection, source, branch.Version, workspace.Root, cancellationToken).ConfigureAwait(false);
        string original;
        try
        {
            original = await workspace.Tf.GetServerTextAsync(workspace.Info.Collection, source, "C" + branch.Before.ToString(CultureInfo.InvariantCulture), workspace.Root, cancellationToken).ConfigureAwait(false);
        }
        catch (TfException ex) when (!ex.SignIn)
        {
            throw cannot($"{SourceControlExplorer.NameOf(branch.Source)} had no version of it before the merged changesets");
        }

        if (!FileText.IsText(local.Text) || !FileText.IsText(theirs) || !FileText.IsText(original))
        {
            throw cannot("it isn't a text file, or its encoding can't be read");
        }

        var merged = await context.Window.ShowMergeEditorAsync(
            new MergeEditorOptions(path, local.Text, theirs)
            {
                Base = original,
                CurrentName = "local version",
                IncomingName = SourceControlExplorer.NameOf(branch.Source),
            },
            cancellationToken).ConfigureAwait(false);
        if (merged is null)
        {
            return;
        }

        var now = File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false) : null;
        if (now is null || !before.AsSpan().SequenceEqual(now))
        {
            throw new TfvcMessage($"{name} changed on disk while you merged it, so the merge wasn't saved. Merge it again.");
        }

        var bytes = local.Encode(merged);
        var resolved = false;
        try
        {
            await workspace.Tf.ResolveAsync([path], "KeepYours", cancellationToken).ConfigureAwait(false);
            resolved = true;
            await workspace.Tf.CheckOutAsync([path], cancellationToken).ConfigureAwait(false);
            await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (resolved && (ex is TfException or IOException or UnauthorizedAccessException))
        {
            // The conflict is gone, with the local text: the accepted one mustn't be lost.
            var copy = Path.Combine(Directory.CreateTempSubdirectory("codalus-tfvc-merge-").FullName, name);
            await File.WriteAllBytesAsync(copy, bytes, CancellationToken.None).ConfigureAwait(false);
            throw new TfvcMessage($"The merge of {name} wasn't saved to it: {ex.Message} Your merged text is in {copy}: check the file out and copy it there.");
        }
        finally
        {
            await ReadAgainAsync(workspace, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The conflicts, merged first where their changes don't overlap (<c>tfvc.autoMerge</c>).</summary>
    private async Task<(int Merged, IReadOnlyList<TfConflict> Left)> CheckAsync(TfvcWorkspace workspace, TfShelveset? shelveset, CancellationToken cancellationToken, TfMergeSource? merge = null)
    {
        var found = await workspace.ReadConflictsAsync(cancellationToken, shelveset, merge).ConfigureAwait(false);
        if (found.Count == 0 || !AutoMerge)
        {
            return (0, found);
        }

        await workspace.Tf.AutoMergeAsync(workspace.Roots, cancellationToken).ConfigureAwait(false);
        var left = await workspace.ReadConflictsAsync(cancellationToken, shelveset, merge).ConfigureAwait(false);
        return (Math.Max(found.Count - left.Count, 0), left);
    }

    private static async Task ReadAgainAsync(TfvcWorkspace workspace, CancellationToken cancellationToken)
    {
        await workspace.RefreshAsync(cancellationToken).ConfigureAwait(false);
        await workspace.ReadConflictsAsync(cancellationToken).ConfigureAwait(false);
    }

    private void ShowLeft(IReadOnlyList<TfConflict> left, int merged) => host.Track(ShowLeftAsync(left.Count, merged));

    private async Task ShowLeftAsync(int left, int merged)
    {
        var message = $"TFVC: {(left == 1 ? "1 file has a conflict" : $"{left} files have conflicts")} to resolve before you can check in.{(merged > 0 ? $" {Files(merged)} {(merged == 1 ? "was" : "were")} merged." : string.Empty)}";
        if (await context.Window.ShowNotificationAsync(NotificationSeverity.Warning, message, [Resolve], host.Lifetime).ConfigureAwait(false) == Resolve)
        {
            await context.Commands.ExecuteAsync("tfvc.resolveConflicts", host.Lifetime).ConfigureAwait(false);
        }
    }

    private void Notify(string message) =>
        host.Track(context.Window.ShowNotificationAsync(NotificationSeverity.Info, "TFVC: " + message, cancellationToken: host.Lifetime));

    private static string Files(int count) => count == 1 ? "1 file" : $"{count.ToString(CultureInfo.InvariantCulture)} files";
}
