using Codalus.Plugins;
using Codalus.Plugins.Testing;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>
/// The Pending Changes window (plugin API 1.5.0) as the classic IDE lays it out: its trees, row menus, exclusions,
/// check-in, the Promote page, Shelve and the shelveset pages.
/// </summary>
public sealed partial class TfvcPluginTests
{
    private const string View = PendingChangesWindow.ViewId;

    [Fact]
    public async Task The_window_shows_the_workspace_and_its_changes_as_folder_trees()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        var added = File(Path.Combine("src", "New.cs"));
        var readme = File("README.md");
        var notes = File("notes.txt");
        Pending.AddRange([(program, "edit"), (added, "add"), (readme, "edit")]);
        Detected.Add((notes, "add"));

        await StartAsync();

        Assert.Contains("contoso-pc", Texts(), StringComparison.Ordinal);
        Assert.NotNull(_context.Window.FindElement(View, "checkIn"));
        Assert.Equal(["Shelve…", "Find Shelvesets"], _context.Window.FindElement(View, "shelveMenu")!.Children!.Select(c => c.Text));
        Assert.Equal("multiline", _context.Window.FindElement(View, "comment:0")!.Style);

        // Included Changes: a folder (its path) over its files, with the icon theme's icons; an edit has no description.
        var included = Table(PendingChangesWindow.IncludedTable);
        Assert.True(included.MultiSelect);
        Assert.Equal([PendingChangesWindow.FolderPrefix + Root, PendingChangesWindow.FolderPrefix + Solution], included.Children!.Select(f => f.Id));
        var src = included.Children![1];
        Assert.Equal(("folder:src", "folder"), (src.Icon, src.Context));
        Assert.Equal([(added, "New.cs", "[add]", "new", "file:New.cs"), (program, "Program.cs", "", "changed", "file:Program.cs")],
            src.Children!.Select(f => (f.Id!, f.Text!, f.Description!, f.Context!, f.Icon!)));

        // Excluded Changes is empty, with a link to the detected change.
        Assert.Null(_context.Window.FindElement(View, PendingChangesWindow.ExcludedTable));
        Assert.Equal("Detected: 1 add(s)", _context.Window.FindElement(View, "detected")!.Text);

