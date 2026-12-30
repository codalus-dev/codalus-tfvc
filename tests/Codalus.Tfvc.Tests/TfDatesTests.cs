using Codalus.Tfvc.Tf;

namespace Codalus.Tfvc.Tests;

/// <summary>tf.exe's dates: English text around the user's own Windows date format.</summary>
public sealed class TfDatesTests
{
    /// <summary>What Windows says of Greek: the names, then their genitives, which long dates use.</summary>
    private static readonly TfDates s_greek = new(
        [
            "Ιανουάριος", "Φεβρουάριος", "Μάρτιος", "Απρίλιος", "Μάιος", "Ιούνιος", "Ιούλιος", "Αύγουστος", "Σεπτέμβριος", "Οκτώβριος", "Νοέμβριος", "Δεκέμβριος",
            "Ιανουαρίου", "Φεβρουαρίου", "Μαρτίου", "Απριλίου", "Μαΐου", "Ιουνίου", "Ιουλίου", "Αυγούστου", "Σεπτεμβρίου", "Οκτωβρίου", "Νοεμβρίου", "Δεκεμβρίου",
        ],
        "πμ", "μμ", "d/M/yyyy", "h:mm:ss tt");

    [Theory]
    [InlineData("Δευτέρα, 7 Δεκεμβρίου 2026 4:55:57 μμ", "7/12/2026 4:55:57 μμ")]
    [InlineData("Τετάρτη, 30 Δεκεμβρίου 2026 1:48:05 πμ", "30/12/2026 1:48:05 πμ")]
    [InlineData("Τετάρτη, 30 Δεκεμβρίου 2026 12:48:05 π.μ.", "30/12/2026 12:48:05 πμ")]
    [InlineData("Παρασκευή, 1 Μαΐου 2026 12:05:00 μ.μ.", "1/5/2026 12:05:00 μμ")]
    [InlineData("Friday, November 27, 2026 11:40:05 PM", "27/11/2026 11:40:05 μμ")] // Team Explorer Everywhere, or English formats
    [InlineData("2026年12月7日 16:55:57", "7/12/2026 4:55:57 μμ")]
    [InlineData("7/12/2026", "7/12/2026")]
    [InlineData("7/12/2026 4:55:57 μμ", "7/12/2026 4:55:57 μμ")] // short already: which one is the month isn't told
    [InlineData("2026-11-27 (build server time)", "2026-11-27 (build server time)")]
    [InlineData("31 Φεβρουαρίου 2026 1:00:00 πμ", "31 Φεβρουαρίου 2026 1:00:00 πμ")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void A_long_date_shows_short_in_the_users_format_and_anything_else_as_it_is(string? written, string shown) =>
        Assert.Equal(shown, s_greek.Short(written));

    [Fact]
    public void On_windows_the_users_own_format_is_known_in_the_ides_plugin_host()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows' locale is asked.");
        Assert.NotSame(TfDates.Invariant, TfDates.Current);
        Assert.Contains("2026", TfDates.Current.Short("Friday, November 27, 2026 11:40:05 PM"), StringComparison.Ordinal);
    }

    [Fact]
    public void On_windows_output_is_read_in_the_ansi_code_page_and_elsewhere_in_utf8()
    {
        // The tests' culture says it too; the IDE's plugin host, which is globalization-invariant, would say 1252 for all.
        Assert.Equal(OperatingSystem.IsWindows() ? System.Globalization.CultureInfo.InstalledUICulture.TextInfo.ANSICodePage : 65001, TfTool.OutputEncoding.CodePage);
    }
}
