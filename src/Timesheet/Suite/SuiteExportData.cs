using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Timesheet.Auth;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Localization;

namespace Timesheet.Suite;

/// <summary>The export document of the app (integration contract 1, format timesheet-suite-export 1). docs/api.md describes it.</summary>
public sealed record ExportDocument(int Contract, string App, string Format, int FormatVersion, string AppVersion, DateTime ExportedAt,
    IReadOnlyList<ExportUser> Users, ExportData Data, IReadOnlyDictionary<string, int> Counts);

public sealed record ExportUser(string Ref, string Email, string Name, bool Active, ExportPrefs Prefs);

public sealed record ExportPrefs(string? Locale = null, string? TimeZone = null);

public sealed record ExportData(ExportSettings Settings, IReadOnlyList<ExportTeam> Teams, IReadOnlyList<ExportCustomer> Customers, IReadOnlyList<ExportProject> Projects,
    IReadOnlyList<ExportEntry> Entries, IReadOnlyList<ExportWeek> Weeks, IReadOnlyList<ExportAudit> Audit);

public sealed record ExportSettings(string OrganizationName, string TimeZone);

public sealed record ExportTeam(int Id, Guid Uid, string Name, bool Active, IReadOnlyList<ExportMember> Members);

public sealed record ExportMember(string User, bool Lead);

public sealed record ExportCustomer(int Id, Guid Uid, string Name, string? BusinessId, bool Active, string? SourceApp, string? SourceName, string? SourceUrl,
    string? SourceId = null, string? SourceTitle = null);

public sealed record ExportProject(int Id, Guid Uid, string Name, string? Code, int? CustomerId, bool BillableByDefault, bool Active,
    string? SourceApp = null, string? SourceId = null, string? SourceTitle = null, string? SourceUrl = null);

public sealed record ExportEntry(int Id, Guid Uid, string User, DateOnly Date, DateTime? Start, DateTime? End, int Minutes, string TimeZone, int? ProjectId,
    string Description, bool Billable, DateTime CreatedAt, DateTime UpdatedAt, int Version);

public sealed record ExportWeek(int Id, Guid Uid, string User, DateOnly Monday, WeekStatus Status, DateTime? SubmittedAt, int Version, IReadOnlyList<ExportStep> Steps);

public sealed record ExportStep(int Id, DateTime At, string? Actor, string ActorName, WeekEventKind Kind, string? Note, int Minutes, int BillableMinutes);

public sealed record ExportAudit(long Id, DateTime At, string? Actor, string ActorName, string Action, string? Subject, string? Target, string? Detail);

/// <summary>A document that cannot be imported; the message tells why, in English.</summary>
public sealed class InvalidDocumentException(string message) : Exception(message);

/// <summary>The result of an import: refused because of the app's own records (<see cref="Blocking"/>), or done.</summary>
public sealed record ImportOutcome(IReadOnlyDictionary<string, int> Blocking, int UsersMatched = 0, int UsersCreated = 0);

/// <summary>
/// Reads and writes everything the organisation has in the app. Example data, passwords, sessions and single sign-on
/// subjects are never in a document. Records keep their ids, but people do not: they are matched by email address.
/// </summary>
public static partial class SuiteExportData
{
    public const string Format = "timesheet-suite-export";
    public const int FormatVersion = 1;

