using System.Text.Json;
using Codalus.Plugins;
using Codalus.Plugins.Testing;

namespace Codalus.Tfvc.Tests;

/// <summary>The Pending Changes window (plugin API 1.4.0): its view, its row menus' commands, exclusions and check-in.</summary>
public sealed partial class TfvcPluginTests
{
    private const string View = PendingChangesWindow.ViewId;

    [Fact]
    public async Task The_window_shows_the_workspace_and_its_changes_with_row_ids_and_contexts()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        var added = File(Path.Combine("src", "New.cs"));
        var notes = File("notes.txt");
        Pending.AddRange([(program, "edit"), (added, "add")]);
        Detected.Add((notes, "add"));

        await StartAsync();

        Assert.Contains("contoso-pc on https://dev.azure.com/contoso/", Texts(), StringComparison.Ordinal);
        var included = Table(PendingChangesWindow.IncludedTable);
        Assert.True(included.MultiSelect);
        Assert.Equal([added, program], included.RowIds);
        Assert.Equal(["new", "changed"], included.RowContexts);
        Assert.Equal([["New.cs", "src", "add"], ["Program.cs", "src", "edit"]], included.Rows!.Select(r => r.ToArray()));
        Assert.Equal([notes], Table(PendingChangesWindow.DetectedTable).RowIds);
        Assert.Null(_context.Window.FindElement(View, PendingChangesWindow.ExcludedTable)); // none excluded
        Assert.False(_context.Window.FindElement(View, "checkIn")!.Disabled);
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

        // The row menu's arguments: the view, the table, the rows' paths.
        Assert.Equal(other, await _context.Commands.ExecuteAsync<string>("tfvc.exclude", View, PendingChangesWindow.IncludedTable, new[] { other }));

        Assert.Equal([program], Table(PendingChangesWindow.IncludedTable).RowIds);
        Assert.Equal([other], Table(PendingChangesWindow.ExcludedTable).RowIds);
        Assert.Equal(["pending", "excluded"], Provider().State!.Groups.Select(g => g.Id)); // the shared window too

        // Check In takes the window's comment and only the included file, by name.
        await _context.Window.ChangeAsync(View, "comment:0", "Only the program");
        await _context.Window.ClickAsync(View, "checkIn");
        var checkin = _tf.Last("checkin").Arguments;
        Assert.Equal(["checkin", "-noprompt"], checkin.Take(2));
        Assert.Equal(program, checkin[^1]);
        Assert.DoesNotContain(other, checkin);
        Assert.DoesNotContain("-recursive", checkin);
        Assert.NotNull(_context.Window.FindElement(View, "comment:1")); // a new, empty comment box

        // A new start remembers the exclusion; the file drops out once it isn't pending.
        await _plugin!.DeactivateAsync(Ct);
        _context.DisposeSubscriptions();
        await StartAsync();
        Assert.Equal([other], Table(PendingChangesWindow.ExcludedTable).RowIds);
        Pending.RemoveAll(c => c.Path == other);
        await _context.Commands.ExecuteAsync<int?>("tfvc.refresh");
        Pending.Add((other, "edit"));
        await _context.Commands.ExecuteAsync<int?>("tfvc.refresh");
        Assert.Contains(other, Table(PendingChangesWindow.IncludedTable).RowIds!);
    }

    [Fact]
    public async Task Including_an_excluded_change_brings_it_back()
    {
        var program = File(Path.Combine("src", "Program.cs"));
        Pending.Add((program, "edit"));
        await StartAsync();
        await _context.Commands.ExecuteAsync<string>("tfvc.exclude", View, PendingChangesWindow.IncludedTable, new[] { program });
        Assert.True(_context.Window.FindElement(View, "checkIn")!.Disabled);

        await _context.Commands.ExecuteAsync<string>("tfvc.includeExcluded", View, PendingChangesWindow.ExcludedTable, new[] { program });

        Assert.Equal([program], Table(PendingChangesWindow.IncludedTable).RowIds);
        Assert.Null(_context.Window.FindElement(View, PendingChangesWindow.ExcludedTable));
    }

    [Fact]
    public async Task Undo_on_several_rows_asks_once_and_undoes_them_together()
    {
        var a = File("a.txt");
        var b = File("b.txt");
        Pending.AddRange([(a, "edit"), (b, "edit")]);
        await StartAsync();
        _context.Window.NotificationResponder = n => n.Actions.Contains("Undo") ? "Undo" : null;

        Assert.True(await _context.Commands.ExecuteAsync<bool>("tfvc.undo", View, PendingChangesWindow.IncludedTable, new[] { a, b }));

        Assert.Contains(_context.Window.Notifications, n => n.Message.StartsWith("Undo the pending changes to 2 files?", StringComparison.Ordinal));
        Assert.Equal(["undo", "-noprompt", a, b], _tf.Last("undo").Arguments);
    }

    [Fact]
    public async Task Double_clicking_a_change_compares_it_through_the_shell()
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

        await _context.Window.RaiseViewEventAsync(View, new ViewEvent(PendingChangesWindow.IncludedTable, "activate", Row: 0), Ct);

        Assert.Equal([["tfvc", program]], compared);
    }

    [Fact]
    public async Task Selected_rows_stay_selected_when_the_changes_are_read_again()
    {
        var a = File("a.txt");
        var b = File("b.txt");
        Pending.AddRange([(a, "edit"), (b, "edit")]);
        await StartAsync();

        await _context.Window.RaiseViewEventAsync(View, new ViewEvent(PendingChangesWindow.IncludedTable, "select", "1", 1), Ct);
        Pending.Insert(0, (File("0.txt"), "edit")); // a new first row
        await _context.Commands.ExecuteAsync<int?>("tfvc.refresh");

        Assert.Equal("2", Table(PendingChangesWindow.IncludedTable).Value); // b.txt moved down
    }

    [Fact]
    public async Task Too_many_included_files_for_one_command_line_are_refused()
    {
        var excluded = File("excluded.txt");
        Pending.Add((excluded, "edit"));
        Pending.AddRange(Enumerable.Range(0, 400).Select(i => (Path.Combine(Root, "src", new string('x', 80) + i + ".cs"), "edit")));
        await StartAsync();
        await _context.Commands.ExecuteAsync<string>("tfvc.exclude", View, PendingChangesWindow.IncludedTable, new[] { excluded });

        await _context.Window.ClickAsync(View, "checkIn");

        Assert.DoesNotContain("checkin", _tf.Commands);
        Assert.Contains(_context.Window.Notifications, n => n.Message.Contains("too many to name on one command line", StringComparison.Ordinal));
    }

    private ViewNode Table(string id) => _context.Window.FindElement(View, id) ?? throw new InvalidOperationException($"No table {id}.");

    /// <summary>The window's texts in one string.</summary>
    private string Texts()
    {
        static IEnumerable<string> Walk(ViewNode? node) => node is null ? [] :
            new[] { node.Text, node.Value }.OfType<string>().Concat((node.Children ?? []).SelectMany(Walk));
        return string.Join(" | ", Walk(_context.Window.GetView(View)));
    }
}
