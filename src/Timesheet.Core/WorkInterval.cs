namespace Timesheet.Core;

public enum IntervalProblem
{
    None,
    StartMissing,
    EndMissing,
    StartAmbiguous,
    EndAmbiguous,
    NotPositive,
    TooLong,
}

/// <summary>
/// Working time from one instant to another, the end not included. A running timer has no end yet. The duration is the
/// time that really passed, so a night over a clock change is an hour shorter or longer than the clock shows.
/// </summary>
public readonly record struct WorkInterval(DateTime StartUtc, DateTime? EndUtc)
{
    /// <summary>One entry covers at most a day; longer work is split by day.</summary>
    public const int MaxMinutes = 24 * 60;

    public int Minutes => EndUtc is { } end ? (int)(end - StartUtc).TotalMinutes : 0;

    /// <summary>Whether the two share time. Entries that only touch do not; a running timer goes on without an end.</summary>
    public bool Overlaps(WorkInterval other) =>
        StartUtc < (other.EndUtc ?? DateTime.MaxValue) && other.StartUtc < (EndUtc ?? DateTime.MaxValue);

    /// <summary>Whole minutes: a timer that stops and one that starts within the same minute touch and never overlap.</summary>
    public static DateTime FloorToMinute(DateTime utc) => new(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMinute), utc.Kind);

    /// <summary>
    /// The interval of a work date and two clock times. An end that is not after the start on the clock is on the next
    /// day: 22:00–06:00 is a night's work. Equal times are refused, not read as 24 hours.
    /// </summary>
    public static IntervalProblem TryCreate(
        ZoneClock clock, DateOnly date, TimeOnly start, TimeOnly end, Occurrence? startOccurrence, Occurrence? endOccurrence, out WorkInterval interval)
    {
        ArgumentNullException.ThrowIfNull(clock);
        interval = default;
        var from = clock.Resolve(date.ToDateTime(start), startOccurrence);
        if (from.Status != LocalTimeStatus.Ok)
        {
            return from.Status == LocalTimeStatus.Missing ? IntervalProblem.StartMissing : IntervalProblem.StartAmbiguous;
        }
        // On the night the clocks go back, 03:50 (first) to 03:10 (second) is 20 minutes on the same date.
        var sameDate = end > start || (endOccurrence == Occurrence.Second && clock.Zone.IsAmbiguousTime(date.ToDateTime(end)));
        var to = clock.Resolve((sameDate ? date : date.AddDays(1)).ToDateTime(end), endOccurrence);
        if (to.Status != LocalTimeStatus.Ok)
        {
            return to.Status == LocalTimeStatus.Missing ? IntervalProblem.EndMissing : IntervalProblem.EndAmbiguous;
        }
        if (to.Utc <= from.Utc || (start == end && !sameDate))
        {
            return IntervalProblem.NotPositive;
        }
        var result = new WorkInterval(from.Utc!.Value, to.Utc);
        if (result.Minutes > MaxMinutes)
        {
            return IntervalProblem.TooLong;
        }
        interval = result;
        return IntervalProblem.None;
    }
}
