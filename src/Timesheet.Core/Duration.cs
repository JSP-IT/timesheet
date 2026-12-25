using System.Globalization;
using System.Text.RegularExpressions;

namespace Timesheet.Core;

/// <summary>Durations as people write them. They are kept as whole minutes, so sums are exact.</summary>
public static partial class Duration
{
    /// <summary>
    /// Reads "7:30", "7,5", "7.5", "7 h 30 min", "7h", "7 t 30 min" or "45 min". A plain number is hours. A decimal that is
    /// not a whole number of minutes is rounded to the nearest minute, halves up.
    /// </summary>
    public static bool TryParse(string? text, out int minutes)
    {
        minutes = 0;
        var value = (text ?? "").Trim().ToLowerInvariant();
        if (Clock().Match(value) is { Success: true } clock)
        {
            minutes = (Number(clock.Groups[1]) * 60) + Number(clock.Groups[2]);
            return true;
        }
        if (Decimal().Match(value) is { Success: true } hours)
        {
            var number = decimal.Parse(hours.Groups[1].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            minutes = (int)Math.Round(number * 60, MidpointRounding.AwayFromZero);
            return true;
        }
        if (value.Length > 0 && Units().Match(value) is { Success: true } units)
        {
            minutes = (Number(units.Groups[1]) * 60) + Number(units.Groups[2]);
            return true;
        }
        return false;
    }

    /// <summary>Hours and minutes, such as "7:30" and "162:05".</summary>
    public static string Format(int minutes)
    {
        var absolute = Math.Abs((long)minutes);
        return string.Create(CultureInfo.InvariantCulture, $"{(minutes < 0 ? "-" : "")}{absolute / 60}:{absolute % 60:00}");
    }

    /// <summary>Hours with two decimals for payroll and invoicing, such as 7.50. For showing only: sums are made of minutes.</summary>
    public static decimal Hours(int minutes) => Math.Round(minutes / 60m, 2, MidpointRounding.AwayFromZero);

    private static int Number(Group group) => group.Success ? int.Parse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture) : 0;

    [GeneratedRegex(@"^([0-9]{1,3}):([0-5][0-9])$")]
    private static partial Regex Clock();

    [GeneratedRegex(@"^([0-9]{1,3}(?:[.,][0-9]{1,4})?)\s*[ht]?$")]
    private static partial Regex Decimal();

    [GeneratedRegex(@"^(?:([0-9]{1,3})\s*[ht])?\s*(?:([0-9]{1,4})\s*(?:min|m))?$")]
    private static partial Regex Units();
}