        // View as List: the files alone, their folders as descriptions.
        await _context.Window.ClickAsync(View, "viewList");
        Assert.Equal(new[] { program, added, readme }.Order(StringComparer.OrdinalIgnoreCase), Table(PendingChangesWindow.IncludedTable).Children!.Select(f => f.Id));
    }

    [Fact]
    public async Task Without_a_workspace_the_window_offers_to_connect()
    {
        _tf.Answer = r => r.Arguments[0] == "workfold" ? FakeTf.Failed(100, Recorded.Read("workfold-none-exe.txt")) : Answer(r);

        await StartAsync();

        Assert.Contains("isn't in a TFVC workspace", Texts(), StringComparison.Ordinal);
        Assert.NotNull(_context.Window.FindElement(View, "connect"));
        Assert.Null(_context.Window.FindElement(View, PendingChangesWindow.IncludedTable));
    }

    [Fact]
    public async Task Excluded_changes_stay_out_of_the_check_in_and_across_restarts()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        var other = File(Path.Combine("src", "Other.cs"));
        Pending.AddRange([(program, "edit"), (other, "edit")]);
        await StartAsync();

        // The row menu's arguments: the view, the table, the rows' ids.
        Assert.Equal(other, await _context.Commands.ExecuteAsync<string>("tfvc.exclude", View, PendingChangesWindow.IncludedTable, new[] { other }));

        Assert.Equal([program], Files(PendingChangesWindow.IncludedTable));
        Assert.Equal([other], Files(PendingChangesWindow.ExcludedTable));
        Assert.Equal(["pending", "excluded"], Provider().State!.Groups.Select(g => g.Id)); // the shared window too

        // Ctrl+Enter in the comment checks in the included file only, by name.
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent("comment:0", "submit", "Only the program"), Ct);
        var checkin = _tf.Last("checkin").Arguments;
        Assert.Equal(["checkin", "-noprompt"], checkin.Take(2));
        Assert.Equal(program, checkin[^1]);
        Assert.DoesNotContain(other, checkin);
        Assert.NotNull(_context.Window.FindElement(View, "comment:1")); // a new, empty comment box

        // A new start remembers the exclusion; the file drops out once it isn't pending.
        await _plugin!.DeactivateAsync(Ct);
        _context.DisposeSubscriptions();
        await StartAsync();
        Assert.Equal([other], Files(PendingChangesWindow.ExcludedTable));
        Pending.RemoveAll(c => c.Path == other);
        await _context.Commands.ExecuteAsync<int?>("tfvc.refresh");
        Pending.Add((other, "edit"));
        await _context.Commands.ExecuteAsync<int?>("tfvc.refresh");
        Assert.Contains(other, Files(PendingChangesWindow.IncludedTable));
    }

    [Fact]
    public async Task A_check_in_tf_refuses_says_why_and_keeps_the_comment()
    {
        Pending.Add((File("a.txt"), "edit"));
        _tf.Answer = r => r.Arguments[0] == "checkin" ? FakeTf.Failed(100, "TF10141: No files checked in: resolve the conflicts and try again.") : Answer(r);
        string? shown = null;
        _context.Window.NotificationResponder = n => n.Severity == NotificationSeverity.Error ? (shown = "Show Output") : null;
        await StartAsync();

        await _context.Window.RaiseViewEventAsync(View, new ViewEvent("comment:0", "change", "A change"), Ct);
        await _context.Window.ClickAsync(View, "checkIn");
        await _plugin!.WhenIdleAsync();

        var failure = Assert.Single(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Error);
        Assert.StartsWith("TFVC: ", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Show Output", failure.Actions);
        Assert.Equal("Show Output", shown);
        Assert.DoesNotContain(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Info);
        Assert.Equal("A change", _context.Window.FindElement(View, "comment:0")!.Value); // the comment is still there to try again
    }

    [Fact]
    public async Task A_check_in_tf_isnt_signed_in_for_signs_in_and_checks_in()
    {
        Pending.Add((File("a.txt"), "edit"));
        var signedIn = false;
        _tf.Answer = r => r.Arguments[0] == "checkin" && !signedIn ? FakeTf.Failed(100, "TF30063: You are not authorized to access https://dev.azure.com/contoso/.") : Answer(r);
        _terminals.OnOpen = () => signedIn = true;
        _context.Window.MessageResponder = m => m.Buttons.Contains(TfSignIn.SignInInTerminal) ? TfSignIn.SignInInTerminal : null;
        await StartAsync();

        await _context.Window.RaiseViewEventAsync(View, new ViewEvent("comment:0", "submit", "A change"), Ct);

        Assert.Single(_terminals.Opened);
        Assert.Equal(2, _tf.Requests.Count(r => r.Arguments[0] == "checkin"));
        Assert.DoesNotContain(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Error);
        Assert.NotNull(_context.Window.FindElement(View, "comment:1")); // checked in: a new, empty comment box
    }

    [Fact]
    public async Task Exclude_all_and_include_all_move_every_change()
    {
        var a = File("a.txt");
        var b = File(Path.Combine("src", "b.txt"));
        Pending.AddRange([(a, "edit"), (b, "edit")]);
        await StartAsync();

        await _context.Window.ClickAsync(View, "excludeAll");
        Assert.Null(_context.Window.FindElement(View, PendingChangesWindow.IncludedTable));
        Assert.True(_context.Window.FindElement(View, "checkIn")!.Disabled);
        Assert.Equal([a, b], Files(PendingChangesWindow.ExcludedTable));

        await _context.Window.ClickAsync(View, "includeAll");
        Assert.Equal([a, b], Files(PendingChangesWindow.IncludedTable));
    }

    [Fact]
    public async Task A_folders_row_menu_acts_on_its_files()
    {
        var a = File(Path.Combine("src", "a.txt"));
        var b = File(Path.Combine("src", "b.txt"));
        var c = File("c.txt");
        Pending.AddRange([(a, "edit"), (b, "edit"), (c, "edit")]);
        await StartAsync();
        _context.Window.MessageResponder = m => m.Buttons.Contains("Undo Changes") ? "Undo Changes" : null;

        Assert.True(await _context.Commands.ExecuteAsync<bool>("tfvc.undo", View, PendingChangesWindow.IncludedTable, new[] { PendingChangesWindow.FolderPrefix + Solution }));

        Assert.Contains(_context.Window.Messages, m => m.Options.Message.StartsWith("Undo pending changes to 2 files?", StringComparison.Ordinal));
        Assert.Equal(["undo", "-noprompt", a, b], _tf.Last("undo").Arguments);
    }

    [Fact]
    public async Task Double_clicking_a_file_compares_it_through_the_shell()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        Pending.Add((program, "edit"));
        var compared = new List<string[]>();
        _context.Commands.OnShellCommand("sourceControl.openChange", args =>
        {
            compared.Add([.. args.Select(a => a.GetString()!)]);
            return null;
        });
        await StartAsync();

        await _context.Window.RaiseViewEventAsync(View, new ViewEvent(PendingChangesWindow.IncludedTable, "activate", program), Ct);
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent(PendingChangesWindow.IncludedTable, "activate", PendingChangesWindow.FolderPrefix + Solution), Ct);

        Assert.Equal([["tfvc", program]], compared); // a folder's double-click only expands it
    }

    [Fact]
    public async Task Selected_files_stay_selected_when_the_changes_are_read_again()
    {
        var a = File("a.txt");
        var b = File("b.txt");
        Pending.AddRange([(a, "edit"), (b, "edit")]);
        await StartAsync();

        await _context.Window.RaiseViewEventAsync(View, new ViewEvent(PendingChangesWindow.IncludedTable, "select", b), Ct);
        Pending.Add((File("0.txt"), "edit"));
        await _context.Commands.ExecuteAsync<int?>("tfvc.refresh");

        Assert.Equal(b, Table(PendingChangesWindow.IncludedTable).Value);
    }

    [Fact]
    public async Task The_detected_link_opens_promote_which_adds_and_deletes()
    {
        var notes = File("notes.txt");
        var gone = Path.Combine(Root, "gone.txt");
        Detected.AddRange([(notes, "add"), (gone, "delete")]);
        await StartAsync();
        Assert.Equal("Detected: 1 add(s), 1 delete(s)", _context.Window.FindElement(View, "detected")!.Text);

        await _context.Window.ClickAsync(View, "detected");
        Assert.Contains("Promote Candidate Changes", Texts(), StringComparison.Ordinal);
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent(PendingChangesWindow.DetectedTable, "select", notes), Ct);
        await _context.Window.ClickAsync(View, "promote");
        Assert.Equal(["add", notes], _tf.Last("add").Arguments);

        await _context.Window.ClickAsync(View, "promoteAll");
        Assert.Equal(["delete", gone], _tf.Last("delete").Arguments);
        await _context.Window.ClickAsync(View, "back");
        Assert.NotNull(_context.Window.FindElement(View, "checkIn"));
    }

    [Fact]
    public async Task Shelve_names_the_shelveset_and_keeps_or_undoes_the_changes()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        Pending.Add((program, "edit"));
        string? comment = null;
        _tf.Answer = r =>
        {
            if (r.Arguments[0] == "shelve")
            {
                comment = System.IO.File.ReadAllText(r.Arguments.Single(a => a.StartsWith("-comment:@", StringComparison.Ordinal))["-comment:@".Length..]);
                return FakeTf.Ok("Program.cs\n\nShelveset Login page created.\n");
            }

            return Answer(r);
        };
        await StartAsync();

        await _context.Commands.ExecuteAsync<object>("tfvc.shelve");
        Assert.Contains("Preserve pending changes locally", Texts(), StringComparison.Ordinal);
        await _context.Window.ClickAsync(View, "doShelve"); // no name yet
        Assert.Contains(_context.Window.Notifications, n => n.Message == "TFVC: name the shelveset.");

        await _context.Window.ChangeAsync(View, "shelveName:0", "Login page");
        await _context.Window.ChangeAsync(View, "shelveComment:0", "Half done");
        await _context.Window.ChangeAsync(View, "preserve", "false");
        await _context.Window.ClickAsync(View, "doShelve");

        Assert.Equal(["shelve", "-noprompt", "-move"], _tf.Last("shelve").Arguments.Take(3));
        Assert.Equal(["-recursive", "Login page", Root], _tf.Last("shelve").Arguments.TakeLast(3));
        Assert.Equal("Half done", comment);
        Assert.Contains(_context.Window.Notifications, n => n.Message == "TFVC: Shelveset Login page created.");
        Assert.NotNull(_context.Window.FindElement(View, "checkIn")); // back on Pending Changes
    }

    [Fact]
    public async Task Find_shelvesets_lists_them_and_a_shelveset_compares_unshelves_and_deletes()
    {
        var login = Path.Combine(Root, "src", "Login.cs");
        _tf.Answer = r => r.Arguments switch
        {
            ["shelvesets", ..] => FakeTf.Ok(Recorded.Read("shelvesets-exe.txt")),
            ["status", var shelveset, ..] when shelveset.StartsWith("-shelveset:", StringComparison.Ordinal) =>
                FakeTf.Ok($"<status><pending-changes><pending-change server-item=\"$/Contoso/Main/src/Login.cs\" version=\"1204\" change-type=\"edit\"/><pending-change server-item=\"$/Contoso/Main/src/LoginView.cs\" version=\"0\" change-type=\"add\"/></pending-changes></status>"),
            ["print", var which, ..] => FakeTf.Ok(which.StartsWith("-shelveset:", StringComparison.Ordinal) ? "shelved text\n" : "base text\n"),
            _ => Answer(r),
        };
        string[]? diff = null;
        _context.Commands.OnShellCommand("workbench.openDiff", args =>
        {
            diff = [.. args.Select(a => a.GetString()!)];
            return null;
        });
        await StartAsync();

        await _context.Commands.ExecuteAsync<object>("tfvc.findShelvesets");
        Assert.Equal(["shelvesets", "-format:brief"], _tf.Last("shelvesets").Arguments);
        var list = Table(PendingChangesWindow.ShelvesetsTable);
        Assert.Equal(["Login page;Jane Doe", "Hotfix 1.2;Jane Doe"], list.Children!.Select(s => s.Id));
        Assert.Equal("Jane Doe · The new login page, half done", list.Children![0].Description);

        // Everyone's: the owner box.
        await _context.Window.ChangeAsync(View, "owner", "*");
        Assert.Equal(["shelvesets", "-format:brief", "-owner:*"], _tf.Last("shelvesets").Arguments);

        // A shelveset's details: its files under their server folder.
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent(PendingChangesWindow.ShelvesetsTable, "activate", "Login page;Jane Doe"), Ct);
        Assert.Equal(["status", "-shelveset:Login page;Jane Doe", "-recursive", "-format:xml"], _tf.Last("status").Arguments);
        var files = Table(PendingChangesWindow.ShelvedTable).Children!.Single().Children!;
        Assert.Equal([("$/Contoso/Main/src/Login.cs", "changed"), ("$/Contoso/Main/src/LoginView.cs", "new")], files.Select(f => (f.Id!, f.Context!)));

        // Comparing a shelved file: the changeset it's based on against the shelved text, where it goes in the workspace.
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent(PendingChangesWindow.ShelvedTable, "activate", "$/Contoso/Main/src/Login.cs"), Ct);
        Assert.Equal([login, "Login.cs;C1204", "base text\n", "Login.cs (Login page)", "shelved text\n"], diff!);
        Assert.Equal(["print", "-version:C1204", "$/Contoso/Main/src/Login.cs"], _tf.Requests.Where(r => r.Arguments[0] == "print").First().Arguments);

        // Unshelve, then Delete (asked first).
        await _context.Window.ClickAsync(View, "unshelve");
        Assert.Equal(["unshelve", "-noprompt", "Login page;Jane Doe"], _tf.Last("unshelve").Arguments);
        Assert.NotNull(_context.Window.FindElement(View, "checkIn"));

        _context.Window.MessageResponder = m => m.Buttons.Contains("Delete") ? "Delete" : null;
        Assert.Null(await _context.Commands.ExecuteAsync<object>("tfvc.deleteShelveset", View, PendingChangesWindow.ShelvesetsTable, new[] { "Hotfix 1.2;Jane Doe" }));
        Assert.Equal(["shelve", "-delete", "-noprompt", "Hotfix 1.2;Jane Doe"], _tf.Last("shelve").Arguments);
    }

    [Fact]
    public void Shelvesets_and_a_shelvesets_changes_are_read_from_tfs_output()
    {
        Assert.Equal(
            [new TfShelveset("Login page", "Jane Doe", "The new login page, half done"), new TfShelveset("Hotfix 1.2", "Jane Doe", null)],
            TfOutput.ParseShelvesets(Recorded.Read("shelvesets-exe.txt")));

        var changes = TfOutput.ParseDetailed(Recorded.Read("shelveset-status-detailed.txt")).Pending;
        Assert.Equal([("$/Contoso/Main/src/Login.cs", (int?)1204, @"C:\src\Contoso\Main\src\Login.cs"), ("$/Contoso/Main/src/LoginView.cs", null, "")],
            changes.Select(c => (c.ServerPath!, c.Version, c.LocalPath)));
    }

    private ViewNode Table(string id) => _context.Window.FindElement(View, id) ?? throw new InvalidOperationException($"No tree {id}.");

    /// <summary>A tree's files, folders left out, in order.</summary>
    private List<string> Files(string id)
    {
        static IEnumerable<ViewNode> Walk(IEnumerable<ViewNode>? items) => (items ?? []).SelectMany(i => new[] { i }.Concat(Walk(i.Children)));
        return [.. Walk(Table(id).Children).Where(i => i.Context != "folder").Select(i => i.Id!)];
    }

    /// <summary>The window's texts in one string.</summary>
    private string Texts()
    {
        static IEnumerable<string> Walk(ViewNode? node) => node is null ? [] :
            new[] { node.Text, node.Value }.OfType<string>().Concat((node.Children ?? []).SelectMany(Walk));
        return string.Join(" | ", Walk(_context.Window.GetView(View)));
    }
}
