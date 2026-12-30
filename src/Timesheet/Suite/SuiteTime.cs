using Microsoft.EntityFrameworkCore;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Work;

namespace Timesheet.Suite;

/// <summary>The sums of one linked project. Never single entries or people.</summary>
public sealed record ProjectHours(string Project, int Minutes, int ApprovedMinutes, int BillableMinutes, string? LastDate);

public sealed record ProjectHoursResponse(int Contract, string App, string Scope, IReadOnlyList<ProjectHours> Items);

public sealed record BillableProject(string Id, string App, string Code, string Name);

public sealed record BillableCustomer(string Id, string App, string Name, string BusinessId);

/// <summary>An approved billable entry. Of the person only the name, and no times of day.</summary>
public sealed record BillableEntry(string Id, int Version, string Date, int Minutes, string Person, string Description, BillableProject? Project, BillableCustomer? Customer);

public sealed record BillableResponse(int Contract, string App, string Name, bool More, IReadOnlyList<BillableEntry> Items);

/// <summary>What is asked of the billable entries: a period, with or without a project and a customer, or the entries themselves.</summary>
public sealed record BillableQuery(DateOnly From, DateOnly To, string? Project = null, string? Customer = null, IReadOnlyList<string>? Ids = null);

/// <summary>
/// Recorded time for the other apps of the suite (integration contract 1), only read: sums of a project for Project
/// Management, and approved billable entries for Invoicing.
/// </summary>
public sealed class SuiteTime(IDbContextFactory<TimesheetDbContext> dbFactory)
{
    /// <summary>The most entries in one answer.</summary>
    public const int MaxEntries = 1000;

