using Codalus.Plugins;
using Codalus.Plugins.Testing;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>My Work: suspending the included changes in a shelveset, and resuming them.</summary>
public sealed partial class TfvcPluginTests
{
    private readonly List<(string Name, string Comment)> _onServer = [];

    /// <summary>A server that keeps shelvesets: listed as tf does, a comment cut to its first line.</summary>
    private ProcessResult Shelvesets(ProcessRequest r)
    {
        switch (r.Arguments)
        {
            case ["shelvesets", ..]:
                return _onServer.Count == 0
                    ? FakeTf.Failed(1, "No shelvesets found matching *;jane.")
                    : FakeTf.Ok($"{"Shelveset",-40} {"Owner",-10} Comment\n{new string('-', 40)} {new string('-', 10)} {new string('-', 30)}\n"
                        + string.Concat(_onServer.Select(s => $"{s.Name,-40} {"Jane Doe",-10} {s.Comment.Split('\n')[0]}\n")));
            case ["shelve", "-delete", ..]:
                _onServer.RemoveAll(s => s.Name + ";Jane Doe" == r.Arguments[^1]);
                return FakeTf.Ok();
            case ["shelve", "-noprompt", "-move", ..]:
                var name = r.Arguments.Skip(3).First(a => !a.StartsWith('-'));
                var comment = r.Arguments.FirstOrDefault(a => a.StartsWith("-comment:@", StringComparison.Ordinal)) is { } file ? System.IO.File.ReadAllText(file["-comment:@".Length..]) : string.Empty;
                _onServer.Add((name, comment));
                var named = Pending.Where(p => r.Arguments.Contains(p.Path)).ToList();
                Pending.RemoveAll(p => named.Count == 0 || named.Contains(p));
                return FakeTf.Ok($"Shelveset {name} created.");
            case ["unshelve", ..]:
                Pending.Add((Path.Combine(Root, "back.txt"), "edit"));
                return FakeTf.Ok();
            default:
                return Answer(r);
        }
    }

    [Fact]
    public async Task Suspend_shelves_the_included_changes_and_resume_brings_them_back_and_deletes_the_shelveset()
    {
        var kept = File("kept.txt");
        Pending.AddRange([(File("a.txt"), "edit"), (kept, "edit")]);
        _tf.Answer = Shelvesets;
        await StartAsync();
        await _context.Commands.ExecuteAsync<string>("tfvc.exclude", View, TeamExplorer.IncludedTable, new[] { kept });
        const string Comment = "Fix the total: VAT/tax\n\nHalf done, #12";
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent("comment:0", "change", Comment), Ct);

        await _context.Commands.ExecuteAsync<object>("tfvc.myWork");
        Assert.Contains("No suspended work.", Texts(), StringComparison.Ordinal);
        Assert.Contains("The excluded change stays.", Texts(), StringComparison.Ordinal);
        await _context.Window.ClickAsync(View, "suspend");

        // Named by the comment's first line, without what a shelveset's name can't have; the excluded change stays.
        Assert.Equal([("Suspended - Fix the total VAT tax", Comment)], _onServer);
        Assert.Equal([kept], Pending.Select(p => p.Path));
        var row = Assert.Single(Table(TeamExplorer.SuspendedTable).Children!);
        Assert.Equal("Fix the total VAT tax", row.Text);

        // Resume: the changes and the whole comment, which tf's list cuts to a line; the shelveset goes.
        await _context.Window.ClickAsync(View, "resume");
        Assert.Equal(["unshelve", "-noprompt", "Suspended - Fix the total VAT tax;Jane Doe"], _tf.Last("unshelve").Arguments);
        Assert.Empty(_onServer);
        Assert.Equal(Comment, _context.Window.FindElement(View, "comment:1")!.Value);
        Assert.Contains(_context.Window.Notifications, n => n.Message == "TFVC: Resumed Fix the total VAT tax.");
    }

    [Fact]
    public async Task Resuming_over_work_in_progress_asks_and_a_failure_or_a_conflict_keeps_the_shelveset()
    {
        Pending.Add((File("a.txt"), "edit"));
        _onServer.Add(("Suspended - Login", "Login"));
        _onServer.Add(("Not My Work's", "x"));
        var fail = true;
        _tf.Answer = r => r.Arguments[0] == "unshelve" && fail ? FakeTf.Failed(100, "TF14061: The workspace is locked.") : Shelvesets(r);
        await StartAsync();
        await _context.Commands.ExecuteAsync<object>("tfvc.myWork");
        Assert.Equal(["Login"], Table(TeamExplorer.SuspendedTable).Children!.Select(c => c.Text));

        // Cancel: nothing runs.
        MessageOptions? asked = null;
        string? answer = null;
        _context.Window.MessageResponder = m => { asked = m; return answer; };
        await _context.Window.ClickAsync(View, "resume");
        Assert.Contains("work in progress", asked!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("unshelve", _tf.Commands);

        // tf fails: said, and the shelveset stays.
        answer = "Resume Beside It";
        await _context.Window.ClickAsync(View, "resume");
        Assert.Contains("Suspended - Login", _onServer.Select(s => s.Name));
        Assert.Contains(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Error);

        // Suspended first, under its own name; then resumed.
        fail = false;
        answer = "Suspend It First";
        await _context.Commands.ExecuteAsync<object>("tfvc.myWork");
        await _context.Commands.ExecuteAsync<object>("tfvc.resume", View, TeamExplorer.SuspendedTable, new[] { "Suspended - Login;Jane Doe" });
        Assert.Equal(["Not My Work's", "Suspended - 1 change"], _onServer.Select(s => s.Name));

        // A conflict left: the shelveset stays.
        Pending.Clear();
        await _context.Commands.ExecuteAsync<object>("tfvc.refresh");
        _tf.Answer = r => r.Arguments switch
        {
            ["unshelve", ..] => FakeTf.Failed(1, "a.txt: conflict"),
            ["resolve", ..] when r.Arguments.Contains("-preview") => new ProcessResult(1, string.Empty, $"{Path.Combine(Root, "a.txt")}: The item content has changed\n"),
            _ => Shelvesets(r),
        };
        await _context.Commands.ExecuteAsync<object>("tfvc.myWork");
        await _context.Window.ClickAsync(View, "resume");
        Assert.Contains("Suspended - 1 change", _onServer.Select(s => s.Name));
        Assert.Contains(_context.Window.Notifications, n => n.Message.Contains("Its shelveset stays", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Login", "Suspended - Login (2)")]
    [InlineData(" a/b:c*?;\"<>|\\ ", "Suspended - a b c")]
    [InlineData("///", "Suspended - Work")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123456789", "Suspended - 0123456789012345678901234567890123456789012345678901")]
    public void Suspended_work_gets_a_name_a_shelveset_can_have(string description, string expected)
    {
        var name = SuspendedWork.Name(description, ["suspended - login"]);
        Assert.Equal(expected, name);
        Assert.True(name.Length <= SuspendedWork.MaxName);
    }
}
