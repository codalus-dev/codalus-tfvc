using System.Text.RegularExpressions;

namespace Codalus.Tfvc.Tf;

/// <summary>What goes with a check-in besides its files.</summary>
/// <param name="Comment">The comment; the work items it names (<c>#123</c>) are linked by the server.</param>
/// <param name="OverrideReason">Why failed check-in policies are overridden (<c>-override</c>); null: they stop the check-in.</param>
/// <param name="Notes">The check-in notes' values by name (<c>-notes</c>).</param>
internal sealed record TfCheckInDetails(string Comment, string? OverrideReason = null, IReadOnlyDictionary<string, string>? Notes = null);

/// <summary>Why tf stopped a check-in the user can still make: failed policies (to override) and required notes (to fill in).</summary>
/// <param name="Policies">What each failed policy says.</param>
/// <param name="Notes">The names of the required check-in notes that have no value.</param>
internal sealed partial record TfStoppedCheckIn(IReadOnlyList<string> Policies, IReadOnlyList<string> Notes)
{
    /// <summary>The changeset tf says it made. With a policy overridden it does so and still reports the failed policy as an error.</summary>
    public static string? CheckedIn(string text) => Changeset().Match(text) is { Success: true } match ? match.Value.Trim() : null;

    /// <summary>
    /// tf.exe's two messages, each over its lines: <c>TF10139</c>, the policies that aren't satisfied, and <c>TF10117</c>, the
    /// check-in notes (<c>Name: A value must be specified…</c>). Null when tf wrote neither: another failure.
    /// </summary>
    public static TfStoppedCheckIn? Parse(string text)
    {
        List<string> policies = [], notes = [];
        List<string>? section = null;
        foreach (var line in text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            if (line.Contains("TF10139", StringComparison.Ordinal))
            {
                section = policies;
            }
            else if (line.Contains("TF10117", StringComparison.Ordinal))
            {
                section = notes;
            }
            else if (section is not null && (Code().IsMatch(line) || End().IsMatch(line)))
            {
                section = null;
            }
            else if (section is not null)
            {
                var item = section == notes && line.IndexOf(':', StringComparison.Ordinal) is > 0 and var colon ? line[..colon].Trim() : line;
                if (!section.Contains(item, StringComparer.Ordinal))
                {
                    section.Add(item);
                }
            }
        }

        return policies.Count + notes.Count > 0 ? new TfStoppedCheckIn(policies, notes) : null;
    }

    [GeneratedRegex(@"^.*Changeset #\d+ checked in.*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex Changeset();

    [GeneratedRegex(@"^TF\d+:")]
    private static partial Regex Code();

    [GeneratedRegex("^(The policies have been overridden|No files checked in|Checking in)", RegexOptions.IgnoreCase)]
    private static partial Regex End();
}
