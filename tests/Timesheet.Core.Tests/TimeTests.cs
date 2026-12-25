namespace Timesheet.Core.Tests;

public sealed class TimeTests
{
    // In Helsinki the clocks go forward on Sunday 28 March 2027 at 03:00 and back on Sunday 31 October 2027 at 04:00.
    private static readonly DateOnly Spring = new(2027, 3, 28);
    private static readonly DateOnly Autumn = new(2027, 10, 31);

    private static ZoneClock Clock(string zone = "Europe/Helsinki")
    {
        Assert.True(ZoneClock.TryFindZone(zone, out var found));
        return new(found, TimeProvider.System);
    }

    private static IntervalProblem Make(DateOnly date, string start, string end, out WorkInterval interval, Occurrence? first = null, Occurrence? second = null) =>
        WorkInterval.TryCreate(Clock(), date, TimeOnly.Parse(start, null), TimeOnly.Parse(end, null), first, second, out interval);

    [Theory]
    [InlineData("08:00", "16:00", 480)]
    [InlineData("22:00", "06:00", 480)]
    [InlineData("00:00", "23:59", 1439)]
    [InlineData("16:00", "00:00", 480)]
    public void Ordinary_days_and_nights(string start, string end, int minutes)
    {
        Assert.Equal(IntervalProblem.None, Make(new(2027, 2, 10), start, end, out var interval));
        Assert.Equal(minutes, interval.Minutes);
    }

    [Fact]
    public void Equal_times_are_refused() => Assert.Equal(IntervalProblem.NotPositive, Make(new(2027, 2, 10), "08:00", "08:00", out _));

    [Fact]
    public void A_night_over_the_change_to_summer_time_is_seven_hours()
    {
        Assert.Equal(IntervalProblem.None, Make(Spring.AddDays(-1), "22:00", "06:00", out var interval));
        Assert.Equal(7 * 60, interval.Minutes);
    }

    [Fact]
    public void A_night_over_the_change_to_winter_time_is_nine_hours()
    {
        Assert.Equal(IntervalProblem.None, Make(Autumn.AddDays(-1), "22:00", "06:00", out var interval));
        Assert.Equal(9 * 60, interval.Minutes);
    }

    [Fact]
    public void A_time_that_does_not_exist_is_refused()
    {
        Assert.Equal(IntervalProblem.StartMissing, Make(Spring, "03:30", "08:00", out _));
        Assert.Equal(IntervalProblem.EndMissing, Make(Spring, "01:00", "03:30", out _));
        Assert.Equal(IntervalProblem.EndMissing, Make(Spring.AddDays(-1), "22:00", "03:00", out _));
        Assert.Equal(IntervalProblem.None, Make(Spring, "02:00", "04:00", out var interval));
        Assert.Equal(60, interval.Minutes);
    }

    [Fact]
    public void A_time_that_occurs_twice_must_be_chosen()
    {
        Assert.Equal(IntervalProblem.StartAmbiguous, Make(Autumn, "03:30", "08:00", out _));
        Assert.Equal(IntervalProblem.EndAmbiguous, Make(Autumn, "01:00", "03:30", out _));
        Assert.Equal(IntervalProblem.None, Make(Autumn, "03:30", "08:00", out var first, Occurrence.First));
        Assert.Equal(IntervalProblem.None, Make(Autumn, "03:30", "08:00", out var second, Occurrence.Second));
        Assert.Equal(330, first.Minutes);
        Assert.Equal(270, second.Minutes);
    }

    [Fact]
    public void Work_inside_the_repeated_hour()
    {
        Assert.Equal(IntervalProblem.None, Make(Autumn, "03:50", "03:10", out var over, Occurrence.First, Occurrence.Second));
        Assert.Equal(20, over.Minutes);
        Assert.Equal(IntervalProblem.None, Make(Autumn, "03:30", "03:30", out var hour, Occurrence.First, Occurrence.Second));
        Assert.Equal(60, hour.Minutes);
        Assert.Equal(IntervalProblem.NotPositive, Make(Autumn, "03:10", "03:50", out _, Occurrence.Second, Occurrence.First));
        Assert.Equal(IntervalProblem.NotPositive, Make(Autumn, "03:50", "03:10", out _, Occurrence.Second, Occurrence.Second));
    }

    [Fact]
    public void An_entry_is_at_most_a_day_of_real_time()
    {
        // 30 October 05:00 to 31 October 04:30 is 23.5 hours on the clock and 24.5 hours of real time.
        Assert.Equal(IntervalProblem.TooLong, Make(Autumn.AddDays(-1), "05:00", "04:30", out _));
        Assert.Equal(IntervalProblem.None, Make(Autumn.AddDays(-1), "05:00", "04:00", out var interval));
        Assert.Equal(WorkInterval.MaxMinutes, interval.Minutes);
    }

