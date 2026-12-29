namespace Codalus.Tfvc.Tests;

/// <summary>The work items a comment names, read and written in it.</summary>
public sealed class WorkItemReferencesTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("Fix #12 and #34, then #12 again", "12, 34")]
    [InlineData("#7", "7")]
    [InlineData("(#7) [#8]: #9.", "7, 8, 9")]
    [InlineData("C#12, &#34;, page#5, a/b/#6, ##7, #8th, #0, #1234567890", "")]
    public void Reads_the_numbers_a_comment_names(string comment, string expected) =>
        Assert.Equal(expected, WorkItemReferences.Format(WorkItemReferences.Of(comment)));

    [Theory]
    [InlineData("12", "12")]
    [InlineData("#12, 34;#56 12", "12, 34, 56")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    [InlineData("12, login", null)]
    [InlineData("-3", null)]
    [InlineData("0", null)]
    [InlineData("99999999999", null)]
    public void Reads_what_is_typed(string? text, string? expected) =>
        Assert.Equal(expected, WorkItemReferences.Parse(text) is { } numbers ? WorkItemReferences.Format(numbers) : null);

    [Theory]
    [InlineData("", "12, 34", "#12, #34")]
    [InlineData("A change", "12", "A change\n#12")]
    [InlineData("A change\n#12", "12, 34", "A change\n#12, #34")]
    [InlineData("Fix #12", "12, 34", "Fix #12, #34")]
    [InlineData("Fix #12 by hand", "", "Fix by hand")]
    [InlineData("A change\n#12, #34", "34", "A change\n#34")]
    [InlineData("A change\n#12, #34", "12", "A change\n#12")]
    [InlineData("A change\n#12", "", "A change")]
    [InlineData("#12 #123", "123", "#123")]
    [InlineData("#12, again #12", "", "again")]
    [InlineData("Kept as it is  ", "", "Kept as it is  ")]
    public void Writes_the_numbers_in_the_comment(string comment, string numbers, string expected) =>
        Assert.Equal(expected, WorkItemReferences.Set(comment, WorkItemReferences.Parse(numbers)!));
}
