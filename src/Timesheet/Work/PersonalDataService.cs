using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Timesheet.Data;

namespace Timesheet.Work;

/// <summary>Everything the application keeps about one person, as one JSON file for that person.</summary>
public sealed class PersonalDataService(IDbContextFactory<TimesheetDbContext> dbFactory, ClockService clocks)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        // Finnish letters stay readable. The file is downloaded, never shown inside a page.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The person's own data, or for an administrator anyone's. An export made for someone else goes to the audit trail.</summary>
    public async Task<byte[]> ExportAsync(Actor actor, int userId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var person = userId == actor.UserId || actor.IsAdmin
            ? await db.Users.AsNoTracking().Include(u => u.Memberships).ThenInclude(m => m.Team).SingleOrDefaultAsync(u => u.Id == userId, ct)
            : null;
        if (person is null)
        {
            throw new WorkException("not_found");
        }
        var entries = await db.TimeEntries.AsNoTracking().Include(e => e.Project!.Customer).Where(e => e.UserId == userId)
            .OrderBy(e => e.WorkDate).ThenBy(e => e.StartUtc).ToListAsync(ct);
        var weeks = await db.WeekSheets.AsNoTracking().Include(s => s.Events).Where(s => s.UserId == userId).OrderBy(s => s.Monday).ToListAsync(ct);
        var audit = await db.AuditEntries.AsNoTracking().Where(a => a.SubjectId == userId || a.ActorId == userId).OrderBy(a => a.Id).ToListAsync(ct);
        var data = new
        {
            ExportedUtc = clocks.UtcNow,
            Person = new
            {
                person.Id,
                person.Name,
                person.Email,
                person.Role,
                person.Locale,
                person.TimeZoneId,
                person.IsActive,
                person.CreatedUtc,
                person.LastLoginUtc,
                Teams = person.Memberships.Select(m => new { m.Team.Name, m.IsLead }),
            },
            TimeEntries = entries.Select(e => new
            {
                e.WorkDate,
                e.StartUtc,
                e.EndUtc,
                e.TimeZoneId,
                e.Minutes,
                Customer = e.Project?.Customer?.Name,
                Project = e.Project?.Name,
                e.Description,
                e.IsBillable,
                e.CreatedUtc,
                e.UpdatedUtc,
            }),
            Weeks = weeks.Select(s => new
            {
                s.Monday,
                s.Status,
                s.SubmittedUtc,
                Steps = s.Events.OrderBy(e => e.Id).Select(e => new { e.Utc, e.Kind, By = e.ActorName, e.Note, e.Minutes, e.BillableMinutes }),
            }),
            // Other people's changes are listed without what they were about, unless that was this person.
            AuditTrail = audit.Select(a => new { a.Utc, By = a.ActorName, a.Action, a.Target, Detail = a.SubjectId == userId ? a.Detail : null }),
        };
        if (userId != actor.UserId)
        {
            Audit.Add(db, actor, clocks.UtcNow, "personal_data.exported", userId, $"user:{userId}");
            await db.SaveChangesAsync(ct);
        }
        return JsonSerializer.SerializeToUtf8Bytes(data, Json);
    }
}
