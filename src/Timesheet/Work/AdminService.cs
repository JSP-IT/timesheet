using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Timesheet.Auth;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Suite;

namespace Timesheet.Work;

public sealed class UserForm
{
    public string Name { get; set; } = "";

    public string Email { get; set; } = "";

    public UserRole Role { get; set; }

    public string Locale { get; set; } = "fi";

    public bool IsActive { get; set; } = true;

    /// <summary>A new password, or empty to keep the current one.</summary>
    public string? Password { get; set; }
}

public sealed class TeamForm
{
    public string Name { get; set; } = "";

    public bool IsActive { get; set; } = true;

    public HashSet<int> MemberIds { get; set; } = [];

    public HashSet<int> LeadIds { get; set; } = [];
}

public sealed class ProjectForm
{
    public string Name { get; set; } = "";

    public string? Code { get; set; }

    /// <summary>The customer's name; a new customer is added when no customer has it. Empty for the organisation's own work.</summary>
    public string? CustomerName { get; set; }

    /// <summary>Where the customer was looked up, when it was. Counts only while the name is still the one found there.</summary>
    public DirectoryCustomer? CustomerSource { get; set; }

    public bool BillableByDefault { get; set; }

    public bool IsActive { get; set; } = true;
}

/// <summary>Users, teams, projects, customers and settings. Only administrators change them; everyone may pick an open project.</summary>
public sealed class AdminService(IDbContextFactory<TimesheetDbContext> dbFactory, ClockService clocks, SuiteSettings suite)
{
    public async Task<List<Project>> ProjectsAsync(bool openOnly, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Projects.AsNoTracking().Include(p => p.Customer).Where(p => !openOnly || (p.IsActive && !p.IsDemo))
            .OrderBy(p => p.Customer!.Name).ThenBy(p => p.Name).ToListAsync(ct);
    }

    public async Task<List<User>> UsersAsync(Actor actor, CancellationToken ct = default)
    {
        RequireAdmin(actor);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Users.AsNoTracking().OrderBy(u => u.Name).ToListAsync(ct);
    }

    public async Task<List<Team>> TeamsAsync(Actor actor, CancellationToken ct = default)
    {
        RequireAdmin(actor);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Teams.AsNoTracking().Include(t => t.Members).ThenInclude(m => m.User).OrderBy(t => t.Name).ToListAsync(ct);
    }

    public Task SaveUserAsync(Actor actor, int? id, UserForm form, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(form);
        return SaveAsync(actor, "user", async db =>
        {
            if (!suite.LocalLogin && (id is null || !string.IsNullOrEmpty(form.Password)))
            {
                throw new WorkException("sso_managed");
            }
            var name = Required(form.Name, 100);
            var email = AccountService.NormalizeEmail(form.Email);
            if (email.Length > 255 || !System.Net.Mail.MailAddress.TryCreate(email, out var address) || address.Address != email)
            {
                throw new WorkException("email");
            }
            var user = id is null ? null : await db.Users.FindAsync([id], ct) ?? throw new WorkException("not_found");
            if (user is { IsDemo: true })
            {
                throw new WorkException("demo_user");
            }
            if (await db.Users.AnyAsync(u => u.Email == email && u.Id != id, ct))
            {
                throw new WorkException("email_taken");
            }
            // Someone must always be able to manage the application, so administrators cannot shut themselves out.
            if (user?.Id == actor.UserId && (!form.IsActive || form.Role != UserRole.Admin))
            {
                throw new WorkException("own_account");
            }
            if (user is null)
            {
                user = new User { Name = name, Email = email, CreatedUtc = clocks.UtcNow };
                db.Users.Add(user);
            }
            else if (user.Role != form.Role || user.IsActive != form.IsActive)
            {
                user.SecurityStamp = AccountService.NewToken();
            }
            (user.Name, user.Email, user.Role, user.IsActive) = (name, email, form.Role, form.IsActive);
            user.Locale = Localization.Text.Normalize(form.Locale);
            if (!string.IsNullOrEmpty(form.Password))
            {
                if (!AccountService.IsValidPassword(form.Password))
                {
                    throw new WorkException("password");
                }
                AccountService.SetPassword(user, form.Password);
            }
            return (() => user.Id, $"role:{user.Role} active:{(user.IsActive ? "yes" : "no")}{(string.IsNullOrEmpty(form.Password) ? "" : " password:set")}");
        }, ct);
    }

    public Task SaveTeamAsync(Actor actor, int? id, TeamForm form, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(form);
        return SaveAsync(actor, "team", async db =>
        {
            var name = Required(form.Name, 100);
            var team = id is null ? null : await db.Teams.Include(t => t.Members).SingleOrDefaultAsync(t => t.Id == id, ct) ?? throw new WorkException("not_found");
            if (await db.Teams.AnyAsync(t => t.Name == name && t.Id != id, ct))
            {
                throw new WorkException("name_taken");
            }
            if (team is null)
            {
                team = new Team { Name = name };
                db.Teams.Add(team);
            }
            (team.Name, team.IsActive) = (name, form.IsActive);
            var wanted = form.MemberIds.Union(form.LeadIds).ToList();
            var people = await db.Users.Where(u => wanted.Contains(u.Id)).Select(u => u.Id).ToListAsync(ct);
            team.Members.RemoveAll(m => !people.Contains(m.UserId));
            foreach (var person in people)
            {
                var member = team.Members.Find(m => m.UserId == person);
                if (member is null)
                {
                    member = new TeamMember { UserId = person };
                    team.Members.Add(member);
                }
                member.IsLead = form.LeadIds.Contains(person);
            }
            return (() => team.Id, $"members:{Ids(people)} leads:{Ids(people.Where(form.LeadIds.Contains))} active:{(team.IsActive ? "yes" : "no")}");
        }, ct);
    }

