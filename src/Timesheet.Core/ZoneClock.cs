namespace Timesheet.Core;

/// <summary>Which of the two occurrences of a repeated local time is meant (when the clocks go back).</summary>
public enum Occurrence
{
    First,
    Second,
}

public enum LocalTimeStatus
{
    /// <summary>The local time is one instant.</summary>
    Ok,

    /// <summary>The local time does not exist: the clocks were moved forward over it.</summary>
    Missing,

    /// <summary>The local time occurs twice, and the caller must say which one is meant.</summary>
    Ambiguous,
}

/// <summary>The instant of a local time, or why it is not known.</summary>
public readonly record struct LocalTimeResult(LocalTimeStatus Status, DateTime? Utc);

/// <summary>
/// Converts between UTC instants, which the database stores, and the wall-clock time of a person's time zone. A time
/// record is evidence of working time, so nothing is guessed: a local time that does not exist is refused, and one that
/// occurs twice must be chosen.
/// </summary>
public sealed class ZoneClock(TimeZoneInfo zone, TimeProvider time)
{
    public TimeZoneInfo Zone { get; } = zone;

    public DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    public DateOnly Today => LocalDate(UtcNow);

    public DateTime ToLocal(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    public DateOnly LocalDate(DateTime utc) => DateOnly.FromDateTime(ToLocal(utc));

    /// <summary>Whether the instant is the second occurrence of its local time.</summary>
    public bool IsSecondOccurrence(DateTime utc)
    {
        var local = ToLocal(utc);
        return Zone.IsAmbiguousTime(local) && Zone.GetUtcOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)) == Zone.GetAmbiguousTimeOffsets(local).Min();
    }

    /// <summary>The instant of a local date and time.</summary>
    public LocalTimeResult Resolve(DateTime local, Occurrence? occurrence = null)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (Zone.IsInvalidTime(local))
        {
            return new(LocalTimeStatus.Missing, null);
        }
        if (!Zone.IsAmbiguousTime(local))
        {
            return new(LocalTimeStatus.Ok, TimeZoneInfo.ConvertTimeToUtc(local, Zone));
        }
        if (occurrence is null)
        {
            return new(LocalTimeStatus.Ambiguous, null);
        }
        // The first occurrence is the one with the larger (daylight-saving) offset.
        var offsets = Zone.GetAmbiguousTimeOffsets(local);
        var offset = occurrence == Occurrence.First ? offsets.Max() : offsets.Min();
        return new(LocalTimeStatus.Ok, DateTime.SpecifyKind(local - offset, DateTimeKind.Utc));
    }

    /// <summary>The first instant of a local date. In a zone whose clocks change at midnight it is not always 00:00.</summary>
    public DateTime StartOfDay(DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        while (Zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }
        return Resolve(local, Occurrence.First).Utc!.Value;
    }

    /// <summary>The length of a local day in minutes: 1440, or 1380 or 1500 when the clocks change by an hour.</summary>
    public int DayMinutes(DateOnly date) => (int)(StartOfDay(date.AddDays(1)) - StartOfDay(date)).TotalMinutes;

    /// <summary>Finds an IANA time zone.</summary>
    public static bool TryFindZone(string? id, out TimeZoneInfo zone)
    {
        if (!string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var found))
        {
            zone = found;
            return true;
        }
        zone = TimeZoneInfo.Utc;
        return false;
    }
}
