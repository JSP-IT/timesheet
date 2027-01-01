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

    /// <summary>The project of Project Management that a new project is taken from. A saved project is linked on its own.</summary>
    public SuiteProject? Source { get; set; }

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
            var customer = customerName is null ? null
                : await CustomerAsync(db, customerName, form.CustomerSource?.Name == customerName ? form.CustomerSource : null, ct);
            var from = "";
            if (project is null)
            {
                project = new Project { Name = name };
                if (form.Source is { } source)
                {
                    await LinkAsync(db, project, source, ct);
                    from = " from:" + Reference(project.SourceApp, project.SourceId);
                }
                db.Projects.Add(project);
            }
            (project.Name, project.Code, project.BillableByDefault, project.IsActive) = (name, code, form.BillableByDefault, form.IsActive);
            project.CustomerId = customer?.Id;
            project.Customer = customer;
            return (() => project.Id, $"active:{(project.IsActive ? "yes" : "no")}{from}");
        }, ct);
    }

    /// <summary>
    /// Opens a project of Project Management here, and gives it with whether it is new. The one that is already linked to it
    /// is given as it is. Otherwise a new one is made, for the customer that <see cref="CustomerOfAsync"/> tells and with a free
    /// code. Two requests at the same moment make one project.
    /// </summary>
    public async Task<(Project Project, bool IsNew)> OpenProjectAsync(Actor actor, SuiteProject source, CancellationToken ct = default)
    {
        RequireAdmin(actor);
        ArgumentNullException.ThrowIfNull(source);
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Nobody is person 0: these requests wait for each other. SQLite has one writer at a time anyway.
            await Constraints.LockPersonAsync(db, 0, ct);
            if (await db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.SourceApp == SuiteProjects.App && p.SourceId == source.Id, ct) is { } linked)
            {
                return (linked, false);
            }
            var project = new Project
            {
                Name = Required(source.Name, 200),
                Code = await FreeCodeAsync(db, Optional(source.Code, 30), ct),
                BillableByDefault = source.Billable,
                Customer = source.Customer is { } customer ? await CustomerOfAsync(db, actor, customer, ct) : null,
            };
            try
            {
                await LinkAsync(db, project, source, ct);
                db.Projects.Add(project);
                await db.SaveChangesAsync(ct);
            }
            catch (Exception e) when (attempt < 5 && (e is DbUpdateException or WorkException { Key: "project_linked" }))
            {
                // An administrator saved the same project, customer or code on a page at the same moment.
                continue;
            }
            Audit.Add(db, actor, clocks.UtcNow, "project.saved", null, string.Create(CultureInfo.InvariantCulture, $"project:{project.Id}"),
                $"active:yes from:{Reference(project.SourceApp, project.SourceId)}");
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (project, true);
        }
    }

    /// <summary>Links a project to one in Project Management. Nothing else of it changes, and its entries stay on it.</summary>
    public Task LinkProjectAsync(Actor actor, int id, SuiteProject source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return SaveAsync(actor, "project", async db =>
        {
            var project = await db.Projects.FindAsync([id], ct) ?? throw new WorkException("not_found");
            var before = Reference(project.SourceApp, project.SourceId);
            await LinkAsync(db, project, source, ct);
            return (() => id, $"{before} → {Reference(project.SourceApp, project.SourceId)}");
        }, ct, "linked");
    }

    public Task UnlinkProjectAsync(Actor actor, int id, CancellationToken ct = default) =>
        SaveAsync(actor, "project", async db =>
        {
            var project = await db.Projects.FindAsync([id], ct) ?? throw new WorkException("not_found");
            var before = Reference(project.SourceApp, project.SourceId);
            (project.SourceApp, project.SourceId, project.SourceTitle, project.SourceUrl) = (null, null, null, null);
            return (() => id, before);
        }, ct, "unlinked");

    public async Task<List<Customer>> CustomersAsync(Actor actor, CancellationToken ct = default)
    {
        RequireAdmin(actor);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Customers.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);
    }

    /// <summary>Links a customer to one in another app. Its name and business ID here stay as they are.</summary>
    public Task LinkCustomerAsync(Actor actor, int id, DirectoryCustomer source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return SaveAsync(actor, "customer", async db =>
        {
            var customer = await db.Customers.FindAsync([id], ct) ?? throw new WorkException("not_found");
            var before = Reference(customer.SourceApp, customer.SourceId);
            Link(customer, source);
            return (() => id, $"{before} → {Reference(customer.SourceApp, customer.SourceId)}");
        }, ct, "linked");
    }

    public Task UnlinkCustomerAsync(Actor actor, int id, CancellationToken ct = default) =>
        SaveAsync(actor, "customer", async db =>
        {
            var customer = await db.Customers.FindAsync([id], ct) ?? throw new WorkException("not_found");
            var before = Reference(customer.SourceApp, customer.SourceId);
            (customer.SourceApp, customer.SourceName, customer.SourceId, customer.SourceTitle, customer.SourceUrl) = (null, null, null, null, null);
            return (() => id, before);
        }, ct, "unlinked");

    /// <summary>
    /// The customer with the name, or a new one. One that was found in another app keeps where it came from, and is not
    /// added again when it is here under another name.
    /// </summary>
    private static async Task<Customer> CustomerAsync(TimesheetDbContext db, string name, DirectoryCustomer? source, CancellationToken ct)
    {
        var customer = await db.Customers.SingleOrDefaultAsync(c => c.Name == name, ct);
        if (customer is null && source is { SourceApp: { } app, Id: { } id })
        {
            customer = await db.Customers.Where(c => c.SourceApp == app && c.SourceId == id && !c.IsDemo).OrderBy(c => c.Id).FirstOrDefaultAsync(ct);
        }
        customer ??= new Customer { Name = name };
        if (source is null || customer.IsDemo)
        {
            return customer;
        }
        if (customer.SourceApp is null)
        {
            Link(customer, source);
            customer.BusinessId ??= source.BusinessId.Length > 0 ? source.BusinessId : null;
        }
        else if (customer.SourceId is null && customer.SourceApp == source.SourceApp && customer.SourceUrl is not null && customer.SourceUrl == source.Url)
        {
            // The same record, copied before the ids were kept.
            Link(customer, source);
        }
        return customer;
    }

    /// <summary>
    /// The customer that is linked to the record. Otherwise the only one with its business ID, when that is not linked to
    /// another record: it is linked to this one, and its name and business ID stay. Otherwise a new one. The name alone never
    /// decides, so a new customer whose name is in use gets a number after it.
    /// </summary>
    private async Task<Customer> CustomerOfAsync(TimesheetDbContext db, Actor actor, DirectoryCustomer source, CancellationToken ct)
    {
        if (await db.Customers.Where(c => c.SourceApp == source.SourceApp && c.SourceId == source.Id && !c.IsDemo).OrderBy(c => c.Id).FirstOrDefaultAsync(ct) is { } linked)
        {
            return linked;
        }
        if (source.BusinessId.Length > 0
            && await db.Customers.Where(c => c.BusinessId == source.BusinessId && !c.IsDemo).OrderBy(c => c.Id).Take(2).ToListAsync(ct) is [var same]
            // One copied from the same app before the ids were kept is not known to be another record.
            && (same.SourceApp is null || (same.SourceApp == source.SourceApp && same.SourceId is null)))
        {
            var before = Reference(same.SourceApp, same.SourceId);
            Link(same, source with { Url = source.Url ?? same.SourceUrl });
            Audit.Add(db, actor, clocks.UtcNow, "customer.linked", null, string.Create(CultureInfo.InvariantCulture, $"customer:{same.Id}"),
                $"{before} → {Reference(same.SourceApp, same.SourceId)}");
            return same;
        }
        var name = Required(source.Name, 200);
        var taken = await db.Customers.Select(c => c.Name).ToHashSetAsync(StringComparer.Ordinal, ct);
        var customer = new Customer { Name = Free(name, n => $" ({n})", 200, taken), BusinessId = source.BusinessId.Length > 0 ? source.BusinessId : null };
        Link(customer, source);
        return customer;
    }

    /// <summary>The code when it is free. Otherwise one made from it, or a running number when there is none.</summary>
    private static async Task<string> FreeCodeAsync(TimesheetDbContext db, string? code, CancellationToken ct)
    {
        var taken = await db.Projects.Where(p => p.Code != null).Select(p => p.Code!).ToHashSetAsync(StringComparer.Ordinal, ct);
        return code is null
            ? Enumerable.Range(1, taken.Count + 1).Select(n => string.Create(CultureInfo.InvariantCulture, $"TS-{n}")).First(c => !taken.Contains(c))
            : Free(code, n => $"-{n}", 30, taken);
    }

    /// <summary>The text when it is free, or else the first free one with a number after it, shortened to fit.</summary>
    private static string Free(string text, Func<string, string> ending, int max, HashSet<string> taken)
    {
        var free = text;
        for (var n = 2; taken.Contains(free); n++)
        {
            var end = ending(n.ToString(CultureInfo.InvariantCulture));
            var length = Math.Min(text.Length, max - end.Length);
            free = text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)].TrimEnd() + end;
        }
        return free;
    }

    private static void Link(Customer customer, DirectoryCustomer source)
    {
        if (source.SourceApp is not null)
        {
            (customer.SourceApp, customer.SourceName, customer.SourceId, customer.SourceTitle, customer.SourceUrl) =
                (source.SourceApp, source.SourceName, source.Id, source.Name, source.Url);
        }
    }

    private static async Task LinkAsync(TimesheetDbContext db, Project project, SuiteProject source, CancellationToken ct)
    {
        if (await db.Projects.AnyAsync(p => p.SourceApp == SuiteProjects.App && p.SourceId == source.Id && p.Id != project.Id, ct))
        {
            throw new WorkException("project_linked");
        }
        (project.SourceApp, project.SourceId, project.SourceTitle, project.SourceUrl) = (SuiteProjects.App, source.Id, source.Name, source.Url);
    }

    /// <summary>The reference for the audit trail, without a name.</summary>
    private static string Reference(string? app, string? id) => app is null ? "-" : $"{app}/{id ?? "?"}";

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

    private async Task SaveAsync(Actor actor, string kind, Func<TimesheetDbContext, Task<(Func<int> Id, string Detail)>> change, CancellationToken ct, string action = "saved")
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
            // Someone took the same name, code, address or project of the other app at the same moment.
            throw new WorkException("conflict");
        }
        Audit.Add(db, actor, clocks.UtcNow, $"{kind}.{action}", kind == "user" ? id() : null,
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
