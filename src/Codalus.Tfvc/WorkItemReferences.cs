using System.Globalization;
using System.Text.RegularExpressions;

namespace Codalus.Tfvc;

/// <summary>
/// The work items a check-in comment names (<c>#123</c>): the server links the changeset to them, as tf has no option to
/// associate one. The comment is the only place they're kept, so Related Work Items reads and writes them there.
/// </summary>
internal static partial class WorkItemReferences
{
    /// <summary>The numbers <paramref name="comment"/> names, each once, in its order.</summary>
    public static IReadOnlyList<int> Of(string comment) =>
        [.. Reference().Matches(comment).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Where(n => n > 0).Distinct()];

    /// <summary>The numbers as the box shows them: <c>123, 456</c>.</summary>
    public static string Format(IEnumerable<int> numbers) => string.Join(", ", numbers.Select(n => n.ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// The numbers typed in the box, with or without <c>#</c>, between commas, semicolons or spaces; null when something else
    /// is there.
    /// </summary>
    public static IReadOnlyList<int>? Parse(string? text)
    {
        var numbers = new List<int>();
        foreach (var word in (text ?? string.Empty).Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(word.StartsWith('#') ? word[1..] : word, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number == 0)
            {
                return null;
            }

            numbers.Add(number);
        }

        return [.. numbers.Distinct()];
    }

    /// <summary>
    /// <paramref name="comment"/> with exactly <paramref name="numbers"/> named: the ones it doesn't name yet go at its end,
    /// the others it names are taken out, and the rest of its text stays.
    /// </summary>
    public static string Set(string comment, IReadOnlyList<int> numbers)
    {
        var named = Of(comment);
        foreach (var gone in named.Except(numbers))
        {
            var reference = Regex.Escape("#" + gone.ToString(CultureInfo.InvariantCulture));
            // "#1, #2" without 1 is "#2"; "Fix #1 and" without it "Fix and".
            comment = Regex.Replace(comment, $@"(?<![\w&/#]){reference}\b(?:,[ \t]*|(?=[ \t]*,))", string.Empty);
            comment = Regex.Replace(comment, $@"(?:,?[ \t]+)?(?<![\w&/#]){reference}\b", string.Empty);
        }

        if (named.Except(numbers).Any())
        {
            comment = comment.Trim();
        }

        var added = numbers.Except(named).Select(n => "#" + n.ToString(CultureInfo.InvariantCulture)).ToList();
        if (added.Count == 0)
        {
            return comment;
        }

        // After numbers that already end the comment, on their line; else on a line of their own.
        var text = comment.TrimEnd();
        var separator = text.Length == 0 ? string.Empty : EndsWithReference().IsMatch(text) ? ", " : "\n";
        return text + separator + string.Join(", ", added);
    }

    // Not part of a word, an HTML entity (&#123;) or an address (/page#123).
    [GeneratedRegex(@"(?<![\w&/#])#(\d{1,9})\b")]
    private static partial Regex Reference();

    [GeneratedRegex(@"(?<![\w&/#])#\d{1,9}$")]
    private static partial Regex EndsWithReference();
}