    [Fact]
    public void The_second_occurrence_is_recognised_when_read_back()
    {
        var clock = Clock();
        var local = Autumn.ToDateTime(new TimeOnly(3, 30));
        Assert.False(clock.IsSecondOccurrence(clock.Resolve(local, Occurrence.First).Utc!.Value));
        Assert.True(clock.IsSecondOccurrence(clock.Resolve(local, Occurrence.Second).Utc!.Value));
        Assert.False(clock.IsSecondOccurrence(clock.Resolve(Autumn.ToDateTime(new TimeOnly(12, 0))).Utc!.Value));
    }

    [Fact]
    public void Days_have_their_real_length()
    {
        Assert.Equal(1440, Clock().DayMinutes(new(2027, 2, 10)));
        Assert.Equal(1380, Clock().DayMinutes(Spring));
        Assert.Equal(1500, Clock().DayMinutes(Autumn));
        // Lebanon changes to summer time at midnight, so that day has no 00:00.
        Assert.Equal(1380, Clock("Asia/Beirut").DayMinutes(new(2027, 3, 28)));
        // Lord Howe Island changes by half an hour.
        Assert.Equal(1470, Clock("Australia/Lord_Howe").DayMinutes(new(2027, 4, 4)));
    }

    [Fact]
    public void Entries_that_touch_do_not_overlap_and_a_timer_has_no_end()
    {
        static WorkInterval At(int from, int? to) =>
            new(new DateTime(2027, 2, 10, from, 0, 0, DateTimeKind.Utc), to is { } t ? new DateTime(2027, 2, 10, t, 0, 0, DateTimeKind.Utc) : null);
        Assert.False(At(8, 10).Overlaps(At(10, 12)));
        Assert.False(At(10, 12).Overlaps(At(8, 10)));
        Assert.True(At(8, 11).Overlaps(At(10, 12)));
        Assert.True(At(8, 16).Overlaps(At(10, 12)));
        Assert.True(At(10, 12).Overlaps(At(8, 16)));
        Assert.True(At(9, null).Overlaps(At(15, 16)));
        Assert.False(At(9, null).Overlaps(At(8, 9)));
        Assert.True(At(9, null).Overlaps(At(12, null)));
    }

    [Theory]
    [InlineData(2026, 12, 28, "2026-W53")]
    [InlineData(2027, 1, 3, "2026-W53")]
    [InlineData(2027, 1, 4, "2027-W01")]
    [InlineData(2024, 12, 30, "2025-W01")]
    public void Weeks_around_new_year(int year, int month, int day, string expected)
    {
        var week = IsoWeek.Of(new(year, month, day));
        Assert.Equal(expected, week.ToString());
        Assert.Equal(DayOfWeek.Monday, week.Monday.DayOfWeek);
        Assert.True(week.Contains(new(year, month, day)));
        Assert.True(IsoWeek.TryParse(expected, out var parsed));
        Assert.Equal(week, parsed);
        Assert.Equal(7, week.Days.Count());
    }

    [Theory]
    [InlineData("2027-W53")]
    [InlineData("2027-W00")]
    [InlineData("2027-1")]
    [InlineData("2027-W1 ")]
    [InlineData("")]
    [InlineData(null)]
    public void Weeks_that_do_not_exist(string? text) => Assert.False(IsoWeek.TryParse(text, out _));

    [Theory]
    [InlineData("7:30", 450)]
    [InlineData("0:05", 5)]
    [InlineData("7,5", 450)]
    [InlineData("7.25", 435)]
    [InlineData(" 8 ", 480)]
    [InlineData("8 h", 480)]
    [InlineData("7 t 30 min", 450)]
    [InlineData("7h30m", 450)]
    [InlineData("45 min", 45)]
    [InlineData("0,3333", 20)]
    public void Durations_are_read(string text, int minutes)
    {
        Assert.True(Duration.TryParse(text, out var parsed));
        Assert.Equal(minutes, parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("7:60")]
    [InlineData("-1")]
    [InlineData("1:2:3")]
    [InlineData("eight")]
    [InlineData("1000")]
    public void Other_text_is_not_a_duration(string? text) => Assert.False(Duration.TryParse(text, out _));

    [Fact]
    public void Durations_are_shown()
    {
        Assert.Equal("7:05", Duration.Format(425));
        Assert.Equal("162:00", Duration.Format(9720));
        Assert.Equal("-0:30", Duration.Format(-30));
        Assert.Equal(7.33m, Duration.Hours(440));
        Assert.Equal(0.08m, Duration.Hours(5));
    }
}
