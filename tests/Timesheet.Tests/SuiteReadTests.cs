using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Localization;
using Timesheet.Suite;
using Timesheet.Work;
using static Timesheet.Tests.TestApp;

namespace Timesheet.Tests;

/// <summary>What the dashboard is told, from Wednesday 10 February 2027 (week 6), 12:00 in Helsinki.</summary>
public sealed class SuiteReaderTests : IAsyncLifetime
{
    private const string Url = "https://timesheet.example.com";

    private static readonly DateTime LongAgo = StartTime.UtcDateTime.AddDays(-60);

    private TestApp app = null!;
    private SuiteReader reader = null!;
    private Actor eero = null!;
    private Actor sanna = null!;

    public async ValueTask InitializeAsync()
    {
        app = await CreateAsync();
        reader = new(app.Services.GetRequiredService<IDbContextFactory<TimesheetDbContext>>(), app.Clocks, app.Weeks, new SuiteSettings { PublicUrl = Url });
        eero = await app.PersonAsync("Eero");
        sanna = await app.PersonAsync("Sanna", UserRole.Supervisor);
        await app.TeamAsync("North", sanna, eero);
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    private async Task<SuiteCaller> CallerAsync(Actor actor, string language = "en")
    {
        await using var db = await app.DbAsync();
        return new(await db.Users.AsNoTracking().SingleAsync(u => u.Id == actor.UserId), language);
    }

    private async Task<List<SummaryItem>> SummaryAsync(Actor actor) => await reader.SummaryAsync(await CallerAsync(actor), default);

    private async Task<List<FeedItem>> FeedAsync(Actor actor, DateOnly? day = null, string zone = "Europe/Helsinki") =>
        await reader.FeedAsync(await CallerAsync(actor), day ?? Today, app.Clocks.In(TimeZoneInfo.FindSystemTimeZoneById(zone)), default);

    private async Task<List<NotificationItem>> NotificationsAsync(Actor actor, DateTime? since = null)
    {
        var caller = await CallerAsync(actor);
        var items = await reader.NotificationsAsync(caller, since ?? LongAgo, default);
        var kinds = SuiteReader.Kinds(caller).Select(k => k.Id).ToList();
        Assert.All(items, i => Assert.Contains(i.Kind, kinds));
        Assert.Equal(items.Count, items.Select(i => i.Id).Distinct().Count());
        return items;
    }

    [Fact]
    public async Task The_summary_counts_the_persons_own_weeks_and_an_approver_also_gets_what_waits()
    {
        Assert.Equal([("hours_this_week", 0, "neutral", Url + "/"), ("weeks_to_submit", 0, "neutral", Url + "/")],
            (await SummaryAsync(eero)).Select(i => (i.Id, i.Value, i.Tone, i.Url)));

        await app.Entries.CreateAsync(eero, For(7 * 60 + 45));
        await app.Entries.CreateAsync(eero, For(60, Today.AddDays(-7)));
        await app.Entries.CreateAsync(eero, For(60, Today.AddDays(-14)));
        // The current week is not late, and the link opens the oldest one.
        Assert.Equal([("hours_this_week", 7, "neutral", Url + "/"), ("weeks_to_submit", 2, "warning", Url + "/week/2027-W04")],
            (await SummaryAsync(eero)).Select(i => (i.Id, i.Value, i.Tone, i.Url)));

        await app.Weeks.SubmitAsync(eero, Week.AddWeeks(-2), 0);
        await app.Weeks.SubmitAsync(eero, Week.AddWeeks(-1), 0);
        Assert.Equal(0, (await SummaryAsync(eero))[1].Value);
        Assert.Equal(("weeks_to_approve", 2, "warning", Url + "/approvals"), (await SummaryAsync(sanna)).Select(i => (i.Id, i.Value, i.Tone, i.Url)).Last());
        // A supervisor of another team does not see them.
        Assert.Equal(0, (await SummaryAsync(await app.PersonAsync("Sami", UserRole.Supervisor))).Last().Value);

        // A returned week waits for the person again.
        await app.Weeks.ReturnAsync(sanna, eero.UserId, Week.AddWeeks(-1), 1, "Friday is missing.");
        Assert.Equal((1, Url + "/week/2027-W05"), ((await SummaryAsync(eero))[1].Value, (await SummaryAsync(eero))[1].Url));
    }

    [Fact]
    public async Task The_feed_has_what_others_did_on_that_day_in_the_given_time_zone()
    {
        await app.Entries.CreateAsync(eero, For(450, Today.AddDays(-7)));
        app.Time.Now = StartTime.AddHours(1);
        await app.Weeks.SubmitAsync(eero, Week.AddWeeks(-1), 0);
        Assert.Empty(await FeedAsync(eero));
        var submitted = Assert.Single(await FeedAsync(sanna));
        Assert.Equal(("activity", "2027-02-10T13:00:00+02:00", false, "Eero submitted week 5 for approval", "warning", $"{Url}/people/{eero.UserId}/2027-W05"),
            (submitted.Kind, submitted.Time, submitted.AllDay, submitted.Title, submitted.Tone, submitted.Url));

        // 22:30 UTC is already the next day in Helsinki, but not in London.
        app.Time.Now = new(2027, 2, 10, 22, 30, 0, TimeSpan.Zero);
        await app.Weeks.ReturnAsync(sanna, eero.UserId, Week.AddWeeks(-1), 1, "Friday is missing.");
        Assert.Empty(await FeedAsync(eero));
        var returned = Assert.Single(await FeedAsync(eero, Today.AddDays(1)));
        Assert.Equal(("2027-02-11T00:30:00+02:00", "Week 5 was returned for correction", "Sanna: Friday is missing.", "warning", Url + "/week/2027-W05"),
            (returned.Time, returned.Title, returned.Detail, returned.Tone, returned.Url));
        Assert.Equal(["2027-02-10T22:30:00+00:00"], (await FeedAsync(eero, zone: "Europe/London")).Select(i => i.Time));
        Assert.Equal("neutral", Assert.Single(await FeedAsync(sanna)).Tone);

        // Nothing from the future, and nothing of people the caller cannot open.
        app.Time.Now = StartTime;
        Assert.Empty(await FeedAsync(sanna));
        Assert.Empty(await FeedAsync(await app.PersonAsync("Sami", UserRole.Supervisor)));
    }

    [Fact]
    public async Task Notifications_have_stable_ids_and_a_later_time_when_attention_is_needed_again()
    {
        var week = Week.AddWeeks(-1);
        await app.Entries.CreateAsync(eero, For(450, Today.AddDays(-7)));
        await app.Entries.CreateAsync(eero, For(450));
        // The week ended on Sunday, so the reminder is from Monday 00:00 in the person's time zone.
        var late = Assert.Single(await NotificationsAsync(eero));
        Assert.Equal(("submit:2027-w05", "week_to_submit", "warning", "2027-02-08T00:00:00+02:00", Url + "/week/2027-W05"), (late.Id, late.Kind, late.Severity, late.Time, late.Url));
        Assert.Single(await NotificationsAsync(eero, new(2027, 2, 7, 22, 0, 0, DateTimeKind.Utc)));
        Assert.Empty(await NotificationsAsync(eero, new(2027, 2, 7, 22, 0, 1, DateTimeKind.Utc)));

        await app.Weeks.SubmitAsync(eero, week, 0);
        Assert.Empty(await NotificationsAsync(eero));
        var first = Assert.Single(await NotificationsAsync(sanna));
        Assert.Equal(($"approve:{eero.UserId}:2027-w05", "week_to_approve", "Eero: week 5 waits for your approval", "7:30"), (first.Id, first.Kind, first.Title, first.Detail));
        Assert.Empty(await NotificationsAsync(await app.PersonAsync("Sami", UserRole.Supervisor)));

        app.Time.Now = StartTime.AddHours(1);
        await app.Weeks.ReturnAsync(sanna, eero.UserId, week, 1, "Friday is missing.");
        Assert.Empty(await NotificationsAsync(sanna));
        var returned = Assert.Single(await NotificationsAsync(eero));
        Assert.Equal(("returned:2027-w05", "week_returned", "warning", "Friday is missing.", "2027-02-10T13:00:00+02:00"), (returned.Id, returned.Kind, returned.Severity, returned.Detail, returned.Time));

        app.Time.Now = StartTime.AddHours(2);
        await app.Weeks.SubmitAsync(eero, week, 2);
        var again = Assert.Single(await NotificationsAsync(sanna));
        Assert.Equal((first.Id, "2027-02-10T14:00:00+02:00"), (again.Id, again.Time));

        app.Time.Now = StartTime.AddHours(3);
        await app.Weeks.ApproveAsync(sanna, eero.UserId, week, 3);
        var approved = Assert.Single(await NotificationsAsync(eero));
        Assert.Equal(("approved:2027-w05", "week_approved", "info", null), (approved.Id, approved.Kind, approved.Severity, approved.Detail));
        Assert.Empty(await NotificationsAsync(eero, StartTime.UtcDateTime.AddHours(4)));
        app.Time.Now = StartTime;
        Assert.Empty(await NotificationsAsync(eero));
    }

    [Fact]
    public void Every_kind_and_feed_text_exists_in_both_languages()
    {
        foreach (var language in Text.Languages)
        {
            var texts = Text.All(language);
            Assert.All(new[] { SuiteReader.ToSubmit, SuiteReader.Returned, SuiteReader.Approved, SuiteReader.ToApprove }, k => Assert.Contains("suite.kind." + k, texts));
            Assert.All(new[] { WeekEventKind.Submitted, WeekEventKind.Approved, WeekEventKind.Returned, WeekEventKind.Reopened },
                k => Assert.Contains("suite.feed." + k.ToString().ToLowerInvariant(), texts));
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("2026-11-12T08:00:00Z", true)]
    [InlineData("2026-11-12t08:00:00.5+02:00", true)]
    [InlineData("2026-11-12", false)]
    [InlineData("2026-11-12T08:00:00", false)]
    [InlineData("2026-13-12T08:00:00Z", false)]
    [InlineData("yesterday", false)]
    public void Since_is_an_rfc_3339_time(string? since, bool valid) => Assert.Equal(valid, SuiteApi.TryGetSince(since, StartTime.UtcDateTime, out _));
}

public sealed class SuiteEndpointTests(SsoOnlyFixture fixture) : IClassFixture<SsoOnlyFixture>
{
    private async Task<HttpResponseMessage> GetAsync(string url, string? token, string language = "en")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
        request.Headers.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("Accept-Language", language);
        return await fixture.App.Client().SendAsync(request);
    }

    private string Token(string name, params string[] roles) => fixture.Provider.Sign(FakeOidcProvider.Person("sub-" + name, name + "@example.com", roles));

    [Theory]
    [InlineData("/api/suite/summary", "items")]
    [InlineData("/api/suite/feed?date=2027-02-10&tz=Europe/Helsinki", "items")]
    [InlineData("/api/suite/notifications?since=2027-01-01T00:00:00Z", "kinds")]
    public async Task An_endpoint_checks_the_token_and_the_role_and_answers_in_both_languages(string url, string list)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(url, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(url, Token("nobody", "viewer"))).StatusCode);

