using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>View History: a document with an item's changesets, and what can be done with them.</summary>
public sealed partial class TfvcPluginTests
{
    private const string ServerProgram = "$/Contoso/Main/App/Program.cs";

    private readonly List<string> _diffs = [];

    [Fact]
    public async Task View_history_opens_a_document_with_the_files_changesets()
    {
        var (program, view) = await HistoryAsync();

        Assert.Equal("History - Program.cs", _context.Window.ViewDocuments[view].Title);
        Assert.Equal(["history", program, "-noprompt", "-format:detailed", "-stopafter:100"], _tf.Last("history").Arguments);
        var table = _context.Window.FindElement(view, HistoryWindow.ChangesetsTable)!;
        Assert.Equal(["Changeset", "Change", "User", "Date", "Path", "Comment"], table.Columns);
        Assert.Equal(["8", "7", "6", "5"], table.RowIds);
        Assert.Equal(["6", "edit", "contoso", TfDates.Current.Short("Κυριακή, 6 Δεκεμβρίου 2026 8:29:20 μμ"), ServerProgram, "test checkin"], table.Rows![2]);
        Assert.Equal(program, _context.Window.FindElement(view, "location")!.Value);
        Assert.False(_context.Window.OutputChannels["TFVC"].Shown); // it only wrote to the console before
        Assert.Null(_context.Window.FindElement(view, "more"));
    }

    [Fact]
    public async Task A_changeset_is_compared_with_the_one_before_and_two_with_each_other()
    {
        var (_, view) = await HistoryAsync();

        await _context.Commands.ExecuteAsync<object>("tfvc.changeset.compare", view, HistoryWindow.ChangesetsTable, new[] { "7" });
        Assert.Equal("Program.cs;C6|text C6|Program.cs;C7|text C7", _diffs[^1]);

        await SelectAsync(view, "0,3");
        await _context.Window.ClickAsync(view, "compare");
        Assert.Equal("Program.cs;C5|text C5|Program.cs;C8|text C8", _diffs[^1]);

        await SelectAsync(view, "3"); // the first: it added the file
        await _context.Window.ClickAsync(view, "compare");
        Assert.Equal("Program.cs (new)||Program.cs;C5|text C5", _diffs[^1]);

        await _context.Window.ClickAsync(view, "compareLocal");
        Assert.Equal("Program.cs;C5|text C5|Program.cs (local)|text\n", _diffs[^1]);
    }

    [Fact]
    public async Task Changeset_details_list_everything_it_changed()
    {
        var (_, view) = await HistoryAsync();

        await _context.Window.RaiseViewEventAsync(view, new ViewEvent(HistoryWindow.ChangesetsTable, "activate", Row: 3), Ct);

        Assert.Equal(["changeset", "5", "-noprompt", "-collection:https://dev.azure.com/contoso/"], _tf.Last("changeset").Arguments);
        var files = _context.Window.FindElement(view, HistoryWindow.FilesTable)!;
        Assert.Equal(5, files.Rows!.Count);
        Assert.Equal(["App.csproj", "add", "$/Contoso/Main/App"], files.Rows[3]);

        await _context.Window.RaiseViewEventAsync(view, new ViewEvent(HistoryWindow.FilesTable, "activate", Row: 4), Ct);
        Assert.Equal("Program.cs (new)||Program.cs;C5|text C5", _diffs[^1]);

        await _context.Window.ClickAsync(view, "closeDetails");
        Assert.Null(_context.Window.FindElement(view, HistoryWindow.FilesTable));
    }

    [Fact]
    public async Task A_version_opens_read_only_and_can_be_got()
    {
        var (program, view) = await HistoryAsync();
        string? opened = null;
        _context.Commands.OnShellCommand("workbench.openFile", a => { opened = a[0].GetString(); return null; });

        await SelectAsync(view, "1");
        await _context.Window.ClickAsync(view, "view");
        Assert.Equal("Program;C7.cs", Path.GetFileName(opened));
        Assert.Equal("text C7", System.IO.File.ReadAllText(opened!));
        Assert.True(new FileInfo(opened!).IsReadOnly);

        await _context.Window.ClickAsync(view, "get");
        Assert.Equal(["get", "-noprompt", "-version:C7", program], _tf.Last("get").Arguments);
    }

