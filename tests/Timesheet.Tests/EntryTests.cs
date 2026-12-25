using Microsoft.EntityFrameworkCore;
using Timesheet.Core;
using Timesheet.Domain;
using Timesheet.Work;
using static Timesheet.Tests.TestApp;

namespace Timesheet.Tests;

public sealed class EntryTests
{
    [Fact]
    public async Task Times_and_durations_are_recorded()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        var project = await app.ProjectAsync("Website");
        await app.Entries.CreateAsync(maija, At("08:00", "11:30") with { ProjectId = project.Id, IsBillable = true, Description = "  Design " });
        await app.Entries.CreateAsync(maija, For(45));
        var week = await app.Entries.WeekAsync(maija, maija.UserId, Week);
        Assert.Equal([210, 45], week.Select(e => e.Minutes));
        Assert.Equal(new DateTime(2027, 2, 10, 6, 0, 0, DateTimeKind.Utc), week[0].StartUtc);
        Assert.Equal("Design", week[0].Description);
        Assert.Equal("Website customer", week[0].Project!.Customer!.Name);
    }

    [Fact]
    public async Task Overlaps_are_refused_and_touching_entries_are_not()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        var entry = await app.Entries.CreateAsync(maija, At("08:00", "10:00"));
        var second = await app.Entries.CreateAsync(maija, At("10:00", "11:00"));
        await RefusedAsync("overlap", () => app.Entries.CreateAsync(maija, At("09:59", "10:30")));
        await RefusedAsync("overlap", () => app.Entries.CreateAsync(maija, At("07:00", "11:30")));
        await RefusedAsync("overlap", () => app.Entries.UpdateAsync(maija, second.Id, second.Version, At("09:30", "11:00")));
        // An entry does not overlap itself, a duration overlaps nothing, and other people have their own time.
        await app.Entries.UpdateAsync(maija, entry.Id, entry.Version, At("08:30", "10:00"));
        await app.Entries.CreateAsync(maija, For(60));
        await app.Entries.CreateAsync(await app.PersonAsync("Pekka"), At("08:00", "10:00"));
    }

    [Fact]
    public async Task A_night_belongs_to_the_day_it_starts_and_overlaps_the_next_morning()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        // Sunday night: the entry stays in the week of Sunday.
        var sunday = Week.Monday.AddDays(-1);
        var night = await app.Entries.CreateAsync(maija, At("22:00", "06:00", sunday));
        Assert.Equal(sunday, night.WorkDate);
        Assert.Equal(480, night.Minutes);
        await RefusedAsync("overlap", () => app.Entries.CreateAsync(maija, At("05:00", "07:00", Week.Monday)));
        Assert.Empty(await app.Entries.WeekAsync(maija, maija.UserId, Week));
        Assert.Single(await app.Entries.WeekAsync(maija, maija.UserId, Week.AddWeeks(-1)));
    }

    [Fact]
    public async Task Clock_changes_are_asked_about_and_counted_as_real_time()
    {
        await using var app = await CreateAsync();
        app.Time.Now = new(2027, 11, 3, 10, 0, 0, TimeSpan.Zero);
        var maija = await app.PersonAsync("Maija");
        var autumn = new DateOnly(2027, 10, 31);
        await RefusedAsync("start_ambiguous", () => app.Entries.CreateAsync(maija, At("03:30", "08:00", autumn)));
        var entry = await app.Entries.CreateAsync(maija, At("03:30", "08:00", autumn) with { StartOccurrence = Occurrence.Second });
        Assert.Equal(270, entry.Minutes);
        // The first 03:30–04:00 is another half hour, so it does not overlap.
        await app.Entries.CreateAsync(maija, At("03:00", "03:30", autumn) with { StartOccurrence = Occurrence.First, EndOccurrence = Occurrence.First });
        await RefusedAsync("start_missing", () => app.Entries.CreateAsync(maija, At("03:30", "08:00", new(2027, 3, 28))));
        await RefusedAsync("end_missing", () => app.Entries.CreateAsync(maija, At("01:00", "03:30", new(2027, 3, 28))));
    }

    [Fact]
    public async Task Each_person_has_their_own_time_zone_and_an_entry_keeps_its_zone()
    {
        await using var app = await CreateAsync();
        var aino = await app.PersonAsync("Aino", zone: "Europe/Stockholm");
        var entry = await app.Entries.CreateAsync(aino, At("08:00", "09:00"));
        Assert.Equal(7, entry.StartUtc!.Value.Hour);
        await using (var db = await app.DbAsync())
        {
            await db.Users.Where(u => u.Id == aino.UserId).ExecuteUpdateAsync(s => s.SetProperty(u => u.TimeZoneId, "Europe/Helsinki"));
        }
        var changed = await app.Entries.UpdateAsync(aino, entry.Id, entry.Version, At("08:00", "09:00") with { Description = "Call" });
        Assert.Equal(7, changed.StartUtc!.Value.Hour);
    }

    [Fact]
    public async Task Wrong_values_are_refused()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        var closed = await app.ProjectAsync("Old", isActive: false);
        await RefusedAsync("duration", () => app.Entries.CreateAsync(maija, For(0)));
        await RefusedAsync("duration", () => app.Entries.CreateAsync(maija, For(1441)));
        await RefusedAsync("duration", () => app.Entries.CreateAsync(maija, new() { Date = Today }));
        await RefusedAsync("times", () => app.Entries.CreateAsync(maija, new() { Date = Today, Start = new(8, 0) }));
        await RefusedAsync("times", () => app.Entries.CreateAsync(maija, At("08:00", "08:00")));
        await RefusedAsync("future", () => app.Entries.CreateAsync(maija, For(60, Today.AddDays(1))));
        await RefusedAsync("future", () => app.Entries.CreateAsync(maija, At("11:00", "12:30")));
        await RefusedAsync("project", () => app.Entries.CreateAsync(maija, For(60) with { ProjectId = closed.Id }));
        await RefusedAsync("project", () => app.Entries.CreateAsync(maija, For(60) with { ProjectId = 999 }));
        await RefusedAsync("billable_project", () => app.Entries.CreateAsync(maija, For(60) with { IsBillable = true }));
        await RefusedAsync("description", () => app.Entries.CreateAsync(maija, For(60) with { Description = new string('x', 501) }));
        await app.Entries.CreateAsync(maija, For(1400));
        await RefusedAsync("day_full", () => app.Entries.CreateAsync(maija, For(41)));
        await app.Entries.CreateAsync(maija, For(40));
    }

    [Fact]
    public async Task The_timer_makes_an_entry_of_whole_minutes()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        await RefusedAsync("timer_not_running", () => app.Entries.StopTimerAsync(maija));
        app.Time.Now = StartTime.AddSeconds(50);
        await app.Entries.StartTimerAsync(maija, null, "Support", false);
        await RefusedAsync("timer_running", () => app.Entries.StartTimerAsync(maija, null, null, false));
        app.Time.Now = StartTime.AddMinutes(95).AddSeconds(10);
        await RefusedAsync("overlap", () => app.Entries.CreateAsync(maija, At("12:30", "12:45")));
        var entry = await app.Entries.StopTimerAsync(maija);
        Assert.Equal(95, entry!.Minutes);
        // The next timer starts within the same minute and does not overlap.
        app.Time.Now = StartTime.AddMinutes(95).AddSeconds(40);
        await app.Entries.StartTimerAsync(maija, null, null, false);
        app.Time.Now = StartTime.AddMinutes(95).AddSeconds(55);
        Assert.Null(await app.Entries.StopTimerAsync(maija));
        Assert.Single(await app.Entries.WeekAsync(maija, maija.UserId, Week));
    }

    [Fact]
    public async Task A_forgotten_timer_is_discarded_not_guessed()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        var timer = await app.Entries.StartTimerAsync(maija, null, null, false);
        app.Time.Now = StartTime.AddHours(25);
        await RefusedAsync("timer_too_long", () => app.Entries.StopTimerAsync(maija));
        await app.Entries.DeleteAsync(maija, timer.Id, timer.Version);
        Assert.Null(await app.Entries.RunningAsync(maija));
    }

    [Fact]
    public async Task Only_the_person_changes_an_entry_and_not_on_an_old_version()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        var boss = await app.PersonAsync("Boss", UserRole.Admin);
        var entry = await app.Entries.CreateAsync(maija, For(60));
        await RefusedAsync("not_found", () => app.Entries.UpdateAsync(boss, entry.Id, 1, For(30)));
        await RefusedAsync("not_found", () => app.Entries.DeleteAsync(boss, entry.Id, 1));
        await app.Entries.UpdateAsync(maija, entry.Id, 1, For(90));
        await RefusedAsync("conflict", () => app.Entries.UpdateAsync(maija, entry.Id, 1, For(30)));
        await RefusedAsync("conflict", () => app.Entries.DeleteAsync(maija, entry.Id, 1));
        await app.Entries.DeleteAsync(maija, entry.Id, 2);
        await using var db = await app.DbAsync();
        Assert.Equal([Audit.EntryCreated, Audit.EntryUpdated, Audit.EntryDeleted], await db.AuditEntries.OrderBy(a => a.Id).Select(a => a.Action).ToListAsync());
    }

    [Fact]
    public async Task Requests_at_the_same_moment_leave_one_entry()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(async i =>
        {
            try
            {
                await app.Entries.CreateAsync(maija, At("08:00", $"09:{i}0"));
                return "saved";
            }
            catch (WorkException e)
            {
                return e.Key;
            }
        }));
        Assert.Single(results, "saved");
        Assert.Equal(5, results.Count(r => r == "overlap"));
    }
}
