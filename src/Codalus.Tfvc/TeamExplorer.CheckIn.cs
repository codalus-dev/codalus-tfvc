using Codalus.Plugins;
using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc;

/// <summary>
/// Pending Changes after tf stopped a check-in: Policy Warnings with a reason to override them, and the Check-in Notes that
/// need a value. tf checks both when it checks in, not before.
/// </summary>
internal sealed partial class TeamExplorer
{
    /// <summary>The check-in notes' boxes: <c>note:Code Reviewer</c>.</summary>
    private const string NotePrefix = "note:";

    private readonly Dictionary<string, string> _notes = new(StringComparer.Ordinal);
    private string _overrideReason = string.Empty;
    private (string Workspace, TfStoppedCheckIn Why)? _stopped;

    /// <summary>What the user still has to write before tf is asked, or null.</summary>
    private static string? Refuse(TfCheckInDetails details) =>
        details.OverrideReason is { Length: 0 } ? "say why you override the check-in policies."
        : details.Notes?.FirstOrDefault(n => n.Value.Contains(';', StringComparison.Ordinal)).Key is { } name ? $"the check-in note {name} can't have a semicolon: tf ends a note's value there."
        : null;

    private List<ViewNode> StoppedCheckIn(TfvcWorkspace current)
    {
        TfStoppedCheckIn why;
        string reason;
        Dictionary<string, string> notes;
        lock (_lock)
        {
            if (_stopped is not { } stopped || stopped.Workspace != current.Info.Name)
            {
                return [];
            }

            (why, reason, notes) = (stopped.Why, _overrideReason, new Dictionary<string, string>(_notes, StringComparer.Ordinal));
        }

        List<ViewNode> nodes = [];
        if (why.Notes.Count > 0)
        {
            nodes.Add(ViewNode.Heading($"Check-in Notes ({why.Notes.Count})"));
            nodes.Add(ViewNode.Label("The check-in was stopped: these need a value. Fill them in, then check in again.", "error"));
            foreach (var name in why.Notes)
            {
                nodes.Add(ViewNode.Label(name));
                nodes.Add(ViewNode.TextBox(NotePrefix + name, notes.GetValueOrDefault(name), name));
            }
        }

        if (why.Policies.Count > 0)
        {
            nodes.Add(ViewNode.Heading($"Policy Warnings ({why.Policies.Count})"));
            nodes.Add(ViewNode.Label("The check-in was stopped by the team project's check-in policies:", "muted"));
            nodes.AddRange(why.Policies.Select(p => ViewNode.Label(p, "error")));
            if (why.Policies.Any(p => p.Contains("work item", StringComparison.OrdinalIgnoreCase)))
            {
                nodes.Add(ViewNode.Label("tf can't associate work items itself, so this policy always stops it. Name them in Related Work Items, and override the policy: the server links them after the check-in.", "muted"));
            }

            nodes.Add(ViewNode.TextBox("overrideReason:" + Generation, reason, "Reason to override the policies"));
            nodes.Add(ViewNode.Row(ViewNode.Button("overrideCheckIn", "Override and Check In") with { Disabled = current.IncludedChanges.Count == 0 }));
        }

        return nodes;
    }
}
