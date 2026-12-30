using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace Codalus.Tfvc.Tf;

/// <summary>
/// Dates as tf.exe writes them: English text (<c>VSLANG=1033</c>), but the user's Windows format for dates
/// ("Δευτέρα, 7 Δεκεμβρίου 2026 4:55:57 μμ"). They're shown as the classic IDE shows them, short, in the same format
/// ("7/12/2026 4:55:57 μμ"). The IDE runs plugins in globalization-invariant mode, where .NET knows no culture's month
/// names or patterns, so they are asked of Windows.
/// </summary>
/// <param name="months">The names of the twelve months, and then any other forms of them (the genitive's), in the same order.</param>
/// <param name="am">The user's designator of the hours before noon.</param>
/// <param name="pm">The one of the hours after it.</param>
/// <param name="shortDate">The user's short date pattern.</param>
/// <param name="time">The user's time pattern.</param>
internal sealed partial class TfDates(IReadOnlyList<string> months, string am, string pm, string shortDate, string time)
{
    /// <summary>The invariant culture's: English names, and dates no one mistakes.</summary>
    public static TfDates Invariant { get; } = new(CultureInfo.InvariantCulture.DateTimeFormat.MonthNames[..12], "AM", "PM", "yyyy-MM-dd", "HH:mm:ss");

    /// <summary>The user's.</summary>
    public static TfDates Current { get; } = OperatingSystem.IsWindows() ? FromWindows() : Invariant;

    private readonly DateTimeFormatInfo _format = new() { AMDesignator = am, PMDesignator = pm };

    /// <summary>tf's date and time as the user's short ones; tf's text when it isn't a date (or already is a short one).</summary>
    public string Short(string? text) =>
        text is null ? string.Empty
        : Parse(text) is { } date ? date.ToString($"{shortDate} {time}", _format)
        : text.Trim();

    /// <summary>A long date with its time. Null when its month can't be told: a short date's day and month could be either way round.</summary>
    public DateTime? Parse(string text)
    {
        if (Time().Match(text) is not { Success: true } clock)
        {
            return null;
        }

        var rest = text.Remove(clock.Index, clock.Length).Insert(clock.Index, " ");
        var numbers = Number().Matches(rest).Select(m => (m.Index, Value: int.Parse(m.Value, CultureInfo.InvariantCulture), m.Length)).ToList();
        if (numbers.Where(n => n.Length == 4).ToList() is not [var year])
        {
            return null;
        }

        numbers.Remove(year);
        int? month = null, day = null;
        if (numbers is [var only])
        {
            (month, day) = (MonthOf(rest), only.Value);
        }
        else if (numbers is [var first, var second] && first.Index > year.Index)
        {
            (month, day) = (first.Value, second.Value); // the year first ("2026年12月7日"): the month is next in every format
        }

        var hour = int.Parse(clock.Groups["h"].Value, CultureInfo.InvariantCulture);
        var word = Letters(rest);
        if (hour < 12 && (Has(word, pm) || Has(word, "PM")))
        {
            hour += 12;
        }
        else if (hour == 12 && (Has(word, am) || Has(word, "AM")) && !Has(word, pm))
        {
            hour = 0;
        }

        try
        {
            return month is null ? null : new DateTime(
                year.Value, month.Value, day!.Value, hour,
                int.Parse(clock.Groups["m"].Value, CultureInfo.InvariantCulture),
                clock.Groups["s"].Success ? int.Parse(clock.Groups["s"].Value, CultureInfo.InvariantCulture) : 0,
                DateTimeKind.Unspecified);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>The month a text names, by the longest name in it (a month's name can start another's).</summary>
    private int? MonthOf(string text) =>
        months.Concat(CultureInfo.InvariantCulture.DateTimeFormat.MonthNames[..12])
            .Select((name, i) => (Name: name, Month: (i % 12) + 1))
            .Where(m => m.Name.Length > 0 && text.Contains(m.Name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(m => m.Name.Length)
            .Select(m => (int?)m.Month)
            .FirstOrDefault();

    /// <summary>A text's words between spaces, without their dots: designators come as "μμ" and "μ.μ.".</summary>
    private static string Letters(string text) => " " + Spaces().Replace(text.Replace(".", string.Empty, StringComparison.Ordinal), " ").Trim() + " ";

    private static bool Has(string words, string designator) =>
        designator.Length > 0 && words.Contains(Letters(designator), StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("windows")]
    private static TfDates FromWindows()
    {
        // LOCALE_SMONTHNAME1.., LOCALE_S1159, LOCALE_S2359, LOCALE_SSHORTDATE and LOCALE_STIMEFORMAT of the user's locale.
        const uint Month = 0x38, Genitive = 0x10000000, Morning = 0x28, Afternoon = 0x29, ShortDate = 0x1F, TimeFormat = 0x1003;
        var names = Enumerable.Range(0, 24).Select(i => Ask(Month + (uint)(i % 12) + (i < 12 ? 0 : Genitive))).ToList();
        return Ask(ShortDate) is { Length: > 0 } date && Ask(TimeFormat) is { Length: > 0 } time
            ? new TfDates(names, Ask(Morning), Ask(Afternoon), date, time)
            : Invariant;
    }

    [SupportedOSPlatform("windows")]
    private static string Ask(uint type)
    {
        var text = new char[128];
        var length = GetLocaleInfoEx(null, type, text, text.Length);
        return length > 1 ? new string(text, 0, length - 1) : string.Empty;
    }

    [SupportedOSPlatform("windows")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetLocaleInfoEx(string? locale, uint type, [Out] char[] data, int length);

    [GeneratedRegex(@"(?<!\d)(?<h>\d{1,2})[:.](?<m>\d{2})([:.](?<s>\d{2}))?(?![\d.]\d)")]
    private static partial Regex Time();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Number();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
