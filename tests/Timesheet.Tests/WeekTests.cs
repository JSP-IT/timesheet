using Microsoft.EntityFrameworkCore;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Work;
using static Timesheet.Tests.TestApp;

namespace Timesheet.Tests;

public sealed class WeekTests
{
    [Fact]
    public async Task An_employee_submits_and_a_supervisor_approves()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        var lead = await app.PersonAsync("Lead", UserRole.Supervisor);
        await app.TeamAsync("Office", lead, maija);
        var project = await app.ProjectAsync("Website");
        await app.Entries.CreateAsync(maija, At("08:00", "11:00") with { ProjectId = project.Id, IsBillable = true });
        await app.Entries.CreateAsync(maija, For(30));

        await app.Weeks.SubmitAsync(maija, Week, 0);
        var pending = Assert.Single(await app.Weeks.PendingAsync(lead));
        Assert.Equal((maija.UserId, "Maija", Week, 210, 180), (pending.UserId, pending.Name, pending.Week, pending.Minutes, pending.BillableMinutes));
        await app.Weeks.ApproveAsync(lead, maija.UserId, Week, 1, "Thanks");

        Assert.Empty(await app.Weeks.PendingAsync(lead));
        var week = await app.Weeks.GetAsync(maija, maija.UserId, Week);
        Assert.Equal(WeekStatus.Approved, week.Status);
        Assert.Equal([WeekEventKind.Submitted, WeekEventKind.Approved], week.Events.Select(e => e.Kind));
        Assert.Equal(("Lead", "Thanks", 210), (week.Events[1].ActorName, week.Events[1].Note, week.Events[1].Minutes));
    }

    [Fact]
    public async Task A_submitted_week_is_locked_until_it_is_withdrawn_or_returned()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        var admin = await app.PersonAsync("Admin", UserRole.Admin);
        var entry = await app.Entries.CreateAsync(maija, For(60));
        var older = await app.Entries.CreateAsync(maija, For(60, Week.Monday.AddDays(-1)));
        await app.Weeks.SubmitAsync(maija, Week, 0);

        await RefusedAsync("week_locked", () => app.Entries.CreateAsync(maija, For(30)));
        await RefusedAsync("week_locked", () => app.Entries.UpdateAsync(maija, entry.Id, 1, For(30)));
        await RefusedAsync("week_locked", () => app.Entries.UpdateAsync(maija, entry.Id, 1, For(30, Week.Monday.AddDays(-1))));
        await RefusedAsync("week_locked", () => app.Entries.UpdateAsync(maija, older.Id, 1, For(30)));
        await RefusedAsync("week_locked", () => app.Entries.DeleteAsync(maija, entry.Id, 1));
        await RefusedAsync("week_locked", () => app.Entries.StartTimerAsync(maija, null, null, false));

        await app.Weeks.WithdrawAsync(maija, Week, 1);
        await app.Entries.UpdateAsync(maija, entry.Id, 1, For(90));
        await app.Weeks.SubmitAsync(maija, Week, 2);
        // The supervisor still looks at the first submission.
        await RefusedAsync("conflict", () => app.Weeks.ApproveAsync(admin, maija.UserId, Week, 1));
        await RefusedAsync("reason_required", () => app.Weeks.ReturnAsync(admin, maija.UserId, Week, 3, " "));
        await app.Weeks.ReturnAsync(admin, maija.UserId, Week, 3, "Friday is missing");
        await app.Entries.UpdateAsync(maija, entry.Id, 2, For(120));
        await app.Weeks.SubmitAsync(maija, Week, 4);
        await app.Weeks.ApproveAsync(admin, maija.UserId, Week, 5);
        await RefusedAsync("week_locked", () => app.Entries.DeleteAsync(maija, entry.Id, 3));

        await RefusedAsync("reason_required", () => app.Weeks.ReopenAsync(admin, maija.UserId, Week, 6, null));
        await app.Weeks.ReopenAsync(admin, maija.UserId, Week, 6, "Wrong project");
        await app.Entries.DeleteAsync(maija, entry.Id, 3);
    }

    [Fact]
    public async Task Steps_out_of_order_are_refused()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        var admin = await app.PersonAsync("Admin", UserRole.Admin);
        await RefusedAsync("week_status", () => app.Weeks.ApproveAsync(admin, maija.UserId, Week, 0));
        await RefusedAsync("week_status", () => app.Weeks.WithdrawAsync(maija, Week, 0));
        await RefusedAsync("future", () => app.Weeks.SubmitAsync(maija, Week.AddWeeks(1), 0));
        await app.Entries.StartTimerAsync(maija, null, null, false);
        await RefusedAsync("timer_running", () => app.Weeks.SubmitAsync(maija, Week, 0));
        await app.Entries.StopTimerAsync(maija);
        await app.Weeks.SubmitAsync(maija, Week, 0);
        await RefusedAsync("week_status", () => app.Weeks.SubmitAsync(maija, Week, 1));
        await RefusedAsync("week_status", () => app.Weeks.ReopenAsync(admin, maija.UserId, Week, 1, "Why"));
        await app.Weeks.ApproveAsync(admin, maija.UserId, Week, 1);
        await RefusedAsync("week_status", () => app.Weeks.WithdrawAsync(maija, Week, 2));
    }

    [Fact]
    public async Task People_see_and_decide_only_what_their_role_and_teams_allow()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        var pekka = await app.PersonAsync("Pekka");
        var lead = await app.PersonAsync("Lead", UserRole.Supervisor);
        var other = await app.PersonAsync("Other", UserRole.Supervisor);
        var colleague = await app.PersonAsync("Colleague", UserRole.Supervisor);
        var formerLead = await app.PersonAsync("Former");
        var admin = await app.PersonAsync("Admin", UserRole.Admin);
        var office = await app.TeamAsync("Office", lead, maija, colleague);
        await app.TeamAsync("Warehouse", other, pekka);
        // An employee marked as a lead has no rights: the role decides too.
        await app.TeamAsync("Projects", formerLead, maija);
        await app.Entries.CreateAsync(maija, For(60));
        await app.Weeks.SubmitAsync(maija, Week, 0);
        await app.Weeks.SubmitAsync(lead, Week, 0);
        await app.Weeks.SubmitAsync(admin, Week, 0);

        foreach (var stranger in new[] { pekka, other, colleague, formerLead })
        {
            await RefusedAsync("not_found", () => app.Weeks.GetAsync(stranger, maija.UserId, Week));
            await RefusedAsync("not_found", () => app.Entries.WeekAsync(stranger, maija.UserId, Week));
            await RefusedAsync("not_found", () => app.Weeks.ApproveAsync(stranger, maija.UserId, Week, 1));
            await RefusedAsync("not_found", () => app.Weeks.ReturnAsync(stranger, maija.UserId, Week, 1, "No"));
            await RefusedAsync("not_found", () => app.Weeks.ReopenAsync(stranger, maija.UserId, Week, 1, "No"));
            Assert.Empty(await app.Weeks.PendingAsync(stranger));
        }
        // Nobody decides on their own week, not even an administrator.
        await RefusedAsync("own_week", () => app.Weeks.ApproveAsync(maija, maija.UserId, Week, 1));
        await RefusedAsync("own_week", () => app.Weeks.ApproveAsync(lead, lead.UserId, Week, 1));
        await RefusedAsync("own_week", () => app.Weeks.ApproveAsync(admin, admin.UserId, Week, 1));
        Assert.Equal(["Lead", "Maija"], (await app.Weeks.PendingAsync(admin)).Select(p => p.Name));
        Assert.Equal(["Maija"], (await app.Weeks.PendingAsync(lead)).Select(p => p.Name));

        // A closed team gives its lead nothing.
        await using (var db = await app.DbAsync())
        {
            await db.Teams.Where(t => t.Id == office.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false));
        }
        await RefusedAsync("not_found", () => app.Weeks.ApproveAsync(lead, maija.UserId, Week, 1));
        await app.Weeks.ApproveAsync(admin, maija.UserId, Week, 1);
    }

    [Fact]
    public async Task Entries_saved_while_the_week_is_submitted_are_counted_or_refused()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        var admin = await app.PersonAsync("Admin", UserRole.Admin);
        for (var round = 0; round < 5; round++)
        {
            var week = Week.AddWeeks(-round);
            var saves = Enumerable.Range(0, 4).Select(async _ =>
            {
                try
                {
                    await app.Entries.CreateAsync(maija, For(10, week.Monday));
                }
                catch (WorkException e) when (e.Key == "week_locked")
                {
                }
            });
            await Task.WhenAll(saves.Append(app.Weeks.SubmitAsync(maija, week, 0)));
            var view = await app.Weeks.GetAsync(admin, maija.UserId, week);
            Assert.Equal(view.Minutes, Assert.Single(view.Events).Minutes);
        }
    }

    [Fact]
    public async Task The_database_itself_refuses_changes_that_bypass_the_services()
    {
        await using var app = await CreateAsync();
        var maija = await app.PersonAsync("Maija");
        await app.Entries.CreateAsync(maija, At("08:00", "10:00"));
        var last = await app.Entries.CreateAsync(maija, At("08:00", "10:00", Week.Monday.AddDays(-1)));
        await app.Weeks.SubmitAsync(maija, Week, 0);
        await using var db = await app.DbAsync();

        async Task<string?> RuleAsync(Func<Task> change) => Constraints.Violated((await Record.ExceptionAsync(change))!);

        Assert.Equal(Constraints.Locked, await RuleAsync(() => db.TimeEntries.Where(e => e.WorkDate == Today).ExecuteUpdateAsync(s => s.SetProperty(e => e.Minutes, 1))));
        Assert.Equal(Constraints.Locked, await RuleAsync(() => db.TimeEntries.Where(e => e.Id == last.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.WorkDate, Today))));
        Assert.Equal(Constraints.AppendOnly, await RuleAsync(() => db.WeekEvents.ExecuteUpdateAsync(s => s.SetProperty(e => e.Minutes, 1))));
        Assert.Equal(Constraints.AppendOnly, await RuleAsync(() => db.AuditEntries.ExecuteUpdateAsync(s => s.SetProperty(e => e.Action, "x"))));
        // Clearing the person is allowed: that is what deleting a user does.
        await db.AuditEntries.ExecuteUpdateAsync(s => s.SetProperty(e => e.ActorId, (int?)null));

        db.TimeEntries.Add(new TimeEntry
        {
            UserId = maija.UserId,
            WorkDate = Week.Monday.AddDays(-1),
            StartUtc = last.StartUtc!.Value.AddHours(1),
            EndUtc = last.EndUtc!.Value.AddHours(1),
            Minutes = 120,
            TimeZoneId = "Europe/Helsinki",
        });
        Assert.Equal(Constraints.Overlap, await RuleAsync(() => db.SaveChangesAsync()));
    }
}
