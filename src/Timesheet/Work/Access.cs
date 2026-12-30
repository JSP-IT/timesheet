using Microsoft.EntityFrameworkCore;
using Timesheet.Data;
using Timesheet.Domain;

namespace Timesheet.Work;

/// <summary>A signed-in person who does something.</summary>
public sealed record Actor(int UserId, UserRole Role, string Name)
{
    public bool IsAdmin => Role == UserRole.Admin;

    public static Actor For(User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new(user.Id, user.Role, user.Name);
    }
}

/// <summary>A refused action. Each key has a translation "error.{key}".</summary>
public sealed class WorkException(string key) : Exception($"Refused: {key}")
{
    public string Key { get; } = key;
}

/// <summary>Who may see and approve whose time. Every service asks here, on the server, for every action.</summary>
public static class Access
{
    /// <summary>
    /// The people whose time the actor may see: themselves; a supervisor also the members of the active teams they lead;
    /// an administrator everyone.
    /// </summary>
    public static IQueryable<User> VisiblePeople(TimesheetDbContext db, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.IsAdmin)
        {
            return db.Users;
        }
        var me = actor.UserId;
        return actor.Role < UserRole.Supervisor
            ? db.Users.Where(u => u.Id == me)
            : db.Users.Where(u => u.Id == me
                || u.Memberships.Any(m => m.Team.IsActive && m.Team.Members.Any(lead => lead.UserId == me && lead.IsLead)));
    }

    /// <summary>
    /// The people whose approved time the actor may give to other apps: an administrator everyone's; a supervisor that of
    /// the active teams they lead, themselves among them. Empty for others, and for a supervisor who leads no team.
    /// </summary>
    public static IQueryable<User> TeamPeople(TimesheetDbContext db, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(actor);
        var me = actor.UserId;
        return actor.IsAdmin ? db.Users
            : actor.Role < UserRole.Supervisor ? db.Users.Where(u => false)
            : db.Users.Where(u => u.Memberships.Any(m => m.Team.IsActive && m.Team.Members.Any(lead => lead.UserId == me && lead.IsLead)));
    }

    /// <summary>Refuses a person the actor may not see, with the same answer as for one that does not exist.</summary>
    public static async Task<User> RequireVisibleAsync(TimesheetDbContext db, Actor actor, int userId, CancellationToken ct) =>
        await VisiblePeople(db, actor).AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, ct) ?? throw new WorkException("not_found");

    /// <summary>Refuses unless the actor may decide on the person's weeks. Nobody decides on their own.</summary>
    public static async Task<User> RequireApproverAsync(TimesheetDbContext db, Actor actor, int userId, CancellationToken ct)
    {
        var user = await RequireVisibleAsync(db, actor, userId, ct);
        return userId != actor.UserId ? user : throw new WorkException("own_week");
    }
}

/// <summary>Adds entries to the audit trail, in the same save as the change they describe.</summary>
public static class Audit
{
    public const string EntryCreated = "entry.created";
    public const string EntryUpdated = "entry.updated";
    public const string EntryDeleted = "entry.deleted";

    public static void Add(TimesheetDbContext db, Actor actor, DateTime utc, string action, int? subjectId, string target, string? detail = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(actor);
        db.AuditEntries.Add(new AuditEntry
        {
            Utc = utc,
            ActorId = actor.UserId,
            ActorName = actor.Name,
            Action = action,
            SubjectId = subjectId,
            Target = target,
            Detail = detail is { Length: > AuditEntry.DetailMaxLength } ? detail[..AuditEntry.DetailMaxLength] : detail,
        });
    }
}
