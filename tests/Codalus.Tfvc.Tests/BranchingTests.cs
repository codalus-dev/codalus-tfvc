using Codalus.Plugins;
using Codalus.Plugins.Testing;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>The Source Control Explorer's Branching and Merging: Branch…, Merge…, View Hierarchy… and a merge's conflicts.</summary>
public sealed partial class TfvcPluginTests
{
    private const string Dev = "$/Contoso/Dev";
    private const string Main = "$/Contoso/Main";

    /// <summary>What tf merge answers.</summary>
    private Func<ProcessResult> _merge = () => FakeTf.Ok("merge, edit: $/Contoso/Dev/src/Program.cs;C1190 -> $/Contoso/Main/src/Program.cs;C1204\n");

    [Fact]
    public void Branches_are_read_with_their_tree_and_the_ones_that_merge_with_the_current_one()
    {
        var branches = TfOutput.ParseBranches(Recorded.Read("branches-exe.txt"));

        Assert.Equal(
            [("$/Contoso/Trunk", 0, null, false), (Main, 1, 1002, true), ("$/Contoso/Release 1.0", 2, 1100, false), ("$/Contoso/Hotfix", 3, 1120, false), (Dev, 2, 1150, false), ("$/Contoso/Old", 1, 1003, false)],
            branches.Select(b => (b.ServerPath, b.Depth, b.FromVersion, b.IsCurrent)));
        Assert.Equal(["$/Contoso/Trunk", "$/Contoso/Release 1.0", Dev], TfOutput.RelatedBranches(branches)); // its parent, then its children
        Assert.Empty(TfOutput.RelatedBranches(TfOutput.ParseBranches("No branches.\n")));

        // The documentation's own example: spaces, and the parent on the first line.
        var documented = TfOutput.ParseBranches("$/jun16-1/App\n>>      $/jun16-1/App-branch   Branched from version 3 <<\n                $/jun16-1/App-branch-prime     Branched from version 5\n        $/jun16-1/App-branch2  Branched from version 3\n");
        Assert.Equal(["$/jun16-1/App", "$/jun16-1/App-branch-prime"], TfOutput.RelatedBranches(documented));
    }

    [Fact]
    public void Candidates_are_read_oldest_first_with_the_partly_merged_ones_marked()
    {
        var candidates = TfOutput.ParseCandidates(Recorded.Read("merge-candidate-exe.txt"));

        Assert.Equal([(1181, false, "Jane Doe", "12/1/2026"), (1184, true, "Jane Doe", "12/3/2026"), (1190, false, "John Smith", "12/9/2026")], candidates.Select(c => (c.Changeset, c.Partial, c.Author, c.Date)));
        Assert.Empty(TfOutput.ParseCandidates("There are no changesets to merge.\n"));
        Assert.Equal("Totals round to two decimals", TfOutput.ParseComments(Recorded.Read("history-range-exe.txt"))[1184]);
    }