    public Task SaveProjectAsync(Actor actor, int? id, ProjectForm form, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(form);
        return SaveAsync(actor, "project", async db =>
        {
            var name = Required(form.Name, 200);
            var code = Optional(form.Code, 30);
            var customerName = Optional(form.CustomerName, 200);
            var project = id is null ? null : await db.Projects.FindAsync([id], ct) ?? throw new WorkException("not_found");
            if (code is not null && await db.Projects.AnyAsync(p => p.Code == code && p.Id != id, ct))
            {
                throw new WorkException("code_taken");
            }
            Customer? customer = null;
            if (customerName is not null)
            {
                customer = await db.Customers.SingleOrDefaultAsync(c => c.Name == customerName, ct) ?? new Customer { Name = customerName };
                if (form.CustomerSource is { } source && source.Name == customerName && customer is { SourceApp: null, IsDemo: false })
                {
                    (customer.SourceApp, customer.SourceName, customer.SourceUrl) = (source.SourceApp, source.SourceName, source.Url);
                    customer.BusinessId ??= source.BusinessId.Length > 0 ? source.BusinessId : null;
                }
            }
            if (project is null)
            {
                project = new Project { Name = name };
                db.Projects.Add(project);
            }
            (project.Name, project.Code, project.BillableByDefault, project.IsActive) = (name, code, form.BillableByDefault, form.IsActive);
            project.CustomerId = customer?.Id;
            project.Customer = customer;
            return (() => project.Id, $"active:{(project.IsActive ? "yes" : "no")}");
        }, ct);
    }

    /// <summary>The person's own time zone; empty for the organisation's time zone.</summary>
    public async Task SaveOwnTimeZoneAsync(Actor actor, string? timeZoneId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var zone = Zone(timeZoneId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        (await db.Users.SingleAsync(u => u.Id == actor.UserId, ct)).TimeZoneId = zone;
        Audit.Add(db, actor, clocks.UtcNow, "user.time_zone", actor.UserId, string.Create(CultureInfo.InvariantCulture, $"user:{actor.UserId}"), zone);
        await db.SaveChangesAsync(ct);
    }

    public async Task<Settings> SettingsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Settings.AsNoTracking().SingleAsync(ct);
    }

    public Task SaveSettingsAsync(Actor actor, string? organizationName, string? timeZoneId, CancellationToken ct = default) =>
        SaveAsync(actor, "settings", async db =>
        {
            var settings = await db.Settings.SingleAsync(ct);
            settings.OrganizationName = Optional(organizationName, 150) ?? "";
            settings.TimeZoneId = Zone(timeZoneId) ?? throw new WorkException("time_zone");
            return (() => settings.Id, $"time_zone:{settings.TimeZoneId}");
        }, ct);

    /// <summary>A page of the audit trail, the newest first; before is the last id of the page above it.</summary>
    public async Task<List<AuditEntry>> AuditAsync(Actor actor, long? before, int count, CancellationToken ct = default)
    {
        RequireAdmin(actor);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.AuditEntries.AsNoTracking().Where(a => before == null || a.Id < before).OrderByDescending(a => a.Id).Take(count).ToListAsync(ct);
    }

    private static string? Zone(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null
        : ZoneClock.TryFindZone(id.Trim(), out var zone) && zone.HasIanaId ? zone.Id
        : throw new WorkException("time_zone");

    private async Task SaveAsync(Actor actor, string kind, Func<TimesheetDbContext, Task<(Func<int> Id, string Detail)>> change, CancellationToken ct)
    {
        RequireAdmin(actor);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (id, detail) = await change(db);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Someone took the same name, code or address at the same moment.
            throw new WorkException("conflict");
        }
        Audit.Add(db, actor, clocks.UtcNow, kind + ".saved", kind == "user" ? id() : null,
            string.Create(CultureInfo.InvariantCulture, $"{kind}:{id()}"), detail);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static void RequireAdmin(Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!actor.IsAdmin)
        {
            throw new WorkException("forbidden");
        }
    }

    private static string Required(string? value, int max) => Optional(value, max) ?? throw new WorkException("name");

    private static string? Optional(string? value, int max)
    {
        var text = (value ?? "").Trim();
        return text.Length <= max ? (text.Length > 0 ? text : null) : throw new WorkException("name");
    }

    private static string Ids(IEnumerable<int> ids) => string.Join(',', ids.Order().Select(i => i.ToString(CultureInfo.InvariantCulture)));
}