    [Fact]
    public async Task A_folders_history_has_its_own_columns_and_everything_in_it()
    {
        await HistoryAsync();
        var app = Path.Combine(Root, "App");

        await _context.Commands.ExecuteAsync<string>("tfvc.history", app);

        var view = HistoryWindow.ViewIdPrefix + app;
        Assert.Contains("-recursive", _tf.Last("history").Arguments);
        Assert.Equal(["Changeset", "User", "Date", "Comment"], _context.Window.FindElement(view, HistoryWindow.ChangesetsTable)!.Columns);
        Assert.True(_context.Window.FindElement(view, "compare")!.Disabled);
        Assert.False(_context.Window.FindElement(view, "get")!.Disabled);

        // Another location opens beside it, and this one's box shows its own item again.
        await _context.Window.RaiseViewEventAsync(view, new ViewEvent("location", "change", ServerProgram), Ct);
        Assert.Equal("History - Program.cs", _context.Window.ViewDocuments[HistoryWindow.ViewIdPrefix + ServerProgram].Title);
        Assert.Equal(app, _context.Window.FindElement(view, "location")!.Value);
    }

    [Fact]
    public async Task A_history_that_is_empty_fails_or_is_closed()
    {
        var (_, view) = await HistoryAsync();
        await _context.Window.CloseViewDocumentAsUserAsync(view, Ct);
        await _context.Commands.ExecuteAsync<object>("tfvc.changeset.get", view, HistoryWindow.ChangesetsTable, new[] { "7" });
        Assert.DoesNotContain("get", _tf.Commands); // closed: nothing to act on

        var added = File(Path.Combine("App", "New.cs"));
        _tf.Answer = r => r.Arguments[0] == "history" ? FakeTf.Ok(Recorded.Read("history-none-exe.txt")) : Answer(r);
        await _context.Commands.ExecuteAsync<string>("tfvc.history", added);
        Assert.Contains("hasn't been checked in yet", Texts(HistoryWindow.ViewIdPrefix + added), StringComparison.Ordinal);

        _tf.Answer = r => r.Arguments[0] == "history" ? FakeTf.Failed(100, "TF400324: the server isn't available") : Answer(r);
        await _context.Window.ClickAsync(HistoryWindow.ViewIdPrefix + added, "refresh");
        Assert.Contains("TF400324", Texts(HistoryWindow.ViewIdPrefix + added), StringComparison.Ordinal);
    }

    [Fact]
    public void Changesets_keep_their_comments_lines_and_leave_other_parts_out()
    {
        var read = Assert.Single(TfOutput.ParseChangesets("""
            Changeset: 12
            User: John Smith
            Date: Friday, November 27, 2026 11:40:05 AM

            Comment:
              First line

                indented: Items:
              Last line

            Items:
              merge, edit $/Contoso/Main/a b.cs
              delete $/Contoso/Main/old.cs;X11

            Check-in Notes:
              Code Reviewer:
                $/not an item

            """));

        Assert.Equal((12, "John Smith", "Friday, November 27, 2026 11:40:05 AM"), (read.Number, read.User, read.Date));
        Assert.Equal("First line\n\n  indented: Items:\nLast line", read.Comment);
        Assert.Equal([new("merge, edit", "$/Contoso/Main/a b.cs"), new("delete", "$/Contoso/Main/old.cs")], read.Changes);
    }

    private Task SelectAsync(string view, string rows) =>
        _context.Window.RaiseViewEventAsync(view, new ViewEvent(HistoryWindow.ChangesetsTable, "select", rows), Ct);

    private async Task<(string Program, string View)> HistoryAsync()
    {
        var program = File(Path.Combine("App", "Program.cs"));
        _tf.Answer = r => r.Arguments switch
        {
            ["history", ..] when r.Arguments.Contains("-recursive") => FakeTf.Ok(Recorded.Read("history-folder-detailed-exe.txt")),
            ["history", ..] => FakeTf.Ok(Recorded.Read("history-detailed-exe.txt")),
            ["changeset", ..] => FakeTf.Ok(Recorded.Read("changeset-exe.txt")),
            ["print", ..] => FakeTf.Ok("text " + r.Arguments.Single(a => a.StartsWith("-version:", StringComparison.Ordinal))["-version:".Length..]),
            _ => Answer(r),
        };
        _context.Commands.OnShellCommand("workbench.openDiff", a =>
        {
            _diffs.Add(string.Join('|', a.Skip(1).Select(e => e.GetString())));
            return null;
        });
        await StartAsync();
        Assert.Equal(program, await _context.Commands.ExecuteAsync<string>("tfvc.history", program));
        return (program, HistoryWindow.ViewIdPrefix + program);
    }
}