    /// <summary>Steps of the audit trail that are about this installation (exports, imports, example data) and stay in it.</summary>
    public const string InstallationActions = "suite.";

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // A missing or null value that must be there is an error, not a zero.
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    public static async Task<ExportDocument> ExportAsync(TimesheetDbContext db, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        // One transaction, so that a change made meanwhile is either wholly in the document or not at all.
        await using var tx = await db.Database.BeginTransactionAsync(db.Database.IsNpgsql() ? System.Data.IsolationLevel.RepeatableRead : System.Data.IsolationLevel.Serializable, ct);
        var users = await db.Users.AsNoTracking().Where(u => !u.IsDemo).OrderBy(u => u.Id).ToListAsync(ct);
        var known = users.Select(u => u.Id).ToHashSet();
        string Ref(int id) => string.Create(CultureInfo.InvariantCulture, $"u{id}");
        string? Known(int? id) => id is { } i && known.Contains(i) ? Ref(i) : null;
        string People(string number) => int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? Ref(id) : number;

        var settings = await db.Settings.AsNoTracking().SingleAsync(ct);
        var teams = await db.Teams.AsNoTracking().Include(t => t.Members).Where(t => !t.IsDemo).OrderBy(t => t.Id).ToListAsync(ct);
        var customers = await db.Customers.AsNoTracking().Where(c => !c.IsDemo).OrderBy(c => c.Id).ToListAsync(ct);
        var projects = await db.Projects.AsNoTracking().Include(p => p.Customer).Where(p => !p.IsDemo).OrderBy(p => p.Id).ToListAsync(ct);
        var entries = await db.TimeEntries.AsNoTracking().Include(e => e.Project).Where(e => !e.IsDemo && !e.User.IsDemo).OrderBy(e => e.Id).ToListAsync(ct);
        var weeks = await db.WeekSheets.AsNoTracking().Include(s => s.Events).Where(s => !s.IsDemo && !s.User.IsDemo).OrderBy(s => s.Id).ToListAsync(ct);
        var audit = await db.AuditEntries.AsNoTracking().Where(a => !a.IsDemo && !a.Action.StartsWith(InstallationActions)).OrderBy(a => a.Id).ToListAsync(ct);
        await tx.CommitAsync(ct);

        var data = new ExportData(
            new(settings.OrganizationName, settings.TimeZoneId),
            [.. teams.Select(t => new ExportTeam(t.Id, t.Uid, t.Name, t.IsActive,
                [.. t.Members.Where(m => known.Contains(m.UserId)).OrderBy(m => m.UserId).Select(m => new ExportMember(Ref(m.UserId), m.IsLead))]))],
            [.. customers.Select(c => new ExportCustomer(c.Id, c.Uid, c.Name, c.BusinessId, c.IsActive, c.SourceApp, c.SourceName, c.SourceUrl, c.SourceId, c.SourceTitle))],
            [.. projects.Select(p => new ExportProject(p.Id, p.Uid, p.Name, p.Code, p.Customer is { IsDemo: false } c ? c.Id : null, p.BillableByDefault, p.IsActive,
                p.SourceApp, p.SourceId, p.SourceTitle, p.SourceUrl))],
            [.. entries.Select(e => new ExportEntry(e.Id, e.Uid, Ref(e.UserId), e.WorkDate, e.StartUtc, e.EndUtc, e.Minutes, e.TimeZoneId,
                e.Project is { IsDemo: false } p ? p.Id : null, e.Description, e.IsBillable, e.CreatedUtc, e.UpdatedUtc, e.Version))],
            [.. weeks.Select(s => new ExportWeek(s.Id, s.Uid, Ref(s.UserId), s.Monday, s.Status, s.SubmittedUtc, s.Version,
                [.. s.Events.OrderBy(e => e.Id).Select(e => new ExportStep(e.Id, e.Utc, Known(e.ActorId), e.ActorName, e.Kind, e.Note, e.Minutes, e.BillableMinutes))]))],
            [.. audit.Select(a => new ExportAudit(a.Id, a.Utc, Known(a.ActorId), a.ActorName, a.Action, Known(a.SubjectId),
                MapPeople(a.Action, a.Target, a.Detail, People).Target, MapPeople(a.Action, a.Target, a.Detail, People).Detail))]);
        var version = typeof(SuiteExportData).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        return new(1, SuiteSettings.App, Format, FormatVersion, version, utcNow,
            [.. users.Select(u => new ExportUser(Ref(u.Id), u.Email, u.Name, u.IsActive, new(u.Locale, u.TimeZoneId)))], data, Counts(data));
    }

    /// <summary>The organisation's own records that would be in the way of an import, by kind. Empty when there are none.</summary>
    public static async Task<Dictionary<string, int>> BlockingAsync(TimesheetDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var counts = new Dictionary<string, int>
        {
            ["teams"] = await db.Teams.CountAsync(t => !t.IsDemo, ct),
            ["customers"] = await db.Customers.CountAsync(c => !c.IsDemo, ct),
            ["projects"] = await db.Projects.CountAsync(p => !p.IsDemo, ct),
            ["entries"] = await db.TimeEntries.CountAsync(e => !e.IsDemo && !e.User.IsDemo, ct),
            ["weeks"] = await db.WeekSheets.CountAsync(s => !s.IsDemo && !s.User.IsDemo, ct),
        };
        return counts.Where(c => c.Value > 0).ToDictionary();
    }

    public static Dictionary<string, int> Counts(ExportData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return new()
        {
            ["teams"] = data.Teams.Count,
            ["customers"] = data.Customers.Count,
            ["projects"] = data.Projects.Count,
            ["entries"] = data.Entries.Count,
            ["weeks"] = data.Weeks.Count,
        };
    }

