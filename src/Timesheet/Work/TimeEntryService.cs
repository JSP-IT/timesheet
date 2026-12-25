using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;

namespace Timesheet.Work;

/// <summary>What a person fills in: a date with a start and an end, or a date with a duration.</summary>
public sealed record EntryForm
{
    public DateOnly Date { get; init; }

    public TimeOnly? Start { get; init; }

    public TimeOnly? End { get; init; }

    /// <summary>Which occurrence of a repeated time is meant, when the clocks go back.</summary>
    public Occurrence? StartOccurrence { get; init; }

    public Occurrence? EndOccurrence { get; init; }

    /// <summary>The duration in minutes, when there is no start and end.</summary>
    public int? Minutes { get; init; }

    public int? ProjectId { get; init; }

    public string? Description { get; init; }

    public bool IsBillable { get; init; }
}

/// <summary>
/// Entries and the timer. A person changes only their own time: a supervisor who finds a mistake returns the week, so the
/// record stays the person's own.
/// </summary>
public sealed class TimeEntryService(IDbContextFactory<TimesheetDbContext> dbFactory, ClockService clocks)
{
    public async Task<List<TimeEntry>> WeekAsync(Actor actor, int userId, IsoWeek week, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await Access.RequireVisibleAsync(db, actor, userId, ct);
        return await db.TimeEntries.AsNoTracking().Include(e => e.Project!.Customer)
            .Where(e => e.UserId == userId && e.WorkDate >= week.Monday && e.WorkDate <= week.Sunday)
            .OrderBy(e => e.WorkDate).ThenBy(e => e.StartUtc == null).ThenBy(e => e.StartUtc).ThenBy(e => e.Id).ToListAsync(ct);
    }

    public Task<TimeEntry> CreateAsync(Actor actor, EntryForm form, CancellationToken ct = default) => SaveAsync(actor, null, 0, form, ct);

    public Task<TimeEntry> UpdateAsync(Actor actor, int id, int version, EntryForm form, CancellationToken ct = default) =>
        SaveAsync(actor, id, version, form, ct);

    private Task<TimeEntry> SaveAsync(Actor actor, int? id, int version, EntryForm form, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(form);
        return ChangeAsync(actor, async (db, clock) =>
        {
            var entry = id is null ? null : await OwnAsync(db, actor, id.Value, version, ct);
            if (entry is { IsRunning: true })
            {
                throw new WorkException("timer_running");
            }
            // An entry keeps the zone it was made in, so correcting its text later does not move its times.
            if (entry is not null && ZoneClock.TryFindZone(entry.TimeZoneId, out var zone))
            {
                clock = clocks.In(zone);
            }
            var before = entry is null ? null : Describe(entry);
            if (entry is null)
            {
                entry = new TimeEntry { UserId = actor.UserId, TimeZoneId = clock.Zone.Id, CreatedUtc = clock.UtcNow };
                db.TimeEntries.Add(entry);
            }
            else
            {
                await RequireOpenAsync(db, actor.UserId, entry.WorkDate, ct);
                entry.Version++;
            }

            if (form.Date > clock.Today)
            {
                throw new WorkException("future");
            }
            entry.WorkDate = form.Date;
            (entry.StartUtc, entry.EndUtc, entry.Minutes) = Times(form, clock);
            if (entry.EndUtc > clock.UtcNow)
            {
                throw new WorkException("future");
            }
            await ApplyDetailsAsync(db, entry, form.ProjectId, form.Description, form.IsBillable, ct);
            entry.UpdatedUtc = clock.UtcNow;

            await RequireOpenAsync(db, actor.UserId, entry.WorkDate, ct);
            await RequireNoOverlapAsync(db, entry, ct);
            await RequireDayFitsAsync(db, entry, clock, ct);
            return (entry, id is null ? Audit.EntryCreated : Audit.EntryUpdated, before);
        }, ct);
    }

