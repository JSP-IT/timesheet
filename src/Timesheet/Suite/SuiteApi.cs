using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Timesheet.Auth;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Localization;
using Timesheet.Work;

namespace Timesheet.Suite;

/// <summary>One number on the dashboard.</summary>
public sealed record SummaryItem(string Id, string Label, int Value, string Tone, string Url);

public sealed record SummaryResponse(int Contract, string App, IReadOnlyList<SummaryItem> Items);

/// <summary>One item of the dashboard's "Today" feed or of the agenda. It is the person's own, or waits for them, when Mine is true.</summary>
public sealed record FeedItem(string Id, string Kind, string Time, bool AllDay, string Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail, string Tone, string Url, bool Mine);

public sealed record FeedResponse(int Contract, string App, string Date, IReadOnlyList<FeedItem> Items);

public sealed record AgendaResponse(int Contract, string App, string From, string To, IReadOnlyList<FeedItem> Items);

public sealed record NotificationKind(string Id, string Label);

public sealed record NotificationItem(string Id, string Kind, string Severity, string Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail, string Time, string Url);

public sealed record NotificationsResponse(int Contract, string App, IReadOnlyList<NotificationKind> Kinds, IReadOnlyList<NotificationItem> Items);

/// <summary>A person whose access token passed every check, and the language of the answer.</summary>
public sealed record SuiteCaller(User User, string Language)
{
    public Actor Actor => Actor.For(User);

    public string T(string key, params object?[] args) => args.Length == 0 ? Text.Get(Language, key) : Text.Format(Language, key, args);
}

/// <summary>
/// The endpoints that the dashboard of JSP-IT Business Suite reads (integration contract 1), with the person's own access
/// token.
/// </summary>
public static partial class SuiteApi
{
    public const int MaxFeedItems = 50;
    public const int MaxAgendaItems = 500;
    public const int MaxNotifications = 100;

    /// <summary>The longest period of the agenda, from the first day to the last.</summary>
    public const int MaxAgendaDays = 92;