    /// <summary>Refuses a null in place of a row, which the JSON reader lets through.</summary>
    public static void RequireRows(IReadOnlyList<ExportUser> users, ExportData data)
    {
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(data);
        IEnumerable<object?>[] lists = [users, data.Teams, data.Customers, data.Projects, data.Entries, data.Weeks, data.Audit];
        Check(!lists.Any(l => l.Contains(null)), "A list has a null");
        Check(!data.Teams.Any(t => t.Members.Contains(null!)) && !data.Weeks.Any(w => w.Steps.Contains(null!)), "A list has a null");
    }

    /// <summary>
    /// Checks the whole document before anything is written: ids, references, lengths, and the rules that the pages and
    /// the database keep, such as entries that do not overlap.
    /// </summary>
    public static void Validate(IReadOnlyList<ExportUser> users, ExportData data)
    {
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(data);
        var refs = new HashSet<string>(StringComparer.Ordinal);
        var emails = new HashSet<string>(StringComparer.Ordinal);
        foreach (var user in users)
        {
            var email = AccountService.NormalizeEmail(user.Email);
            Check(user.Ref.Length is > 0 and <= 40 && refs.Add(user.Ref), "users: every ref must be there once");
            Check(email.Length is > 0 and <= 255 && System.Net.Mail.MailAddress.TryCreate(email, out var address) && address.Address == email && emails.Add(email),
                $"user {user.Ref}: email must be an address, and there once");
            Check(Fits(user.Name, 1, 100) && (user.Prefs.Locale is null || Text.Languages.Contains(user.Prefs.Locale)) && (user.Prefs.TimeZone is null || Zone(user.Prefs.TimeZone)),
                $"user {user.Ref}: name, locale or timeZone is not valid");
        }
        Check(Fits(data.Settings.OrganizationName, 0, 150) && Zone(data.Settings.TimeZone), "settings: organizationName or timeZone is not valid");

        Unique("teams", data.Teams.Select(t => (t.Id, t.Uid)));
        foreach (var team in data.Teams)
        {
            Check(Fits(team.Name, 1, 100), $"team {team.Id}: name is not valid");
            Check(team.Members.All(m => refs.Contains(m.User)) && team.Members.DistinctBy(m => m.User).Count() == team.Members.Count, $"team {team.Id}: a member is unknown or there twice");
        }
        Check(data.Teams.DistinctBy(t => t.Name).Count() == data.Teams.Count, "teams: two have the same name");

        Unique("customers", data.Customers.Select(c => (c.Id, c.Uid)));
        foreach (var c in data.Customers)
        {
            Check(Fits(c.Name, 1, 200) && Fits(c.BusinessId, 0, 50) && Fits(c.SourceApp, 0, 40) && Fits(c.SourceName, 0, 200), $"customer {c.Id}: a text is empty or too long");
            Check(c.SourceUrl is null || (c.SourceUrl.Length <= 500 && IsHttpUrl(c.SourceUrl)), $"customer {c.Id}: sourceUrl must be an http or https address");
            // Documents from version 0.2.0 or earlier have no sourceId.
            Check(Fits(c.SourceTitle, 0, 200) && (c.SourceId is null || (SuiteIds.IsId(c.SourceId) && SuiteIds.IsApp(c.SourceApp))), $"customer {c.Id}: sourceId or sourceTitle is not valid");
        }
        Check(data.Customers.DistinctBy(c => c.Name).Count() == data.Customers.Count, "customers: two have the same name");

        Unique("projects", data.Projects.Select(p => (p.Id, p.Uid)));
        var customers = data.Customers.Select(c => c.Id).ToHashSet();
        foreach (var p in data.Projects)
        {
            Check(Fits(p.Name, 1, 200) && Fits(p.Code, 1, 30), $"project {p.Id}: name or code is not valid");
            Check(p.CustomerId is not { } customer || customers.Contains(customer), $"project {p.Id}: customerId is unknown");
            Check(p.SourceApp is null ? p.SourceId is null && p.SourceTitle is null && p.SourceUrl is null : SuiteIds.IsApp(p.SourceApp) && SuiteIds.IsId(p.SourceId) && Fits(p.SourceTitle, 0, 200),
                $"project {p.Id}: sourceApp, sourceId or sourceTitle is not valid");
            Check(p.SourceUrl is null || (p.SourceUrl.Length <= 500 && IsHttpUrl(p.SourceUrl)), $"project {p.Id}: sourceUrl must be an http or https address");
        }
        var links = data.Projects.Where(p => p.SourceApp is not null).Select(p => (p.SourceApp, p.SourceId)).ToList();
        Check(links.Distinct().Count() == links.Count, "projects: two are linked to the same project");
        var codes = data.Projects.Select(p => p.Code).OfType<string>().ToList();
        Check(codes.Distinct().Count() == codes.Count, "projects: two have the same code");

        ValidateEntries(data, refs);
        ValidateWeeks(data, refs);
        Check(data.Audit.All(a => a.Id > 0) && data.Audit.DistinctBy(a => a.Id).Count() == data.Audit.Count, "audit: every id must be there once");
        foreach (var a in data.Audit)
        {
            Check(Fits(a.ActorName, 1, 100) && a.Action.Length <= 40 && ActionPattern().IsMatch(a.Action) && Fits(a.Target, 0, 60) && Fits(a.Detail, 0, AuditEntry.DetailMaxLength),
                $"audit {a.Id}: a text is not valid");
            Check(Utc(a.At) && (a.Actor is null || refs.Contains(a.Actor)) && (a.Subject is null || refs.Contains(a.Subject)), $"audit {a.Id}: at, actor or subject is not valid");
        }
    }