    /// <summary>The longest period, both days included.</summary>
    public const int MaxDays = 366;

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/suite/project-hours", (HttpContext http, SuiteTime time, string? ids, CancellationToken ct) =>
            SuiteApi.RunAsync(http, admin: null, async caller => SuiteIds.TryGetList(ids, out var projects)
                ? Results.Json(await time.ProjectHoursAsync(caller.Actor, projects, ct))
                : SuiteApi.Invalid(caller, IdsProblem))).AllowAnonymous();

        app.MapGet("/api/suite/billable-time", (HttpContext http, SuiteTime time, string? from, string? to, string? project, string? customer, string? ids, CancellationToken ct) =>
            SuiteApi.RunAsync(http, admin: null, async caller =>
            {
                if (caller.User.Role < UserRole.Supervisor)
                {
                    return SuiteErrors.Problem(StatusCodes.Status403Forbidden, "forbidden", caller.T("error.suite_billable_role"), "Only administrators and supervisors can read billable time.");
                }
                BillableQuery query;
                if (!string.IsNullOrEmpty(ids))
                {
                    if (!SuiteIds.TryGetList(ids, out var entries))
                    {
                        return SuiteApi.Invalid(caller, IdsProblem);
                    }
                    query = new(default, default, Ids: entries);
                }
                else if (!SuiteApi.TryGetDay(from, out var first) || !SuiteApi.TryGetDay(to, out var last) || last < first || last.DayNumber - first.DayNumber >= MaxDays)
                {
                    return SuiteApi.Invalid(caller, "from and to must be dates in the form YYYY-MM-DD, in this order and at most 366 days in all; or give ids.");
                }
                else if ((!string.IsNullOrEmpty(project) && !SuiteIds.IsId(project)) || (!string.IsNullOrEmpty(customer) && !SuiteIds.IsId(customer)))
                {
                    return SuiteApi.Invalid(caller, "project and customer must be ids.");
                }
                else
                {
                    query = new(first, last, string.IsNullOrEmpty(project) ? null : project, string.IsNullOrEmpty(customer) ? null : customer);
                }
                var (items, more) = await time.BillableAsync(caller.Actor, query, ct);
                return Results.Json(new BillableResponse(1, SuiteSettings.App, caller.T("app.name"), more, items));
            })).AllowAnonymous();
    }

    private const string IdsProblem = "ids must be 1 to 50 ids separated by commas.";

    /// <summary>
    /// The sums of the projects that are linked to these projects of Project Management, in the same order: of everybody's
    /// time for an administrator, of the teams that a supervisor leads, and of the person's own for others. A running
    /// timer is not counted.
    /// </summary>
    public async Task<ProjectHoursResponse> ProjectHoursAsync(Actor actor, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(ids);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var people = Access.TeamPeople(db, actor).Select(u => u.Id);
        var scope = actor.IsAdmin ? "all" : await people.AnyAsync(ct) ? "team" : "own";
        var me = actor.UserId;
        var entries = db.TimeEntries.Where(e => e.Minutes > 0);
        entries = scope == "own" ? entries.Where(e => e.UserId == me) : entries.Where(e => people.Contains(e.UserId));

        var projects = await db.Projects.Where(p => p.SourceApp == SuiteProjects.App && ids.Contains(p.SourceId!)).Select(p => new { p.Id, SourceId = p.SourceId! }).ToListAsync(ct);
        var numbers = projects.Select(p => p.Id).ToList();
        entries = entries.Where(e => e.ProjectId != null && numbers.Contains(e.ProjectId.Value));
        var sums = await entries.GroupBy(e => e.ProjectId!.Value)
            .Select(g => new { g.Key, Minutes = g.Sum(e => e.Minutes), Billable = g.Sum(e => e.IsBillable ? e.Minutes : 0), Last = g.Max(e => e.WorkDate) }).ToDictionaryAsync(g => g.Key, ct);
        var approved = await Approved(db, entries).GroupBy(e => e.ProjectId!.Value).Select(g => new { g.Key, Minutes = g.Sum(e => e.Minutes) }).ToDictionaryAsync(g => g.Key, g => g.Minutes, ct);
        return new(1, SuiteSettings.App, scope, [.. from id in ids
                                                    join project in projects on id equals project.SourceId
                                                    let sum = sums.GetValueOrDefault(project.Id)
                                                    select new ProjectHours(id, sum?.Minutes ?? 0, approved.GetValueOrDefault(project.Id), sum?.Billable ?? 0, sum is null ? null : SuiteApi.Day(sum.Last))]);
    }

    /// <summary>
    /// The billable entries of weeks that are approved now, by day: everybody's for an administrator, and those of the
    /// teams that a supervisor leads. Others are refused.
    /// </summary>
    public async Task<(List<BillableEntry> Items, bool More)> BillableAsync(Actor actor, BillableQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(query);
        if (actor.Role < UserRole.Supervisor)
        {
            throw new WorkException("forbidden");
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var people = Access.TeamPeople(db, actor).Select(u => u.Id);
        var entries = Approved(db, db.TimeEntries.AsNoTracking().Where(e => e.IsBillable && e.Minutes > 0 && people.Contains(e.UserId)));
        if (query.Ids is { } ids)
        {
            var uids = ids.Select(SuiteIds.EntryUid).OfType<Guid>().ToList();
            entries = entries.Where(e => uids.Contains(e.Uid));
        }
        else
        {
            entries = entries.Where(e => e.WorkDate >= query.From && e.WorkDate <= query.To);
        }
        if (query.Project is { } project)
        {
            entries = SuiteIds.ProjectNumber(project) is { } number
                ? entries.Where(e => e.ProjectId == number)
                : entries.Where(e => e.Project!.SourceApp == SuiteProjects.App && e.Project.SourceId == project);
        }
        if (query.Customer is { } customer)
        {
            // Quotation Calculator's ids look the same as those of Customer Management, which owns the customers. Asking for
            // one of its customers must never give the hours of another customer to be invoiced.
            entries = SuiteIds.CustomerNumber(customer) is { } number
                ? entries.Where(e => e.Project!.CustomerId == number)
                : entries.Where(e => e.Project!.Customer!.SourceId == customer && e.Project.Customer.SourceApp != "quotation-calculator");
        }
        var rows = await entries.OrderBy(e => e.WorkDate).ThenBy(e => e.Id).Take(MaxEntries + 1)
            .Select(e => new { Entry = e, Person = e.User.Name, e.Project, e.Project!.Customer }).ToListAsync(ct);
        return ([.. rows.Take(MaxEntries).Select(r => new BillableEntry(SuiteIds.Of(r.Entry), r.Entry.Version, SuiteApi.Day(r.Entry.WorkDate), r.Entry.Minutes, r.Person,
            r.Entry.Description, Describe(r.Project), Describe(r.Customer)))], rows.Count > MaxEntries);
    }

    /// <summary>The name and the code are those here, where the time was recorded; the id tells the record in the other app.</summary>
    private static BillableProject? Describe(Project? project) =>
        project is null ? null : new(SuiteIds.Of(project).Id, SuiteIds.Of(project).App, project.Code ?? "", project.Name);

    private static BillableCustomer? Describe(Customer? customer) =>
        customer is null ? null : new(SuiteIds.Of(customer).Id, SuiteIds.Of(customer).App, customer.Name, customer.BusinessId ?? "");

    /// <summary>The entries whose week is approved at this moment, not one that was approved and then reopened.</summary>
    private static IQueryable<TimeEntry> Approved(TimesheetDbContext db, IQueryable<TimeEntry> entries) =>
        entries.Where(e => db.WeekSheets.Any(s => s.UserId == e.UserId && s.Status == WeekStatus.Approved && e.WorkDate >= s.Monday && e.WorkDate <= s.Monday.AddDays(6)));
}