    public async Task DeleteAsync(Actor actor, int id, int version, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Constraints.LockPersonAsync(db, actor.UserId, ct);
        var entry = await OwnAsync(db, actor, id, version, ct);
        await RequireOpenAsync(db, actor.UserId, entry.WorkDate, ct);
        db.TimeEntries.Remove(entry);
        Audit.Add(db, actor, clocks.UtcNow, Audit.EntryDeleted, actor.UserId, Target(entry), Describe(entry));
        await SaveAsync(db, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<TimeEntry?> RunningAsync(Actor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.TimeEntries.AsNoTracking().Include(e => e.Project!.Customer)
            .SingleOrDefaultAsync(e => e.UserId == actor.UserId && e.StartUtc != null && e.EndUtc == null, ct);
    }

    public Task<TimeEntry> StartTimerAsync(Actor actor, int? projectId, string? description, bool isBillable, CancellationToken ct = default) =>
        ChangeAsync(actor, async (db, clock) =>
        {
            if (await db.TimeEntries.AnyAsync(e => e.UserId == actor.UserId && e.StartUtc != null && e.EndUtc == null, ct))
            {
                throw new WorkException("timer_running");
            }
            var entry = new TimeEntry
            {
                UserId = actor.UserId,
                TimeZoneId = clock.Zone.Id,
                WorkDate = clock.Today,
                StartUtc = WorkInterval.FloorToMinute(clock.UtcNow),
                CreatedUtc = clock.UtcNow,
                UpdatedUtc = clock.UtcNow,
            };
            db.TimeEntries.Add(entry);
            await ApplyDetailsAsync(db, entry, projectId, description, isBillable, ct);
            await RequireOpenAsync(db, actor.UserId, entry.WorkDate, ct);
            await RequireNoOverlapAsync(db, entry, ct);
            return (entry, Audit.EntryCreated, null);
        }, ct);

    /// <summary>
    /// Stops the timer. One stopped within a minute leaves no entry (returns null). A timer forgotten for more than a day is
    /// not guessed at: it is refused, and the person discards it and records the real time.
    /// </summary>
    public async Task<TimeEntry?> StopTimerAsync(Actor actor, CancellationToken ct = default)
    {
        var running = await RunningAsync(actor, ct) ?? throw new WorkException("timer_not_running");
        var end = WorkInterval.FloorToMinute(clocks.UtcNow);
        if (end <= running.StartUtc)
        {
            await DeleteAsync(actor, running.Id, running.Version, ct);
            return null;
        }
        return await ChangeAsync(actor, async (db, clock) =>
        {
            var entry = await OwnAsync(db, actor, running.Id, running.Version, ct);
            var interval = new WorkInterval(entry.StartUtc!.Value, end);
            if (interval.Minutes > WorkInterval.MaxMinutes)
            {
                throw new WorkException("timer_too_long");
            }
            var before = Describe(entry);
            entry.EndUtc = end;
            entry.Minutes = interval.Minutes;
            entry.UpdatedUtc = clock.UtcNow;
            entry.Version++;
            await RequireDayFitsAsync(db, entry, clock, ct);
            return (entry, Audit.EntryUpdated, before);
        }, ct);
    }

    private static (DateTime? Start, DateTime? End, int Minutes) Times(EntryForm form, ZoneClock clock)
    {
        if (form.Start is null && form.End is null)
        {
            return form.Minutes is > 0 and <= WorkInterval.MaxMinutes ? (null, null, form.Minutes.Value) : throw new WorkException("duration");
        }
        if (form.Start is not { } start || form.End is not { } end)
        {
            throw new WorkException("times");
        }
        var problem = WorkInterval.TryCreate(clock, form.Date, start, end, form.StartOccurrence, form.EndOccurrence, out var interval);
        return problem switch
        {
            IntervalProblem.None => (interval.StartUtc, interval.EndUtc, interval.Minutes),
            IntervalProblem.StartMissing => throw new WorkException("start_missing"),
            IntervalProblem.EndMissing => throw new WorkException("end_missing"),
            IntervalProblem.StartAmbiguous => throw new WorkException("start_ambiguous"),
            IntervalProblem.EndAmbiguous => throw new WorkException("end_ambiguous"),
            IntervalProblem.TooLong => throw new WorkException("too_long"),
            _ => throw new WorkException("times"),
        };
    }

    private static async Task ApplyDetailsAsync(TimesheetDbContext db, TimeEntry entry, int? projectId, string? description, bool isBillable, CancellationToken ct)
    {
        // A closed project stays on the entries that already have it, but takes no new ones. Example projects take no real
        // time, so they can be removed at any time.
        if (projectId is { } project && !await db.Projects.AnyAsync(p => p.Id == project && !p.IsDemo && (p.IsActive || p.Id == entry.ProjectId), ct))
        {
            throw new WorkException("project");
        }
        var text = (description ?? "").Trim();
        if (text.Length > TimeEntry.DescriptionMaxLength)
        {
            throw new WorkException("description");
        }
        if (isBillable && projectId is null)
        {
            throw new WorkException("billable_project");
        }
        entry.ProjectId = projectId;
        entry.Description = text;
        entry.IsBillable = isBillable;
    }

    private static async Task<TimeEntry> OwnAsync(TimesheetDbContext db, Actor actor, int id, int version, CancellationToken ct)
    {
        var entry = await db.TimeEntries.SingleOrDefaultAsync(e => e.Id == id && e.UserId == actor.UserId, ct) ?? throw new WorkException("not_found");
        return entry.Version == version ? entry : throw new WorkException("conflict");
    }

    private static async Task RequireOpenAsync(TimesheetDbContext db, int userId, DateOnly date, CancellationToken ct)
    {
        var monday = IsoWeek.Of(date).Monday;
        if (await db.WeekSheets.AnyAsync(s => s.UserId == userId && s.Monday == monday
            && (s.Status == WeekStatus.Submitted || s.Status == WeekStatus.Approved), ct))
        {
            throw new WorkException("week_locked");
        }
    }

    private static async Task RequireNoOverlapAsync(TimesheetDbContext db, TimeEntry entry, CancellationToken ct)
    {
        if (entry.StartUtc is null)
        {
            return;
        }
        var (start, end) = (entry.StartUtc, entry.EndUtc ?? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc));
        if (await db.TimeEntries.AnyAsync(e => e.UserId == entry.UserId && e.Id != entry.Id && e.StartUtc != null && e.StartUtc < end
            && (e.EndUtc == null || e.EndUtc > start), ct))
        {
            throw new WorkException("overlap");
        }
    }

    /// <summary>A date holds at most the hours it has: 24, or 23 or 25 when the clocks change.</summary>
    private static async Task RequireDayFitsAsync(TimesheetDbContext db, TimeEntry entry, ZoneClock clock, CancellationToken ct)
    {
        var others = await db.TimeEntries.Where(e => e.UserId == entry.UserId && e.WorkDate == entry.WorkDate && e.Id != entry.Id).SumAsync(e => e.Minutes, ct);
        if (others + entry.Minutes > clock.DayMinutes(entry.WorkDate))
        {
            throw new WorkException("day_full");
        }
    }

    private async Task<TimeEntry> ChangeAsync(
        Actor actor, Func<TimesheetDbContext, ZoneClock, Task<(TimeEntry Entry, string Action, string? Before)>> change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Constraints.LockPersonAsync(db, actor.UserId, ct);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == actor.UserId && u.IsActive, ct) ?? throw new WorkException("not_found");
        var (entry, action, before) = await change(db, await clocks.ForAsync(db, user, ct));
        await SaveAsync(db, ct);
        var after = Describe(entry);
        Audit.Add(db, actor, clocks.UtcNow, action, actor.UserId, Target(entry), before is null ? after : $"{before} → {after}");
        await SaveAsync(db, ct);
        await tx.CommitAsync(ct);
        return entry;
    }

    private static async Task SaveAsync(TimesheetDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new WorkException("conflict");
        }
        catch (DbUpdateException e) when (Constraints.Violated(e) is { } rule)
        {
            throw new WorkException(rule switch
            {
                Constraints.Overlap => "overlap",
                Constraints.OneTimer => "timer_running",
                Constraints.Locked => "week_locked",
                _ => "conflict",
            });
        }
    }

    private static string Target(TimeEntry entry) => string.Create(CultureInfo.InvariantCulture, $"entry:{entry.Id}");

    /// <summary>The recorded values for the audit trail. The description is personal text, so only its change is told by its length.</summary>
    private static string Describe(TimeEntry entry) => string.Create(CultureInfo.InvariantCulture,
        $"{entry.WorkDate:yyyy-MM-dd} {(entry.StartUtc is { } s ? $"{s:yyyy-MM-ddTHH:mmZ}/{(entry.EndUtc is { } e ? $"{e:yyyy-MM-ddTHH:mmZ}" : "..")} " : "")}{Duration.Format(entry.Minutes)} project:{entry.ProjectId?.ToString(CultureInfo.InvariantCulture) ?? "-"} billable:{(entry.IsBillable ? "yes" : "no")} text:{entry.Description.Length}");
}