    private static void ValidateEntries(ExportData data, HashSet<string> refs)
    {
        Unique("entries", data.Entries.Select(e => (e.Id, e.Uid)));
        var projects = data.Projects.Select(p => p.Id).ToHashSet();
        foreach (var e in data.Entries)
        {
            Check(refs.Contains(e.User) && (e.ProjectId is not { } project || projects.Contains(project)), $"entry {e.Id}: user or projectId is unknown");
            Check(Fits(e.Description, 0, TimeEntry.DescriptionMaxLength) && e.Version > 0 && Utc(e.CreatedAt) && Utc(e.UpdatedAt), $"entry {e.Id}: a detail is not valid");
            Check(ZoneClock.TryFindZone(e.TimeZone, out var zone) && e.TimeZone.Length <= 64, $"entry {e.Id}: timeZone is not known");
            if (e.Start is not { } start)
            {
                Check(e.End is null && e.Minutes is > 0 and <= WorkInterval.MaxMinutes, $"entry {e.Id}: minutes must be 1 to {WorkInterval.MaxMinutes}, without an end");
                continue;
            }
            Check(Utc(start) && (e.End is not { } end || (Utc(end) && end > start)) && e.Minutes == new WorkInterval(start, e.End).Minutes && e.Minutes <= WorkInterval.MaxMinutes,
                $"entry {e.Id}: start, end and minutes do not fit together");
            Check(e.End is null || e.Minutes > 0, $"entry {e.Id}: shorter than a minute");
            Check(DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(start, zone)) == e.Date, $"entry {e.Id}: date is not the date of the start in timeZone");
        }
        foreach (var person in data.Entries.Where(e => e.Start is not null).GroupBy(e => e.User))
        {
            // A running timer has no end, so it overlaps everything after it, a second timer too.
            foreach (var (before, after) in person.OrderBy(e => e.Start).ThenBy(e => e.Id).Zip(person.OrderBy(e => e.Start).ThenBy(e => e.Id).Skip(1)))
            {
                Check(before.End is { } end && end <= after.Start, $"entry {after.Id}: overlaps entry {before.Id}");
            }
        }
    }

    private static void ValidateWeeks(ExportData data, HashSet<string> refs)
    {
        Unique("weeks", data.Weeks.Select(w => (w.Id, w.Uid)));
        Check(data.Weeks.DistinctBy(w => (w.User, w.Monday)).Count() == data.Weeks.Count, "weeks: a person has the same week twice");
        var steps = data.Weeks.SelectMany(w => w.Steps).ToList();
        Check(steps.All(s => s.Id > 0) && steps.DistinctBy(s => s.Id).Count() == steps.Count, "weeks: every step id must be there once");
        var running = data.Entries.Where(e => e.Start is not null && e.End is null).Select(e => (e.User, IsoWeek.Of(e.Date).Monday)).ToHashSet();
        foreach (var w in data.Weeks)
        {
            Check(refs.Contains(w.User) && w.Monday.DayOfWeek == DayOfWeek.Monday && w.Version > 0, $"week {w.Id}: user, monday or version is not valid");
            foreach (var s in w.Steps)
            {
                Check(Utc(s.At) && (s.Actor is null || refs.Contains(s.Actor)) && Fits(s.ActorName, 1, 100) && Fits(s.Note, 0, WeekSheet.NoteMaxLength)
                    && s.Minutes >= 0 && s.BillableMinutes >= 0 && s.BillableMinutes <= s.Minutes, $"week {w.Id}: step {s.Id} is not valid");
            }
            WeekStatus? expected = w.Steps.OrderBy(s => s.Id).LastOrDefault()?.Kind switch
            {
                WeekEventKind.Submitted => WeekStatus.Submitted,
                WeekEventKind.Withdrawn => WeekStatus.Open,
                WeekEventKind.Approved => WeekStatus.Approved,
                WeekEventKind.Returned or WeekEventKind.Reopened => WeekStatus.Returned,
                _ => null,
            };
            var locked = w.Status is WeekStatus.Submitted or WeekStatus.Approved;
            Check(w.Status == expected && (w.SubmittedAt is { } at ? Utc(at) : !locked), $"week {w.Id}: status does not follow from the steps");
            Check(!locked || !running.Contains((w.User, w.Monday)), $"week {w.Id}: a timer runs in a submitted week");
        }
    }

    /// <summary>
    /// Writes a document that has passed <see cref="Validate"/> in one transaction, after removing the example data.
    /// Refuses, with the counts, when the organisation already has records here.
    /// </summary>
    public static async Task<ImportOutcome> ImportAsync(TimesheetDbContext db, IReadOnlyList<ExportUser> users, ExportData data, string exportId, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(data);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Constraints.LockPersonAsync(db, 0, ct);
        var blocking = await BlockingAsync(db, ct);
        if (blocking.Count > 0)
        {
            return new(blocking);
        }
        await DemoData.RemoveAsync(db, ct);

        var emails = users.Select(u => AccountService.NormalizeEmail(u.Email)).ToList();
        var existing = await db.Users.ToDictionaryAsync(u => u.Email, ct);
        var people = new Dictionary<string, User>(StringComparer.Ordinal);
        foreach (var (user, email) in users.Zip(emails))
        {
            if (!existing.TryGetValue(email, out var local))
            {
                // The lowest role, until single sign-on or an administrator gives another.
                local = new User { Name = user.Name, Email = email, IsActive = user.Active, Locale = Text.Normalize(user.Prefs.Locale ?? "fi"), TimeZoneId = user.Prefs.TimeZone, CreatedUtc = utcNow };
                db.Users.Add(local);
            }
            people[user.Ref] = local;
        }
        var settings = await db.Settings.SingleAsync(ct);
        (settings.OrganizationName, settings.TimeZoneId, settings.LastImportId) = (data.Settings.OrganizationName, data.Settings.TimeZone, exportId);
        await db.SaveChangesAsync(ct);
        int? Person(string? reference) => reference is null ? null : people[reference].Id;
        string Number(string reference) => people.TryGetValue(reference, out var user) ? user.Id.ToString(CultureInfo.InvariantCulture) : reference;

        db.Teams.AddRange(data.Teams.Select(t => new Team
        {
            Id = t.Id,
            Uid = t.Uid,
            Name = t.Name,
            IsActive = t.Active,
            Members = [.. t.Members.Select(m => new TeamMember { UserId = people[m.User].Id, IsLead = m.Lead })],
        }));
        db.Customers.AddRange(data.Customers.Select(c => new Customer
        {
            Id = c.Id,
            Uid = c.Uid,
            Name = c.Name,
            BusinessId = c.BusinessId,
            IsActive = c.Active,
            SourceApp = c.SourceApp,
            SourceName = c.SourceName,
            SourceUrl = c.SourceUrl,
            SourceId = c.SourceId,
            SourceTitle = c.SourceTitle,
        }));
        db.Projects.AddRange(data.Projects.Select(p => new Project
        {
            Id = p.Id,
            Uid = p.Uid,
            Name = p.Name,
            Code = p.Code,
            CustomerId = p.CustomerId,
            BillableByDefault = p.BillableByDefault,
            IsActive = p.Active,
            SourceApp = p.SourceApp,
            SourceId = p.SourceId,
            SourceTitle = p.SourceTitle,
            SourceUrl = p.SourceUrl,
        }));
        db.TimeEntries.AddRange(data.Entries.Select(e => new TimeEntry
        {
            Id = e.Id,
            Uid = e.Uid,
            UserId = people[e.User].Id,
            WorkDate = e.Date,
            StartUtc = e.Start,
            EndUtc = e.End,
            Minutes = e.Minutes,
            TimeZoneId = e.TimeZone,
            ProjectId = e.ProjectId,
            Description = e.Description,
            IsBillable = e.Billable,
            CreatedUtc = e.CreatedAt,
            UpdatedUtc = e.UpdatedAt,
            Version = e.Version,
        }));
        // The entries first: the database takes no new ones into a submitted week.
        await db.SaveChangesAsync(ct);
        db.WeekSheets.AddRange(data.Weeks.Select(w => new WeekSheet
        {
            Id = w.Id,
            Uid = w.Uid,
            UserId = people[w.User].Id,
            Monday = w.Monday,
            Status = w.Status,
            SubmittedUtc = w.SubmittedAt,
            Version = w.Version,
            Events =
            [
                .. w.Steps.Select(s => new WeekEvent
                {
                    Id = s.Id,
                    Utc = s.At,
                    ActorId = Person(s.Actor),
                    ActorName = s.ActorName,
                    Kind = s.Kind,
                    Note = s.Note,
                    Minutes = s.Minutes,
                    BillableMinutes = s.BillableMinutes,
                }),
            ],
        }));

        // The few steps of this installation so far, such as the first sign-in, go after the imported trail.
        var here = await db.AuditEntries.AsNoTracking().OrderBy(a => a.Id).ToListAsync(ct);
        await db.AuditEntries.ExecuteDeleteAsync(ct);
        db.AuditEntries.AddRange(data.Audit.Select(a =>
        {
            var (target, detail) = MapPeople(a.Action, a.Target, a.Detail, Number);
            return new AuditEntry { Id = a.Id, Utc = a.At, ActorId = Person(a.Actor), ActorName = a.ActorName, Action = a.Action, SubjectId = Person(a.Subject), Target = target, Detail = detail };
        }));
        await db.SaveChangesAsync(ct);
        if (db.Database.IsNpgsql())
        {
            // PostgreSQL does not count the given ids; SQLite does.
            foreach (var table in new[] { "Teams", "Customers", "Projects", "TimeEntries", "WeekSheets", "WeekEvents", "AuditEntries" })
            {
#pragma warning disable EF1002 // The names are the constants above.
                await db.Database.ExecuteSqlRawAsync(
                    $"""SELECT setval(s, GREATEST(nextval(s), (SELECT COALESCE(MAX("Id"), 1) FROM "{table}"))) FROM pg_get_serial_sequence('"{table}"', 'Id') AS s""", ct);
#pragma warning restore EF1002
            }
        }
        foreach (var row in here)
        {
            row.Id = 0;
            db.AuditEntries.Add(row);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        var matched = emails.Count(existing.ContainsKey);
        return new(blocking, matched, users.Count - matched);
    }

    /// <summary>
    /// The people's numbers in a step of the audit trail ("user:12", and "members:1,2 leads:3" of a team) changed to the
    /// document's refs or back, because people get new numbers in another installation.
    /// </summary>
    private static (string? Target, string? Detail) MapPeople(string action, string? target, string? detail, Func<string, string> map)
    {
        string? Map(string? text) => text is null ? null : PeoplePattern().Replace(text, m => m.Groups[1].Value + string.Join(',', m.Groups[2].Value.Split(',').Select(map)));
        return (Map(target), action == "team.saved" ? Map(detail) : detail);
    }

    private static void Unique(string kind, IEnumerable<(int Id, Guid Uid)> rows)
    {
        var (ids, uids) = (new HashSet<int>(), new HashSet<Guid>());
        foreach (var (id, uid) in rows)
        {
            Check(id > 0 && ids.Add(id) && uid != Guid.Empty && uids.Add(uid), $"{kind}: every id and uid must be there once");
        }
    }

    private static bool Fits(string? text, int min, int max) => text is null || (text.Length >= min && text.Length <= max && !text.Contains('\0', StringComparison.Ordinal));

    private static bool Zone(string id) => id.Length <= 64 && ZoneClock.TryFindZone(id, out var zone) && zone.HasIanaId;

    private static bool Utc(DateTime time) => time.Kind == DateTimeKind.Utc;

    internal static bool IsHttpUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static void Check(bool valid, string problem)
    {
        if (!valid)
        {
            throw new InvalidDocumentException(problem + ".");
        }
    }

    [GeneratedRegex(@"(?<![\w.])((?:user|members|leads):)([\w,]+)")]
    private static partial Regex PeoplePattern();

    [GeneratedRegex("^[a-z_]+\\.[a-z_]+$")]
    private static partial Regex ActionPattern();
}