    [Fact]
    public async Task Branch_pends_the_branch_and_says_to_check_it_in()
    {
        await OpenExplorerAsync();
        _context.Window.DialogResponder = async dialog =>
        {
            Assert.Equal(Main + "/src-branch", dialog.Find("target")!.Value);
            Assert.Null(dialog.Find("version")); // the latest needs no value
            await dialog.ChangeAsync("kind", "Changeset");
            await dialog.ChangeAsync("target", Main + "/src-v2/");
            Assert.False(await dialog.PressAsync("branch"));
            Assert.Contains("Enter the version", Error(dialog), StringComparison.Ordinal);
            await dialog.ChangeAsync("version", "1180");
            await dialog.ChangeAsync("download", "false");
            Assert.True(await dialog.PressAsync("branch"));
        };

        Assert.Equal(Main + "/src-v2", await BranchingAsync<string>("branch", Main + "/src"));
        await _plugin!.WhenIdleAsync();

        Assert.Equal(["branch", Main + "/src", Main + "/src-v2", "-noprompt", "-version:C1180", "-noget"], _tf.Last("branch").Arguments);
        Assert.Contains("Check it in to create the branch", _context.Window.Notifications[^1].Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Main", "is a server path")]
    [InlineData("$/Contoso", "is a server path")]
    [InlineData(Main + "/src", "can't be the source")]
    [InlineData(Main + "/src/copy", "can't be the source")]
    [InlineData(Main + "/build", "exists already")]
    [InlineData("$/Fabrikam/src", "isn't mapped in the workspace contoso-pc")]
    public async Task Branch_says_what_is_wrong_with_the_target_and_runs_nothing(string target, string why)
    {
        await OpenExplorerAsync();
        _context.Window.DialogResponder = async dialog =>
        {
            await dialog.ChangeAsync("target", target);
            Assert.False(await dialog.PressAsync("branch"));
            Assert.Contains(why, Error(dialog), StringComparison.Ordinal);
            dialog.Cancel();
        };

        await BranchingAsync<object>("branch", Main + "/src");

        Assert.DoesNotContain("branch", _tf.Commands);
    }

    [Fact]
    public async Task Merge_offers_the_related_branches_and_merges_up_to_the_newest_candidate()
    {
        await OpenExplorerAsync();
        _context.Window.DialogResponder = async dialog =>
        {
            await BranchesReadAsync(dialog);
            Assert.Equal(["$/Contoso/Trunk", "$/Contoso/Release 1.0", Dev], dialog.Find("related")!.Options);
            Assert.Equal("$/Contoso/Trunk", dialog.Find("target")!.Value);

            // Another source has other branches (QA: the first one's stayed), and the suggested target goes with them.
            await dialog.ChangeAsync("source", Dev + "/");
            Assert.Null(dialog.Find("related"));
            Assert.Equal(string.Empty, dialog.Find("target")!.Value);
            await dialog.ChangeAsync("target", Main);
            Assert.True(await dialog.PressAsync("merge"));
        };
        _merge = () =>
        {
            Pending.Add((File(Path.Combine("src", "Program.cs")), "merge, edit"));
            return FakeTf.Ok("merged\n");
        };

        Assert.True(await BranchingAsync<bool>("merge", Main));
        await _plugin!.WhenIdleAsync();

        Assert.Equal(["merge", "-candidate", "-recursive", "-noprompt", Dev, Main], _tf.Requests.First(r => r.Arguments[0] == "merge").Arguments);
        Assert.Equal(["merge", "-recursive", "-noprompt", "-version:C1190", Dev, Main], _tf.Last("merge").Arguments);
        Assert.Equal(Root, _tf.Last("merge").WorkingDirectory);
        Assert.Equal("TFVC: Merged Dev into $/Contoso/Main: 1 pending change there to check in.", _context.Window.Notifications[^1].Message);
    }

    [Fact]
    public async Task Merge_takes_selected_changesets_as_one_range()
    {
        await OpenExplorerAsync();
        _context.Window.DialogResponder = async dialog =>
        {
            await BranchesReadAsync(dialog);
            await dialog.ChangeAsync("source", Dev);
            await dialog.ChangeAsync("target", Main);
            await dialog.ChangeAsync("changes", SourceControlExplorer.SelectedChangesets);
            var rows = dialog.Find("candidates")!.Rows!;
            Assert.Equal(["1184 (partly)", "Jane Doe", "12/3/2026", "Totals round to two decimals"], rows[1]);

            Assert.False(await dialog.PressAsync("merge"));
            Assert.Contains("Select the changesets", Error(dialog), StringComparison.Ordinal);
            await dialog.SelectAsync("candidates", "0,2");
            Assert.False(await dialog.PressAsync("merge"));
            Assert.Contains("one range at a time", Error(dialog), StringComparison.Ordinal);
            await dialog.SelectAsync("candidates", "1,0");
            Assert.True(await dialog.PressAsync("merge"));
        };

        await BranchingAsync<bool>("merge", Main);

        Assert.Equal(["merge", "-recursive", "-noprompt", "-version:C1181~C1184", Dev, Main], _tf.Last("merge").Arguments);
        Assert.Equal(1, _tf.Requests.Count(r => r.Arguments.Contains("-candidate"))); // read once for the two branches
    }

    [Fact]
    public async Task Merge_with_nothing_to_merge_or_a_tf_that_refuses_says_so_in_the_dialog()
    {
        var candidates = FakeTf.Ok("There are no changesets to merge.\n");
        await OpenExplorerAsync(r => r.Arguments.Contains("-candidate") ? candidates : null);
        _context.Window.DialogResponder = async dialog =>
        {
            await BranchesReadAsync(dialog);
            await dialog.ChangeAsync("source", Dev);
            await dialog.ChangeAsync("target", Main);
            Assert.False(await dialog.PressAsync("merge"));
            Assert.Contains("there's nothing to merge", Error(dialog), StringComparison.Ordinal);

            candidates = FakeTf.Failed(100, "TF14087: Cannot merge: the items aren't related.");
            await dialog.ChangeAsync("baseless", "true");
            Assert.False(await dialog.PressAsync("merge"));
            Assert.Contains("TF14087", Error(dialog), StringComparison.Ordinal);
            Assert.Contains("-baseless", _tf.Last("merge").Arguments);
            dialog.Cancel();
        };

        await BranchingAsync<object>("merge", Main);

        Assert.All(_tf.Requests.Where(r => r.Arguments[0] == "merge"), r => Assert.Contains("-candidate", r.Arguments));
    }

    [Fact]
    public async Task A_merges_conflict_is_merged_with_the_source_branch_and_its_text_checked_out_and_saved()
    {
        var program = await MergeWithConflictAsync();
        Assert.Contains("1 file has a conflict", _context.Window.Notifications[^1].Message, StringComparison.Ordinal);
        await _context.Commands.ExecuteAsync<int>("tfvc.resolveConflicts");
        _context.Window.MergeResponder = m => "a\nmerged\nz\n";

        await _context.Window.ClickAsync(View, "merge");
        await _plugin!.WhenIdleAsync();

        // The branch's version of the merge, over what it had before the first merged changeset.
        var merge = Assert.Single(_context.Window.Merges);
        Assert.Equal(("text\n", "dev C1190", "dev C1180", "Dev"), (merge.Current, merge.Incoming, merge.Base, merge.IncomingName));
        Assert.Equal("a\nmerged\nz\n", System.IO.File.ReadAllText(program));
        Assert.Contains(_tf.Requests, r => r.Arguments.SequenceEqual(["resolve", "-auto:KeepYours", "-noprompt", program]));
        Assert.Equal(["checkout", program], _tf.Last("checkout").Arguments);
        Assert.Contains("No conflicts.", Texts(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_accepted_merge_that_cannot_be_saved_is_kept_in_a_copy()
    {
        var program = await MergeWithConflictAsync(checkOut: FakeTf.Failed(100, "TF10125: locked by John"));
        await _context.Commands.ExecuteAsync<int>("tfvc.resolveConflicts");
        _context.Window.MergeResponder = _ => "a\nmerged\nz\n";

        await _context.Window.ClickAsync(View, "merge");
        await _plugin!.WhenIdleAsync();

        var message = _context.Window.Notifications[^1].Message;
        Assert.Contains("locked by John", message, StringComparison.Ordinal);
        var copy = message[(message.IndexOf("text is in ", StringComparison.Ordinal) + "text is in ".Length)..message.IndexOf(": check the file out", StringComparison.Ordinal)];
        Assert.Equal("a\nmerged\nz\n", System.IO.File.ReadAllText(copy));
        Assert.Equal("text\n", System.IO.File.ReadAllText(program));
        Directory.Delete(Path.GetDirectoryName(copy)!, recursive: true);
    }

    [Fact]
    public async Task Taking_a_merges_other_version_names_the_source_branch()
    {
        await MergeWithConflictAsync();
        await _context.Commands.ExecuteAsync<int>("tfvc.resolveConflicts");

        await _context.Window.ClickAsync(View, "takeServer");

        Assert.Equal("Take the source branch's version of Program.cs?", Assert.Single(_context.Window.Messages).Options.Message);
        Assert.Contains("the branch you merged", Texts(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_merge_that_fails_says_why_even_with_conflicts_from_before()
    {
        // QA in the IDE: a merge tf refused was reported as the two conflicts that were there already.
        _conflicted.Add(File("README.md"));
        await OpenExplorerAsync(r => r.Arguments[0] == "resolve" ? ConflictAnswer(r) : null);
        _merge = () => FakeTf.Failed(100, "TF14061: You need the Merge permission.");
        _context.Window.DialogResponder = PressMergeAsync;

        await BranchingAsync<object>("merge", Main);
        await _plugin!.WhenIdleAsync();

        Assert.Contains(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Error && n.Message.Contains("TF14061", StringComparison.Ordinal));
    }

    [Fact]
    public async Task View_hierarchy_shows_each_branch_under_the_one_it_comes_from()
    {
        await OpenExplorerAsync();
        ViewNode? tree = null;
        _context.Window.DialogResponder = dialog =>
        {
            tree = dialog.Find("branches");
            dialog.Cancel();
            return Task.CompletedTask;
        };

        await BranchingAsync<object>("hierarchy", Main);

        var trunk = Assert.Single(tree!.Children!);
        Assert.Equal([Main, "$/Contoso/Old"], trunk.Children!.Select(c => c.Text));
        Assert.Equal("from C1002, this one", trunk.Children![0].Description);
        Assert.Equal("$/Contoso/Hotfix", trunk.Children![0].Children![0].Children![0].Text);

        await BranchingAsync<object>("hierarchy", Main + "/src");
        await _plugin!.WhenIdleAsync();
        Assert.Contains("has no branches", _context.Window.Notifications[^1].Message, StringComparison.Ordinal);
    }

    /// <summary>The Merge dialog reads the source's branches once it's open.</summary>
    private static async Task BranchesReadAsync(TestDialog dialog)
    {
        while (All(dialog.Content).Any(n => n.Kind == "progress"))
        {
            await Task.Delay(5, Ct);
        }
    }

    private async Task PressMergeAsync(TestDialog dialog)
    {
        await BranchesReadAsync(dialog);
        await dialog.ChangeAsync("source", Dev);
        await dialog.ChangeAsync("target", Main);
        Assert.True(await dialog.PressAsync("merge"), Error(dialog));
    }

    /// <summary>A merge of Dev into Main that leaves Program.cs in conflict, which tf doesn't list as pending.</summary>
    private async Task<string> MergeWithConflictAsync(ProcessResult? checkOut = null)
    {
        var program = File(Path.Combine("src", "Program.cs"));
        await OpenExplorerAsync(r => r.Arguments switch
        {
            ["checkout", ..] => checkOut,
            ["print", ..] when r.Arguments.Contains(Dev + "/src/Program.cs") => FakeTf.Ok("dev " + r.Arguments.Single(a => a.StartsWith("-version:", StringComparison.Ordinal))["-version:".Length..]),
            ["resolve", ..] => ConflictAnswer(r),
            _ => null,
        });
        _merge = () => Conflict(program);
        _context.Window.DialogResponder = PressMergeAsync;
        Assert.True(await BranchingAsync<bool>("merge", Main));
        await _plugin!.WhenIdleAsync();
        return program;
    }

    private async Task<T?> BranchingAsync<T>(string action, string item) =>
        await _context.Commands.ExecuteAsync<T>("tfvc.sce." + action, Explorer, SourceControlExplorer.ItemsTable, new[] { item });

    private async Task OpenExplorerAsync(Func<ProcessRequest, ProcessResult?>? first = null)
    {
        _tf.Answer = r => first?.Invoke(r) ?? r.Arguments switch
        {
            ["branches", Main, ..] => FakeTf.Ok(Recorded.Read("branches-exe.txt")),
            ["branches", ..] => FakeTf.Ok("No branches.\n"),
            ["merge", ..] when r.Arguments.Contains("-candidate") => FakeTf.Ok(Recorded.Read("merge-candidate-exe.txt")),
            ["merge", ..] => _merge(),
            ["history", Dev, ..] => FakeTf.Ok(Recorded.Read("history-range-exe.txt")),
            _ => ExplorerAnswer(r),
        };
        await StartAsync();
        await _context.Commands.ExecuteAsync<string>("tfvc.showSourceControlExplorer");
        await _plugin!.WhenIdleAsync();
    }

    private static string Error(TestDialog dialog) => string.Join('\n', All(dialog.Content).Where(n => n.Style == "error").Select(n => n.Text));
}
