using System.Globalization;

namespace Timesheet.Localization;

/// <summary>Date and time formats, for the current language or a given one (emails and reports).</summary>
public static class Formats
{
    private static string Current => Text.CurrentLanguage;

    private static bool Finnish(string language) => Text.Normalize(language) == "fi";

    /// <summary>"7.12.2026" or "7 Dec 2026".</summary>
    public static string Date(DateOnly date) => Date(date, Current);

    public static string Date(DateOnly date, string language) =>
        date.ToString(Finnish(language) ? "d.M.yyyy" : "d MMM yyyy", Text.Culture(language));

    /// <summary>"ma 7.12." or "Mon 7 Dec".</summary>
    public static string ShortDay(DateOnly date) =>
        date.ToString(Finnish(Current) ? "ddd d.M." : "ddd d MMM", Text.Culture(Current));

    /// <summary>"maanantai 7.12.2026" or "Monday 7 December 2026".</summary>
    public static string LongDate(DateOnly date) =>
        date.ToString(Finnish(Current) ? "dddd d.M.yyyy" : "dddd d MMMM yyyy", Text.Culture(Current));

    /// <summary>"09:30" (24-hour clock in both languages).</summary>
    public static string Time(DateTime local) => local.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"7.12.2026 14:30" or "7 Dec 2026 14:30".</summary>
    public static string DateTime(DateTime local) => DateTime(local, Current);

    public static string DateTime(DateTime local, string language) =>
        $"{Date(DateOnly.FromDateTime(local), language)} {Time(local)}";

    /// <summary>
    /// A period such as "7.12.2026 06:00–14:00", or with both dates when it spans midnight: "7.12.2026 22:00 – 8.12.2026 06:00".
    /// </summary>
    public static string Period(DateTime localStart, DateTime localEnd) => Period(localStart, localEnd, Current);

    public static string Period(DateTime localStart, DateTime localEnd, string language) =>
        localStart.Date == localEnd.Date
            ? $"{DateTime(localStart, language)}–{Time(localEnd)}"
            : $"{DateTime(localStart, language)} – {DateTime(localEnd, language)}";

    /// <summary>The UTC offset of a zone at a moment, such as "UTC+02:00".</summary>
    public static string Offset(TimeZoneInfo zone, DateTime utc)
    {
        var offset = zone.GetUtcOffset(utc);
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return $"UTC{sign}{offset.Duration():hh\\:mm}";
    }
}
