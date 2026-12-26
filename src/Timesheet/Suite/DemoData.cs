using Microsoft.EntityFrameworkCore;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Localization;

namespace Timesheet.Suite;

/// <summary>
/// The example data that the suite's administrator adds and removes: a team of fictitious people with their projects
/// and three weeks of time. Every row is marked, and only marked rows are removed. The people have addresses under
/// demo.invalid, no password and an inactive account, so nobody signs in as them. The real supervisors lead the team too,
/// so that they have weeks to approve; no time is recorded for real people.
/// </summary>
public static class DemoData
{
    public static async Task<int> CountAsync(TimesheetDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.Users.CountAsync(u => u.IsDemo, ct) + await db.Teams.CountAsync(t => t.IsDemo, ct) + await db.Customers.CountAsync(c => c.IsDemo, ct)
            + await db.Projects.CountAsync(p => p.IsDemo, ct) + await db.TimeEntries.CountAsync(e => e.IsDemo, ct) + await db.WeekSheets.CountAsync(s => s.IsDemo, ct);
    }

    /// <summary>Removes the marked rows. The caller has a transaction. A real project of an example customer is kept without it.</summary>
    public static async Task RemoveAsync(TimesheetDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        await db.WeekSheets.Where(s => s.IsDemo || s.User.IsDemo).ExecuteDeleteAsync(ct);
        await db.TimeEntries.Where(e => e.IsDemo || e.User.IsDemo).ExecuteDeleteAsync(ct);
        await db.Projects.Where(p => p.IsDemo).ExecuteDeleteAsync(ct);
        await db.Projects.Where(p => p.Customer!.IsDemo).ExecuteUpdateAsync(s => s.SetProperty(p => p.CustomerId, (int?)null), ct);
        await db.Customers.Where(c => c.IsDemo).ExecuteDeleteAsync(ct);
        await db.Teams.Where(t => t.IsDemo).ExecuteDeleteAsync(ct);
        await db.Users.Where(u => u.IsDemo).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Adds the set, with days counted from today: two weeks ago is approved, last week was submitted today and waits for
    /// approval, and this week has the days before today.
    /// </summary>
    public static async Task AddAsync(TimesheetDbContext db, ZoneClock clock, string language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(clock);
        string Example(string key) => Text.Get(language, "demo." + key);
        User Person(string key, UserRole role)
        {
            var user = new User { Name = Example(key), Email = Example(key).ToLowerInvariant().Replace(' ', '.') + "@demo.invalid", Role = role, Locale = language, IsActive = false, IsDemo = true, CreatedUtc = clock.UtcNow };
            db.Users.Add(user);
            return user;
        }
        var lead = Person("lead", UserRole.Supervisor);
        User[] people = [Person("first", UserRole.Employee), Person("second", UserRole.Employee)];
        var supervisors = await db.Users.Where(u => u.Role == UserRole.Supervisor && u.IsActive && !u.IsDemo).ToListAsync(ct);
        db.Teams.Add(new Team
        {
            Name = await FreeAsync(Example("team"), n => db.Teams.AnyAsync(t => t.Name == n, ct)),
            IsDemo = true,
            Members = [.. supervisors.Append(lead).Select(s => new TeamMember { User = s, IsLead = true }), .. people.Select(p => new TeamMember { User = p })],
        });
        async Task<Customer> CustomerAsync(string key) => new() { Name = await FreeAsync(Example(key), n => db.Customers.AnyAsync(c => c.Name == n, ct)), IsDemo = true };
        var customer = await CustomerAsync("customer");
        var project = new Project { Name = Example("project"), Customer = await CustomerAsync("customer2"), BillableByDefault = true, IsDemo = true };
        var support = new Project { Name = Example("support"), Customer = customer, BillableByDefault = true, IsDemo = true };
        var office = new Project { Name = Example("office"), IsDemo = true };
        db.Projects.AddRange(project, support, office);

        var thisWeek = IsoWeek.Of(clock.Today);
        foreach (var person in people)
        {
            void Add(DateOnly day, TimeOnly? start, int minutes, Project on, string text)
            {
                var from = start is { } s ? clock.Resolve(day.ToDateTime(s)).Utc : null;
                db.TimeEntries.Add(new TimeEntry
                {
                    User = person,
                    WorkDate = day,
                    StartUtc = from,
                    EndUtc = from?.AddMinutes(minutes),
                    Minutes = minutes,
                    TimeZoneId = clock.Zone.Id,
                    Project = on,
                    Description = Example(text),
                    IsBillable = on.BillableByDefault,
                    CreatedUtc = clock.UtcNow,
                    UpdatedUtc = clock.UtcNow,
                    IsDemo = true,
                });
            }
            foreach (var day in new[] { -2, -1, 0 }.SelectMany(w => thisWeek.AddWeeks(w).Days.Take(5)).Where(d => d < clock.Today))
            {
                Add(day, new(8, 0), 210, project, "design");
                Add(day, new(12, 0), 180, support, "tickets");
                Add(day, null, 60, office, "meeting");
            }
        }
        // The entries first: the database takes no new ones into a submitted week.
        await db.SaveChangesAsync(ct);

        var submitted = new[] { clock.UtcNow.AddMinutes(-30), clock.StartOfDay(clock.Today) }.Max();
        foreach (var person in people)
        {
            WeekSheet Sheet(int week, WeekStatus status, DateTime at, params (WeekEventKind Kind, User By, DateTime Utc)[] steps) => new()
            {
                User = person,
                Monday = thisWeek.AddWeeks(week).Monday,
                Status = status,
                SubmittedUtc = at,
                Version = steps.Length,
                IsDemo = true,
                Events = [.. steps.Select(s => new WeekEvent { Utc = s.Utc, ActorId = s.By.Id, ActorName = s.By.Name, Kind = s.Kind, Minutes = 5 * 450, BillableMinutes = 5 * 390 })],
            };
            var earlier = clock.StartOfDay(thisWeek.AddWeeks(-1).Monday);
            db.WeekSheets.Add(Sheet(-2, WeekStatus.Approved, earlier.AddHours(8), (WeekEventKind.Submitted, person, earlier.AddHours(8)), (WeekEventKind.Approved, lead, earlier.AddHours(9))));
            db.WeekSheets.Add(Sheet(-1, WeekStatus.Submitted, submitted, (WeekEventKind.Submitted, person, submitted)));
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The name, or with a number after it when the organisation already uses it.</summary>
    private static async Task<string> FreeAsync(string name, Func<string, Task<bool>> taken)
    {
        var free = name;
        for (var n = 2; await taken(free); n++)
        {
            free = $"{name} {n}";
        }
        return free;
    }
}
