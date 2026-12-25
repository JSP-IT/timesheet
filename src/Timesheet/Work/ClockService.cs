using Microsoft.EntityFrameworkCore;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;

namespace Timesheet.Work;

/// <summary>The clock of a person: their own time zone, or the organisation's.</summary>
public sealed class ClockService(IDbContextFactory<TimesheetDbContext> dbFactory, TimeProvider time)
{
    public DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    public ZoneClock In(TimeZoneInfo zone) => new(zone, time);

    public async Task<ZoneClock> ForAsync(Actor actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await ForAsync(db, await db.Users.AsNoTracking().SingleAsync(u => u.Id == actor.UserId, ct), ct);
    }

    public async Task<ZoneClock> ForAsync(TimesheetDbContext db, User user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(user);
        if (ZoneClock.TryFindZone(user.TimeZoneId, out var own))
        {
            return new(own, time);
        }
        var id = await db.Settings.Select(s => s.TimeZoneId).SingleAsync(ct);
        return new(ZoneClock.TryFindZone(id, out var zone) ? zone : TimeZoneInfo.Utc, time);
    }
}
