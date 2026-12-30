using Microsoft.EntityFrameworkCore;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;

namespace Timesheet.Work;

/// <summary>A week as its page shows it. A week that was never submitted has no steps and version 0.</summary>
public sealed record WeekView(User Person, IsoWeek Week, WeekStatus Status, int Version, DateTime? SubmittedUtc, IReadOnlyList<WeekEvent> Events,
    IReadOnlyList<TimeEntry> Entries)
{
    public int Minutes => Entries.Sum(e => e.Minutes);

    public int BillableMinutes => Entries.Where(e => e.IsBillable).Sum(e => e.Minutes);
}

/// <summary>A submitted week in a supervisor's list.</summary>
public sealed record PendingWeek(int UserId, string Name, IsoWeek Week, DateTime SubmittedUtc, int Minutes, int BillableMinutes);

/// <summary>Weekly timesheets: the person submits, and someone else who leads one of their teams, or an administrator, decides.</summary>
public sealed class WeekService(IDbContextFactory<TimesheetDbContext> dbFactory, ClockService clocks, TimeEntryService entries)
{
    public async Task<WeekView> GetAsync(Actor actor, int userId, IsoWeek week, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var person = await Access.RequireVisibleAsync(db, actor, userId, ct);
        var sheet = await db.WeekSheets.AsNoTracking().Include(s => s.Events.OrderBy(e => e.Id))
            .SingleOrDefaultAsync(s => s.UserId == userId && s.Monday == week.Monday, ct);
        return new(person, week, sheet?.Status ?? WeekStatus.Open, sheet?.Version ?? 0, sheet?.SubmittedUtc, sheet?.Events ?? [],
            await entries.WeekAsync(actor, userId, week, ct));
    }

    /// <summary>The submitted weeks the actor may decide on, oldest first.</summary>
    public async Task<List<PendingWeek>> PendingAsync(Actor actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.Role < UserRole.Supervisor)
        {
            return [];
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var people = Access.VisiblePeople(db, actor).Where(u => u.Id != actor.UserId);
        // The totals come from the last submission: the entries are locked, so they are still the same.
        var rows = await (from sheet in db.WeekSheets
                          join person in people on sheet.UserId equals person.Id
                          where sheet.Status == WeekStatus.Submitted
                          orderby sheet.Monday, person.Name
                          select new
                          {
                              person.Id,
                              person.Name,
                              sheet.Monday,
                              sheet.SubmittedUtc,
                              Last = sheet.Events.OrderByDescending(e => e.Id).First(),
                          }).ToListAsync(ct);
        return [.. rows.Select(r => new PendingWeek(r.Id, r.Name, IsoWeek.Of(r.Monday), r.SubmittedUtc!.Value, r.Last.Minutes, r.Last.BillableMinutes))];
    }

    public Task SubmitAsync(Actor actor, IsoWeek week, int version, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return StepAsync(actor, actor.UserId, week, version, WeekEventKind.Submitted, null, ct);
    }

    /// <summary>Takes the person's own week back before anyone has decided on it.</summary>
    public Task WithdrawAsync(Actor actor, IsoWeek week, int version, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return StepAsync(actor, actor.UserId, week, version, WeekEventKind.Withdrawn, null, ct);
    }

    public Task ApproveAsync(Actor actor, int userId, IsoWeek week, int version, string? note = null, CancellationToken ct = default) =>
        StepAsync(actor, userId, week, version, WeekEventKind.Approved, note, ct);

    public Task ReturnAsync(Actor actor, int userId, IsoWeek week, int version, string? reason, CancellationToken ct = default) =>
        StepAsync(actor, userId, week, version, WeekEventKind.Returned, reason, ct);

    /// <summary>Opens an approved week for corrections. It must be submitted and approved again.</summary>
    public Task ReopenAsync(Actor actor, int userId, IsoWeek week, int version, string? reason, CancellationToken ct = default) =>
        StepAsync(actor, userId, week, version, WeekEventKind.Reopened, reason, ct);

    private async Task StepAsync(Actor actor, int userId, IsoWeek week, int version, WeekEventKind kind, string? note, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note?.Length > WeekSheet.NoteMaxLength)
        {
            throw new WorkException("note");
        }
        if (note is null && kind is (WeekEventKind.Returned or WeekEventKind.Reopened))
        {
            throw new WorkException("reason_required");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Constraints.LockPersonAsync(db, userId, ct);
        var own = kind is WeekEventKind.Submitted or WeekEventKind.Withdrawn;
        var person = own ? await Access.RequireVisibleAsync(db, actor, userId, ct) : await Access.RequireApproverAsync(db, actor, userId, ct);

        var sheet = await db.WeekSheets.SingleOrDefaultAsync(s => s.UserId == userId && s.Monday == week.Monday, ct);
        // The version is what the person saw: a week that was withdrawn, changed and submitted again is a new one to decide on.
        if ((sheet?.Version ?? 0) != version)
        {
            throw new WorkException("conflict");
        }
        var status = sheet?.Status ?? WeekStatus.Open;
        var next = (kind, status) switch
        {
            (WeekEventKind.Submitted, WeekStatus.Open or WeekStatus.Returned) => WeekStatus.Submitted,
            (WeekEventKind.Withdrawn, WeekStatus.Submitted) => WeekStatus.Open,
            (WeekEventKind.Approved, WeekStatus.Submitted) => WeekStatus.Approved,
            (WeekEventKind.Returned, WeekStatus.Submitted) => WeekStatus.Returned,
            (WeekEventKind.Reopened, WeekStatus.Approved) => WeekStatus.Returned,
            _ => throw new WorkException("week_status"),
        };

        var rows = await db.TimeEntries.Where(e => e.UserId == userId && e.WorkDate >= week.Monday && e.WorkDate <= week.Sunday)
            .Select(e => new { e.Minutes, e.IsBillable, Running = e.StartUtc != null && e.EndUtc == null }).ToListAsync(ct);
        if (kind == WeekEventKind.Submitted)
        {
            if (rows.Exists(r => r.Running))
            {
                throw new WorkException("timer_running");
            }
            if (week.Monday > (await clocks.ForAsync(db, person, ct)).Today)
            {
                throw new WorkException("future");
            }
        }

        if (sheet is null)
        {
            sheet = new WeekSheet { UserId = userId, Monday = week.Monday, Version = 0 };
            db.WeekSheets.Add(sheet);
        }
        var now = clocks.UtcNow;
        sheet.Status = next;
        sheet.Version++;
        if (kind == WeekEventKind.Submitted)
        {
            sheet.SubmittedUtc = now;
        }
        sheet.Events.Add(new WeekEvent
        {
            Utc = now,
            ActorId = actor.UserId,
            ActorName = actor.Name,
            Kind = kind,
            Note = note,
            Minutes = rows.Sum(r => r.Minutes),
            BillableMinutes = rows.Where(r => r.IsBillable).Sum(r => r.Minutes),
        });
        Audit.Add(db, actor, now, "week." + kind.ToString().ToLowerInvariant(), userId, "week:" + week, Duration.Format(rows.Sum(r => r.Minutes)));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw new WorkException("conflict");
        }
        await tx.CommitAsync(ct);
    }
}

public static class WorkServices
{
    public static IServiceCollection AddWorkServices(this IServiceCollection services) =>
        services.AddSingleton<ClockService>().AddSingleton<TimeEntryService>().AddSingleton<WeekService>().AddSingleton<AdminService>().AddSingleton<PersonalDataService>()
            .AddSingleton<ReferenceFileService>();
}
