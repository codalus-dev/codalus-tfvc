using System.Text;
using Codalus.Plugins;
using Codalus.Plugins.Testing;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>Conflicts: found and merged after a get or an unshelve, and resolved on Team Explorer's Resolve Conflicts page.</summary>
public sealed partial class TfvcPluginTests
{
    private const string BaseText = "a\nold\nz\n";
    private const string ServerText = "a\ntheirs\nz\n";

    /// <summary>The files in conflict; those in <see cref="_mergeable"/> go when tf merges by itself.</summary>
    private readonly List<string> _conflicted = [];

    private readonly HashSet<string> _mergeable = [];

    [Fact]
    public async Task Get_latest_merges_what_does_not_overlap_and_leads_to_the_rest()
    {
        var (program, readme) = (File(Path.Combine("src", "Program.cs")), File("README.md"));
        Pending.AddRange([(program, "edit"), (readme, "edit")]);
        _conflicted.AddRange([program, readme]);
        _mergeable.Add(readme);
        _tf.Answer = r => r.Arguments[0] == "get" ? FakeTf.Failed(1, "Conflicts") : ConflictAnswer(r);
        _context.Window.NotificationResponder = n => n.Actions.Contains(ConflictResolver.Resolve) ? ConflictResolver.Resolve : null;
        await StartAsync();

        Assert.Null(await _context.Commands.ExecuteAsync<string>("tfvc.getLatest"));
        await _plugin!.WhenIdleAsync();

        var shown = Assert.Single(_context.Window.Notifications);
        Assert.Equal((NotificationSeverity.Warning, "TFVC: 1 file has a conflict to resolve before you can check in. 1 file was merged."), (shown.Severity, shown.Message));
        Assert.Contains("Conflicts (1)", Texts(), StringComparison.Ordinal); // its button opened the page
        Assert.Equal([program], Files(TeamExplorer.ConflictsTable));
        Assert.Equal("src", Table(TeamExplorer.ConflictsTable).Children![0].Description); // both edited: nothing more to say

        // Pending Changes says it too.
        await _context.Window.ClickAsync(View, "back");
        Assert.Contains("1 file has a conflict", Texts(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_latest_whose_conflicts_were_all_merged_gets_the_rest_and_says_so()
    {
        var readme = File("README.md");
        Pending.Add((readme, "edit"));
        _conflicted.Add(readme);
        _mergeable.Add(readme);
        _tf.Answer = r => r.Arguments[0] == "get" ? _conflicted.Count > 0 ? FakeTf.Failed(1, "Conflicts") : FakeTf.Ok("All files are up to date.\n") : ConflictAnswer(r);
        await StartAsync();

        Assert.Equal("All files are up to date.", await _context.Commands.ExecuteAsync<string>("tfvc.getLatest"));
        await _plugin!.WhenIdleAsync();

        Assert.Equal("TFVC: All files are up to date. 1 file with changes on both sides was merged.", Assert.Single(_context.Window.Notifications).Message);
    }

    /// <summary>tf.exe names a file from the folder it runs in, and says a pending change conflicts when a get would delete the file (a real one's output).</summary>
    [Fact]
    public async Task A_conflict_tf_names_by_a_relative_path_is_listed()
    {
        var program = File(Path.Combine("App", "Program.cs"));
        Pending.AddRange([(program, "edit"), (File(Path.Combine("Other", "Program.cs")), "edit")]);
        _tf.Answer = r => r.Arguments[0] switch
        {
            "get" => FakeTf.Failed(1, $"Conflict {program} - Unable to perform the delete operation because you have a conflicting edit"),
            "resolve" when r.Arguments.Contains("-preview") => FakeTf.Failed(1, Recorded.Read("resolve-preview-delete-exe.txt")),
            _ => ConflictAnswer(r),
        };
        await StartAsync();

        Assert.Null(await _context.Commands.ExecuteAsync<string>("tfvc.getLatest"));
        Assert.Equal(1, await _context.Commands.ExecuteAsync<int>("tfvc.resolveConflicts"));

        Assert.Equal([program], Files(TeamExplorer.ConflictsTable));
        Assert.Equal("App · You have a conflicting pending change", Table(TeamExplorer.ConflictsTable).Children![0].Description);
        Assert.DoesNotContain(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Error);
    }

    [Fact]
    public async Task With_auto_merge_off_every_conflict_is_left()
    {
        var readme = File("README.md");
        Pending.Add((readme, "edit"));
        _conflicted.Add(readme);
        _mergeable.Add(readme);
        _tf.Answer = ConflictAnswer;
        _context.Settings.Set(ConflictResolver.AutoMergeSetting, false);
        await StartAsync();

        Assert.Null(await _context.Commands.ExecuteAsync<string>("tfvc.getLatest"));

        Assert.DoesNotContain(_tf.Requests, r => r.Arguments.Contains("-auto:AutoMerge"));
        Assert.DoesNotContain("-noautoresolve", _tf.Last("get").Arguments); // tf.exe's option only

        // Auto-Resolve All does it when asked.
        await _context.Commands.ExecuteAsync<int>("tfvc.resolveConflicts");
        await _context.Window.ClickAsync(View, "autoResolve");
        await _plugin!.WhenIdleAsync();
        Assert.Equal("TFVC: 1 file merged. No conflicts are left.", _context.Window.Notifications[^1].Message);
        Assert.True(_context.Window.FindElement(View, "merge")!.Disabled);
    }

    [Fact]
    public async Task A_get_that_fails_for_another_reason_says_that()
    {
        _tf.Answer = r => r.Arguments[0] == "get" ? FakeTf.Failed(100, "TF10125: The path must start with $/") : ConflictAnswer(r);
        await StartAsync();

        await _context.Commands.ExecuteAsync<string>("tfvc.getLatest");
        await _plugin!.WhenIdleAsync();

        Assert.Contains("TF10125", Assert.Single(_context.Window.Notifications).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Merging_writes_the_accepted_text_in_the_files_encoding_and_then_resolves()
    {
        var program = await ConflictAsync();
        System.IO.File.WriteAllBytes(program, [0xEF, 0xBB, 0xBF, .. "a\nminé\nz\n"u8]);
        MergeEditorOptions? asked = null;
        _context.Window.MergeResponder = m =>
        {
            asked = m;
            return "a\nminé\ntheirs\nz\n";
        };

        await _context.Window.ClickAsync(View, "merge"); // the only conflict: nothing to select
        await _plugin!.WhenIdleAsync();

        Assert.Equal((program, "a\nminé\nz\n", ServerText, BaseText), (asked!.Path, asked.Current, asked.Incoming, asked.Base));
        Assert.Equal([0xEF, 0xBB, 0xBF, .. "a\nminé\ntheirs\nz\n"u8], System.IO.File.ReadAllBytes(program));
        Assert.Equal(["resolve", "-auto:KeepYours", "-noprompt", program], _tf.Requests.Last(r => r.Arguments[0] == "resolve" && !r.Arguments.Contains("-preview")).Arguments);
        Assert.Contains("No conflicts.", Texts(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_merge_closed_without_accepting_leaves_the_conflict()
    {
        var program = await ConflictAsync();

        await _context.Window.RaiseViewEventAsync(View, new ViewEvent(TeamExplorer.ConflictsTable, "activate", program), Ct);
        await _plugin!.WhenIdleAsync();

        Assert.Single(_context.Window.Merges);
        Assert.Equal("text\n", System.IO.File.ReadAllText(program));
        Assert.Equal([program], Files(TeamExplorer.ConflictsTable));
    }

    [Fact]
    public async Task A_file_changed_while_it_is_merged_is_not_overwritten()
    {
        var program = await ConflictAsync();
        _context.Window.MergeResponder = _ =>
        {
            System.IO.File.WriteAllText(program, "saved from the editor\n");
            return "merged\n";
        };

        await _context.Window.ClickAsync(View, "merge");
        await _plugin!.WhenIdleAsync();

        Assert.Equal("saved from the editor\n", System.IO.File.ReadAllText(program));
        Assert.Contains("changed on disk while you merged it", _context.Window.Notifications[^1].Message, StringComparison.Ordinal);
        Assert.Equal([program], Files(TeamExplorer.ConflictsTable));
    }

    [Theory]
    [InlineData("edit, rename", ServerText, "not an edit")]
    [InlineData("edit", "a\0b", "isn't a text file")]
    [InlineData("edit", BaseText, "isn't with the server's latest version")]
    public async Task What_cannot_be_merged_says_why_and_opens_nothing(string type, string server, string why)
    {
        await ConflictAsync(type, server);

        await _context.Window.ClickAsync(View, "merge");
        await _plugin!.WhenIdleAsync();

        Assert.Empty(_context.Window.Merges);
        Assert.Contains(why, _context.Window.Notifications[^1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Taking_the_servers_version_asks_first_and_keeping_yours_does_not()
    {
        var program = await ConflictAsync();

        await _context.Window.ClickAsync(View, "takeServer"); // cancelled
        Assert.DoesNotContain(_tf.Requests, r => r.Arguments.Contains("-auto:TakeTheirs"));
        Assert.Equal("Take the server version of Program.cs?", Assert.Single(_context.Window.Messages).Options.Message);

        _context.Window.MessageResponder = _ => "Take Server Version";
        await _context.Commands.ExecuteAsync("tfvc.conflict.takeServer", Ct, View, TeamExplorer.ConflictsTable, new[] { program });
        Assert.Contains(_tf.Requests, r => r.Arguments.SequenceEqual(["resolve", "-auto:TakeTheirs", "-noprompt", program]));

        _conflicted.Add(program);
        await _context.Commands.ExecuteAsync<int>("tfvc.refresh");
        await _context.Window.ClickAsync(View, "keepLocal");
        Assert.Contains(_tf.Requests, r => r.Arguments.Contains("-auto:KeepYours"));
        Assert.Equal(2, _context.Window.Messages.Count);
    }

    [Fact]
    public async Task With_several_conflicts_and_none_selected_it_asks_to_select()
    {
        await ConflictAsync();
        _conflicted.Add(File("README.md"));
        await _context.Commands.ExecuteAsync<int>("tfvc.refresh");

        await _context.Window.ClickAsync(View, "keepLocal");
        await _plugin!.WhenIdleAsync();

        Assert.Equal("TFVC: Select the files to resolve first.", _context.Window.Notifications[^1].Message);
        Assert.DoesNotContain(_tf.Requests, r => r.Arguments.Contains("-auto:KeepYours"));
    }

    [Fact]
    public async Task A_check_in_refused_for_conflicts_leads_to_them()
    {
        await ConflictAsync();
        await _context.Window.ClickAsync(View, "back");
        _tf.Answer = r => r.Arguments[0] == "checkin" ? FakeTf.Failed(100, "TF10141: No files checked in: resolve the conflicts and try again.") : ConflictAnswer(r);
        _context.Window.NotificationResponder = n => n.Actions.Contains(ConflictResolver.Resolve) ? ConflictResolver.Resolve : null;

        await _context.Window.ClickAsync(View, "checkIn");
        await _plugin!.WhenIdleAsync();

        Assert.Contains("Conflicts (1)", Texts(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unshelve_that_conflicts_merges_with_the_shelved_version()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        Pending.Add((program, "edit"));
        _tf.Answer = r => r.Arguments switch
        {
            ["shelvesets", ..] => FakeTf.Ok(Recorded.Read("shelvesets-exe.txt")),
            ["status", ..] when r.Arguments.Any(a => a.StartsWith("-shelveset:", StringComparison.Ordinal)) => FakeTf.Ok(Versioned(StatusXml())),
            ["unshelve", ..] => Conflict(program),
            _ => ConflictAnswer(r),
        };
        await StartAsync();
        await _context.Commands.ExecuteAsync("tfvc.findShelvesets", Ct);
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent(TeamExplorer.ShelvesetsTable, "activate", "Login page;Jane Doe"), Ct);

        await _context.Window.ClickAsync(View, "unshelve");
        await _plugin!.WhenIdleAsync();
        Assert.Contains(_context.Window.Notifications, n => n.Actions.Contains(ConflictResolver.Resolve));
        Assert.DoesNotContain(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Error);

        await _context.Commands.ExecuteAsync<int>("tfvc.resolveConflicts");
        await _context.Window.ClickAsync(View, "merge");
        await _plugin.WhenIdleAsync();

        var merge = Assert.Single(_context.Window.Merges);
        Assert.Equal(("a\nshelved\nz\n", "shelveset Login page"), (merge.Incoming, merge.IncomingName));
    }

    [Fact]
    public async Task A_conflict_tf_names_without_its_folder_is_found_among_the_pending_changes()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        Pending.Add((program, "edit"));
        _tf.Answer = r => r.Arguments[0] == "resolve" ? FakeTf.Ok("Program.cs: The item has been deleted.\n") : ConflictAnswer(r);
        await StartAsync();

        Assert.Equal(1, await _context.Commands.ExecuteAsync<int>("tfvc.resolveConflicts"));
        Assert.Equal([program], Files(TeamExplorer.ConflictsTable));
        Assert.Equal("src · The item has been deleted", Table(TeamExplorer.ConflictsTable).Children![0].Description);

        // One it can't tell is a failure the user sees, never "no conflicts".
        Pending.Clear();
        await _context.Commands.ExecuteAsync<int?>("tfvc.resolveConflicts");
        await _plugin!.WhenIdleAsync();
        Assert.Contains("tf reports a conflict in Program.cs", _context.Window.Notifications[^1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_files_text_keeps_its_encoding()
    {
        byte[][] files = [[.. "plain"u8], [0xEF, 0xBB, 0xBF, .. "bom"u8], [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("é")], [0x63, 0xE9]];
        Assert.All(files, bytes =>
        {
            var text = FileText.Decode(bytes);
            Assert.Equal(bytes, text.Encode(text.Text));
            Assert.True(FileText.IsText(text.Text));
        });
        Assert.Equal("cé", FileText.Decode([0x63, 0xE9]).Text);
        Assert.Equal("c€", Encoding.UTF8.GetString(FileText.Decode([0x63, 0xE9]).Encode("c€"))); // Latin-1 can't hold it
    }

    /// <summary>Program.cs edited here and on the server, with the Resolve Conflicts page open on it.</summary>
    private async Task<string> ConflictAsync(string type = "edit", string server = ServerText)
    {
        var program = File(Path.Combine("src", "Program.cs"));
        Pending.Add((program, type));
        _conflicted.Add(program);
        _tf.Answer = r => r.Arguments[0] == "print" && r.Arguments.Contains("-version:T") ? FakeTf.Ok(server) : ConflictAnswer(r);
        await StartAsync();
        Assert.Equal(1, await _context.Commands.ExecuteAsync<int>("tfvc.resolveConflicts"));
        return program;
    }

    private ProcessResult Conflict(string path)
    {
        _conflicted.Add(path);
        return FakeTf.Failed(1, "Conflicts");
    }

    private ProcessResult ConflictAnswer(ProcessRequest request)
    {
        var arguments = request.Arguments;
        switch (arguments[0])
        {
            case "status":
                return FakeTf.Ok(Versioned(StatusXml()));
            case "print":
                return FakeTf.Ok(arguments.Contains("-version:T") ? ServerText : arguments.Any(a => a.StartsWith("-shelveset:", StringComparison.Ordinal)) ? "a\nshelved\nz\n" : BaseText);
            case "resolve" when arguments.Contains("-preview"):
                return _conflicted.Count == 0
                    ? FakeTf.Failed(1, "There are no conflicts to resolve.")
                    : new ProcessResult(1, string.Concat(_conflicted.Select(c => $"{c}: The item content has changed\n")), string.Empty);
            case "resolve" when arguments.Contains("-auto:AutoMerge"):
                _conflicted.RemoveAll(_mergeable.Contains);
                return new ProcessResult(_conflicted.Count == 0 ? 0 : 1, string.Empty, string.Empty);
            case "resolve":
                _conflicted.RemoveAll(arguments.Contains);
                return FakeTf.Ok();
            default:
                return Answer(request);
        }
    }

    private static string Versioned(string status) => status.Replace(" change-type=", " version=\"1204\" change-type=", StringComparison.Ordinal);
}