        // The dashboard's token is for several clients.
        var claims = FakeOidcProvider.Person("sub-lead", "lead@example.com", "supervisor");
        claims["aud"] = new[] { "suite-portal", FakeOidcProvider.ClientId };
        var labels = new List<string>();
        foreach (var language in new[] { "en", "fi" })
        {
            var response = await GetAsync(url, fixture.Provider.Sign(claims), language);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal((1, "timesheet"), (body.GetProperty("contract").GetInt32(), body.GetProperty("app").GetString()));
            labels.Add(body.GetProperty(list).ToString());
        }
        Assert.True(url.Contains("feed", StringComparison.Ordinal) || labels[0] != labels[1]);

        // The first request adds the person, but it is not a sign-in.
        await using var db = await fixture.App.DbAsync();
        var user = await db.Users.SingleAsync(u => u.OidcSubject == "sub-lead");
        Assert.Equal((UserRole.Supervisor, (DateTime?)null), (user.Role, user.LastLoginUtc));
    }

    [Theory]
    [InlineData("/api/suite/feed?date=10.2.2027")]
    [InlineData("/api/suite/feed?date=2027-02-30")]
    [InlineData("/api/suite/feed?date=2027-02-10&tz=Mars/Olympus")]
    [InlineData("/api/suite/notifications?since=yesterday")]
    public async Task A_bad_parameter_is_refused(string url)
    {
        var response = await GetAsync(url, Token("params", "employee"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await SingleSignOnTests.ProblemAsync(response, "validation");
    }

    [Fact]
    public async Task The_provider_must_be_reachable_the_first_time_and_there_is_no_agenda()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync("/api/suite/agenda?from=2027-02-10&to=2027-02-11", Token("agenda", "employee"))).StatusCode);
        using var down = new FakeOidcProvider { Unreachable = true };
        await using var app = await WebApp.StartAsync(down, FakeOidcProvider.Settings(localLogin: false));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/suite/summary", UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", down.Sign(FakeOidcProvider.Person("sub-x", "x@example.com", "employee")));
        var response = await app.Client().SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await SingleSignOnTests.ProblemAsync(response, "unavailable");
    }
}