    /// <summary>How far back weeks that were never submitted are reminded about.</summary>
    public const int WeeksBack = 26;

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/suite/summary", (HttpContext http, SuiteReader reader, CancellationToken ct) =>
            RunAsync(http, admin: null, async caller => Results.Json(new SummaryResponse(1, SuiteSettings.App, await reader.SummaryAsync(caller, ct))))).AllowAnonymous();

        app.MapGet("/api/suite/feed", (HttpContext http, SuiteReader reader, ClockService clocks, string? date, string? tz, CancellationToken ct) =>
            RunAsync(http, admin: null, async caller =>
            {
                if (await ZoneAsync(clocks, caller, tz, ct) is not { } clock)
                {
                    return Invalid(caller, ZoneProblem);
                }
                var day = clock.Today;
                if (!string.IsNullOrEmpty(date) && !TryGetDay(date, out day))
                {
                    return Invalid(caller, "date must be a date in the form YYYY-MM-DD.");
                }
                return Results.Json(new FeedResponse(1, SuiteSettings.App, Day(day), await reader.FeedAsync(caller, day, clock, ct)));
            })).AllowAnonymous();

        // Any other scope is the same as none.
        app.MapGet("/api/suite/agenda", (HttpContext http, SuiteReader reader, ClockService clocks, string? from, string? to, string? tz, string? scope, CancellationToken ct) =>
            RunAsync(http, admin: null, async caller =>
            {
                if (await ZoneAsync(clocks, caller, tz, ct) is not { } clock)
                {
                    return Invalid(caller, ZoneProblem);
                }
                return TryGetDay(from, out var first) && TryGetDay(to, out var last) && last >= first && last.DayNumber - first.DayNumber <= MaxAgendaDays
                    ? Results.Json(new AgendaResponse(1, SuiteSettings.App, Day(first), Day(last), await reader.AgendaAsync(caller, first, last, clock, scope == "all", ct)))
                    : Invalid(caller, "from and to must be dates in the form YYYY-MM-DD, in this order and at most 92 days apart.");
            })).AllowAnonymous();

        app.MapGet("/api/suite/notifications", (HttpContext http, SuiteReader reader, ClockService clocks, string? since, CancellationToken ct) =>
            RunAsync(http, admin: null, async caller => TryGetSince(since, clocks.UtcNow, out var from)
                ? Results.Json(new NotificationsResponse(1, SuiteSettings.App, SuiteReader.Kinds(caller), await reader.NotificationsAsync(caller, from, ct)))
                : Invalid(caller, "since must be an RFC 3339 date and time with an offset, such as 2026-11-12T08:00:00Z."))).AllowAnonymous();
    }

    private static bool TryGetDay(string? text, out DateOnly day) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Any other address under /api answers a plain 404, not a page.</summary>
    public static void MapUnknown(IEndpointRouteBuilder app) =>
        app.Map("/api/{**path}", (HttpContext http) =>
        {
            if (http.Features.Get<IStatusCodePagesFeature>() is { } pages)
            {
                pages.Enabled = false;
            }
            return Results.NotFound();
        }).AllowAnonymous();

    public const string ZoneProblem = "tz must be an IANA time zone, such as Europe/Helsinki.";

    /// <summary>
    /// The checks of every suite endpoint: 404 when single sign-on is off, 401 for a missing or invalid access token, 503
    /// when the provider cannot be reached, and 403 for a person without a role or with a closed account. The role comes
    /// from the token, and a new user may be created. With <paramref name="admin"/>, the key of the refusal, only
    /// administrators pass.
    /// </summary>
    internal static async Task<IResult> RunAsync(HttpContext http, string? admin, Func<SuiteCaller, Task<IResult>> answer)
    {
        if (http.Features.Get<IStatusCodePagesFeature>() is { } pages)
        {
            pages.Enabled = false;
        }
        var services = http.RequestServices;
        var suite = services.GetRequiredService<SuiteSettings>();
        if (!suite.Enabled)
        {
            return Results.NotFound();
        }
        var language = SingleSignOn.Language(http.Request.Headers.AcceptLanguage.ToString(), services.GetRequiredService<IConfiguration>()["App:DefaultLanguage"] ?? "fi");
        IResult Refuse(int status, string code, string key, string title) => SuiteErrors.Problem(status, code, Text.Get(language, key), title);

        http.Response.Headers.CacheControl = "no-store";
        var result = await http.AuthenticateAsync(SingleSignOn.BearerScheme);
        if (result.Failure is not null && !await ProviderAnswersAsync(services, http.RequestAborted))
        {
            return Refuse(StatusCodes.Status503ServiceUnavailable, "unavailable", "error.api_unavailable", "The single sign-on provider is not reachable.");
        }
        var identity = result.Succeeded ? SsoIdentity.FromClaims(result.Principal, suite.ClientId) : null;
        if (identity is null)
        {
            http.Response.Headers.WWWAuthenticate = result.None ? "Bearer" : "Bearer error=\"invalid_token\"";
            return result.None
                ? Refuse(StatusCodes.Status401Unauthorized, "unauthorized", "error.suite_unauthorized", "A bearer token is required.")
                : Refuse(StatusCodes.Status401Unauthorized, "invalid_token", "error.suite_invalid_token", "The token is not valid.");
        }
        var (user, _, _) = await SingleSignOn.ResolveAsync(services.GetRequiredService<AccountService>(), identity, language, signIn: false, http.RequestAborted);
        if (user is null)
        {
            return Refuse(StatusCodes.Status403Forbidden, "forbidden", "sso.no_access", "No access to this app.");
        }
        return admin is not null && !user.IsAdmin
            ? Refuse(StatusCodes.Status403Forbidden, "forbidden", admin, "Only administrators can do this.")
            : await answer(new SuiteCaller(user, language));
    }

    /// <summary>
    /// Whether the provider's keys can be read. Without them every token fails its signature check, which would look like
    /// a bad token. Once read, the keys are in memory, so this makes no request.
    /// </summary>
    private static async Task<bool> ProviderAnswersAsync(IServiceProvider services, CancellationToken ct)
    {
        var options = services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(SingleSignOn.BearerScheme);
        try
        {
            await options.ConfigurationManager!.GetConfigurationAsync(ct);
            return true;
        }
        catch (Exception e) when (SingleSignOn.IsUnavailable(e) && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static IResult Invalid(SuiteCaller caller, string problem) =>
        SuiteErrors.Problem(StatusCodes.Status400BadRequest, "validation", caller.T("error.api_validation"), problem);

    /// <summary>The clock of the tz parameter, or the person's own without it; null for an unknown time zone.</summary>
    internal static async Task<ZoneClock?> ZoneAsync(ClockService clocks, SuiteCaller caller, string? tz, CancellationToken ct) =>
        string.IsNullOrEmpty(tz) ? await clocks.ForAsync(caller.Actor, ct)
        : tz.Length <= 64 && ZoneClock.TryFindZone(tz, out var zone) && zone.HasIanaId ? clocks.In(zone) : null;

    /// <summary>Reads since, an RFC 3339 time. Without it, 30 days before now.</summary>
    public static bool TryGetSince(string? since, DateTime utcNow, out DateTime from)
    {
        from = utcNow.AddDays(-30);
        if (string.IsNullOrEmpty(since))
        {
            return true;
        }
        if (since.Length > 40 || !Rfc3339Pattern().IsMatch(since)
            || !DateTimeOffset.TryParse(since.ToUpperInvariant(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return false;
        }
        from = parsed.UtcDateTime;
        return true;
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[Tt]\d{2}:\d{2}:\d{2}(\.\d+)?([Zz]|[+-]\d{2}:\d{2})$")]
    private static partial Regex Rfc3339Pattern();
}

/// <summary>What the dashboard shows about a person's weeks, from the data the app already has.</summary>
public sealed class SuiteReader(IDbContextFactory<TimesheetDbContext> dbFactory, ClockService clocks, WeekService weeks, SuiteSettings suite)
{
    public const string ToSubmit = "week_to_submit";
    public const string Returned = "week_returned";
    public const string Approved = "week_approved";
    public const string ToApprove = "week_to_approve";

    /// <summary>Hours of this week, weeks the person has not submitted, and for an approver the weeks that wait for them.</summary>
    public async Task<List<SummaryItem>> SummaryAsync(SuiteCaller caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var today = (await clocks.ForAsync(caller.Actor, ct)).Today;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var week = IsoWeek.Of(today);
        var minutes = await db.TimeEntries.Where(e => e.UserId == caller.User.Id && e.WorkDate >= week.Monday && e.WorkDate <= week.Sunday).SumAsync(e => e.Minutes, ct);
        var open = await UnsubmittedAsync(db, caller.User.Id, week, ct);
        var items = new List<SummaryItem>
        {
            new("hours_this_week", caller.T("suite.hours_this_week"), minutes / 60, "neutral", suite.PublicUrl + "/"),
            new("weeks_to_submit", caller.T("suite.weeks_to_submit"), open.Count, open.Count > 0 ? "warning" : "neutral",
                suite.PublicUrl + (open.Count > 0 ? $"/week/{open[0].Week}" : "/")),
        };
        if (caller.User.Role >= UserRole.Supervisor)
        {
            var pending = (await weeks.PendingAsync(caller.Actor, ct)).Count;
            items.Add(new("weeks_to_approve", caller.T("suite.weeks_to_approve"), pending, pending > 0 ? "warning" : "neutral", suite.PublicUrl + "/approvals"));
        }
        return items;
    }

    /// <summary>
    /// What waits for the person, the same weeks as in the summary, each on the day it began to wait: their own weeks that
    /// have not been submitted, from the Monday after the week, and returned ones from the day they came back. With
    /// <paramref name="all"/> also the weeks that wait for their approval, from the day they were submitted.
    /// </summary>
    public async Task<List<FeedItem>> AgendaAsync(SuiteCaller caller, DateOnly from, DateOnly to, ZoneClock clock, bool all, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(clock);
        var today = clock.Today;
        var found = new List<(DateOnly Day, FeedItem Item)>();
        void Add(DateOnly day, string id, string title, string detail, string tone, string path)
        {
            if (day >= from && day <= to)
            {
                found.Add((day, new(id, "agenda", Rfc3339(clock.StartOfDay(day), clock.Zone), true, Limit(title, 160), Limit(detail, 200), tone, suite.PublicUrl + path, true)));
            }
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // The person's own clock tells which week has ended, as in the summary.
        var thisWeek = IsoWeek.Of((await clocks.ForAsync(caller.Actor, ct)).Today);
        foreach (var (week, returnedUtc) in await UnsubmittedAsync(db, caller.User.Id, thisWeek, ct))
        {
            var day = returnedUtc is { } back ? clock.LocalDate(back) : week.Sunday.AddDays(1);
            Add(day, $"submit:{Key(week)}", caller.T(returnedUtc is null ? "suite.notice.to_submit" : "suite.feed.returned", week.Number),
                $"{Formats.Date(week.Monday, caller.Language)} – {Formats.Date(week.Sunday, caller.Language)}", day < today ? "danger" : "warning", $"/week/{week}");
        }
        if (all)
        {
            foreach (var row in await weeks.PendingAsync(caller.Actor, ct))
            {
                Add(clock.LocalDate(row.SubmittedUtc), $"approve:{Id(row.UserId)}:{Key(row.Week)}", caller.T("suite.notice.to_approve", row.Name, row.Week.Number),
                    Duration.Format(row.Minutes), "warning", $"/people/{Id(row.UserId)}/{row.Week}");
            }
        }
        // The nearest days are kept.
        return [.. found.OrderBy(f => Math.Abs(f.Day.DayNumber - today.DayNumber)).ThenBy(f => f.Item.Id, StringComparer.Ordinal).Take(SuiteApi.MaxAgendaItems)
            .OrderBy(f => f.Day).ThenBy(f => f.Item.Id, StringComparer.Ordinal).Select(f => f.Item)];
    }

    /// <summary>
    /// What began to wait for the person on the day, and what others did on it to their weeks and to the weeks they approve.
    /// The step that a waiting week waits for is not told twice.
    /// </summary>
    public async Task<List<FeedItem>> FeedAsync(SuiteCaller caller, DateOnly day, ZoneClock clock, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(clock);
        var (start, end, now, me) = (clock.StartOfDay(day), clock.StartOfDay(day.AddDays(1)), clock.UtcNow, caller.User.Id);
        var waiting = await AgendaAsync(caller, day, day, clock, all: true, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var approves = caller.User.Role >= UserRole.Supervisor;
        var people = Access.VisiblePeople(db, caller.Actor).Select(u => u.Id);
        var rows = await (from step in db.Set<WeekEvent>().AsNoTracking()
                          join sheet in db.WeekSheets on step.WeekSheetId equals sheet.Id
                          where step.Utc >= start && step.Utc < end && step.Utc <= now && step.ActorId != me
                              && ((sheet.UserId == me && step.Kind != WeekEventKind.Submitted && step.Kind != WeekEventKind.Withdrawn)
                                  || (approves && sheet.UserId != me && step.Kind == WeekEventKind.Submitted && people.Contains(sheet.UserId)))
                              && (step.Kind == WeekEventKind.Approved || sheet.Events.Any(later => later.Id > step.Id))
                          orderby step.Utc, step.Id
                          select new { Step = step, sheet.UserId, sheet.Monday }).Take(SuiteApi.MaxFeedItems).ToListAsync(ct);
        return [.. waiting.Concat(rows.Select(r =>
        {
            var week = IsoWeek.Of(r.Monday);
            var own = r.UserId == me;
            return new FeedItem($"step:{Id(r.Step.Id)}", "activity", Rfc3339(r.Step.Utc, clock.Zone), false,
                Limit(own ? caller.T("suite.feed." + r.Step.Kind.ToString().ToLowerInvariant(), week.Number) : caller.T("suite.feed.submitted", week.Number, r.Step.ActorName), 160),
                Limit(own ? r.Step.Note is { } note ? $"{r.Step.ActorName}: {note}" : r.Step.ActorName : Duration.Format(r.Step.Minutes), 200),
                r.Step.Kind == WeekEventKind.Approved ? "good" : "neutral", suite.PublicUrl + (own ? $"/week/{week}" : $"/people/{Id(r.UserId)}/{week}"), own);
        })).Take(SuiteApi.MaxFeedItems)];
    }

    /// <summary>The kinds the person can get, with their names. Only an approver gets weeks to approve.</summary>
    public static List<NotificationKind> Kinds(SuiteCaller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        string[] kinds = caller.User.Role >= UserRole.Supervisor ? [ToApprove, ToSubmit, Returned, Approved] : [ToSubmit, Returned, Approved];
        return [.. kinds.Select(k => new NotificationKind(k, caller.T("suite.kind." + k)))];
    }

    /// <summary>The person's notifications from since up to now, newest first.</summary>
    public async Task<List<NotificationItem>> NotificationsAsync(SuiteCaller caller, DateTime since, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var clock = await clocks.ForAsync(caller.Actor, ct);
        var (now, me) = (clock.UtcNow, caller.User.Id);
        var found = new List<(DateTime At, NotificationItem Item)>();
        void Add(DateTime at, string id, string kind, string severity, string title, string? detail, string path)
        {
            if (at >= since && at <= now)
            {
                found.Add((at, new(id, kind, severity, Limit(title, 160), string.IsNullOrEmpty(detail) ? null : Limit(detail, 200), Rfc3339(at, clock.Zone), suite.PublicUrl + path)));
            }
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        foreach (var (week, returnedUtc) in await UnsubmittedAsync(db, me, IsoWeek.Of(clock.Today), ct))
        {
            if (returnedUtc is null)
            {
                // It arose when the week ended, in the person's own time zone.
                Add(clock.StartOfDay(week.Sunday.AddDays(1)), $"submit:{Key(week)}", ToSubmit, "warning", caller.T("suite.notice.to_submit", week.Number), null, $"/week/{week}");
            }
        }
        var decided = await db.WeekSheets.AsNoTracking().Where(s => s.UserId == me && (s.Status == WeekStatus.Returned || s.Status == WeekStatus.Approved))
            .Select(s => new { s.Monday, s.Status, Last = s.Events.OrderByDescending(e => e.Id).First() }).Where(s => s.Last.Utc >= since).ToListAsync(ct);
        foreach (var row in decided)
        {
            var week = IsoWeek.Of(row.Monday);
            var back = row.Status == WeekStatus.Returned;
            Add(row.Last.Utc, $"{(back ? "returned" : "approved")}:{Key(week)}", back ? Returned : Approved, back ? "warning" : "info",
                caller.T(back ? "suite.notice.returned" : "suite.notice.approved", week.Number), row.Last.Note, $"/week/{week}");
        }
        foreach (var row in await weeks.PendingAsync(caller.Actor, ct))
        {
            Add(row.SubmittedUtc, $"approve:{Id(row.UserId)}:{Key(row.Week)}", ToApprove, "warning", caller.T("suite.notice.to_approve", row.Name, row.Week.Number),
                Duration.Format(row.Minutes), $"/people/{Id(row.UserId)}/{row.Week}");
        }
        return [.. found.OrderByDescending(f => f.At).ThenBy(f => f.Item.Id, StringComparer.Ordinal).Take(SuiteApi.MaxNotifications).Select(f => f.Item)];
    }

    /// <summary>
    /// The person's weeks, oldest first, that wait for them: weeks before this one with entries but not submitted, and
    /// every returned week, with the time it came back.
    /// </summary>
    private static async Task<List<(IsoWeek Week, DateTime? ReturnedUtc)>> UnsubmittedAsync(TimesheetDbContext db, int userId, IsoWeek thisWeek, CancellationToken ct)
    {
        var from = thisWeek.AddWeeks(-SuiteApi.WeeksBack).Monday;
        var days = await db.TimeEntries.Where(e => e.UserId == userId && e.WorkDate >= from && e.WorkDate < thisWeek.Monday).Select(e => e.WorkDate).Distinct().ToListAsync(ct);
        var sheets = await db.WeekSheets.Where(s => s.UserId == userId && (s.Monday >= from || s.Status == WeekStatus.Returned))
            .Select(s => new { s.Monday, s.Status, Last = s.Events.OrderByDescending(e => e.Id).First() }).ToDictionaryAsync(s => s.Monday, ct);
        return [.. days.Select(d => IsoWeek.Of(d).Monday).Concat(sheets.Values.Where(s => s.Status == WeekStatus.Returned).Select(s => s.Monday)).Distinct()
            .Where(m => (sheets.GetValueOrDefault(m)?.Status ?? WeekStatus.Open) is WeekStatus.Open or WeekStatus.Returned).Order()
            .Select(m => (IsoWeek.Of(m), sheets.GetValueOrDefault(m) is { Status: WeekStatus.Returned } back ? back.Last.Utc : (DateTime?)null))];
    }

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    /// <summary>The contract's ids are in lower case.</summary>
    private static string Key(IsoWeek week) => week.ToString().ToLowerInvariant();

    /// <summary>With the offset, to the second: 2026-12-07T10:00:00+02:00.</summary>
    private static string Rfc3339(DateTime utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static string Limit(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }
        var cut = char.IsHighSurrogate(text[max - 2]) ? max - 2 : max - 1;
        return text[..cut].TrimEnd() + "…";
    }
}
