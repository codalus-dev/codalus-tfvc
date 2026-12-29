using Codalus.Plugins;
using Codalus.Plugins.Testing;

namespace Codalus.Tfvc.Tests;

/// <summary>Pending Changes' Related Work Items: the numbers in the comment, as tf can't associate one.</summary>
public sealed partial class TfvcPluginTests
{
    [Fact]
    public async Task Related_work_items_are_the_numbers_in_the_comment()
    {
        Pending.Add((File("a.txt"), "edit"));
        await StartAsync();
        Assert.Contains("Related Work Items (0)", Texts(), StringComparison.Ordinal);

        // Typed in the comment: listed, with a link to each on the web portal.
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent("comment:0", "change", "Fix the total, #12"), Ct);
        Assert.Contains("Related Work Items (1)", Texts(), StringComparison.Ordinal);
        Assert.Equal("12", _context.Window.FindElement(View, "relatedWorkItems")!.Value);
        string? opened = null;
        _context.Commands.OnShellCommand("workbench.openExternal", args => opened = args[0].GetString());
        await _context.Window.ClickAsync(View, "workItem:12");
        Assert.Equal("https://dev.azure.com/contoso/Contoso/_workitems/edit/12", opened);

        // Typed in the box: in the comment.
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent("relatedWorkItems", "change", "12, 34"), Ct);
        Assert.Equal("Fix the total, #12, #34", _context.Window.FindElement(View, "comment:0")!.Value);

        // Something else is refused in words, and the comment stays.
        await _context.Window.RaiseViewEventAsync(View, new ViewEvent("relatedWorkItems", "change", "the login bug"), Ct);
        Assert.Contains(_context.Window.Notifications, n => n.Severity == NotificationSeverity.Warning && n.Message.Contains("takes numbers", StringComparison.Ordinal));
        Assert.Equal("Fix the total, #12, #34", _context.Window.FindElement(View, "comment:0")!.Value);
    }
}
