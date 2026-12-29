using Codalus.Plugins;
using Codalus.Plugins.Testing;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>A check-in stopped by check-in policies or notes: said on the page, and made with a reason or the notes.</summary>
public sealed partial class TfvcPluginTests
{
    [Fact]
    public async Task Failed_policies_and_notes_show_on_the_page_and_a_reason_overrides_them()
    {
        Pending.Add((File("a.txt"), "edit"));
        Dictionary<string, string> sent = [];
        _tf.Answer = r =>
        {
            if (r.Arguments[0] != "checkin")
            {
                return Answer(r);
            }

            sent = r.Arguments.Where(a => a.Contains(":@", StringComparison.Ordinal)).ToDictionary(a => a[1..a.IndexOf(':')], a => System.IO.File.ReadAllText(a[(a.IndexOf('@') + 1)..]));
            // Overridden, tf checks in and still ends with an error.
            return sent.ContainsKey("override")
                ? new ProcessResult(1, "Checking in edit: a.txt\n\nThe policies have been overridden.\nChangeset #12 checked in.\n", "TF10139: The following check-in policies have not been satisfied:\n\tYou must associate this check-in with one or more work items.\n")
                : FakeTf.Failed(100, Recorded.Read("checkin-policies-exe.txt"));
        };
        await StartAsync();
        Assert.Null(_context.Window.FindElement(View, "overrideCheckIn"));

        await _context.Window.RaiseViewEventAsync(View, new ViewEvent("comment:0", "submit", "Fix, #12"), Ct);

        Assert.Contains("You must associate this check-in with one or more work items.", Texts(), StringComparison.Ordinal);
        Assert.Contains("Policy Warnings (2)", Texts(), StringComparison.Ordinal);
        Assert.Contains("tf can't associate work items itself", Texts(), StringComparison.Ordinal);
        Assert.NotNull(_context.Window.FindElement(View, "note:Code Reviewer"));
        Assert.DoesNotContain(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Error);

        // No reason: tf isn't asked.
        await _context.Window.ClickAsync(View, "overrideCheckIn");
        Assert.Contains(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Warning && n.Message.Contains("say why", StringComparison.Ordinal));
        Assert.Single(_tf.Commands, c => c == "checkin");

        // A note tf would cut short: refused too.
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent("overrideReason:0", "change", "Agreed with the team"), Ct);
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent("note:Code Reviewer", "change", "Jane; Sam"), Ct);
        await _context.Window.ClickAsync(View, "overrideCheckIn");
        Assert.Single(_tf.Commands, c => c == "checkin");

        await _context.Window.RaiseViewEventAsync(View, new ViewEvent("note:Code Reviewer", "change", "Jane"), Ct);
        await _context.Window.ClickAsync(View, "overrideCheckIn");
        Assert.Equal(new Dictionary<string, string> { ["comment"] = "Fix, #12", ["override"] = "Agreed with the team", ["notes"] = "Code Reviewer=Jane" }, sent);
        Assert.Contains(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Info && n.Message.Contains("Changeset #12 checked in", StringComparison.Ordinal));
        Assert.Null(_context.Window.FindElement(View, "overrideCheckIn"));
        Assert.Equal(string.Empty, _context.Window.FindElement(View, "comment:1")!.Value);
    }

    [Fact]
    public void Other_failures_arent_policies() =>
        Assert.Null(TfStoppedCheckIn.Parse("TF10141: No files checked in: resolve the conflicts and try again."));
}
