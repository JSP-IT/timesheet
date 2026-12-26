using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Timesheet.Auth;
using Timesheet.Suite;

namespace Timesheet.Tests;

public sealed class SuiteBarParseTests
{
    private const string Suite = "https://apps.example.com";

    private static SuiteBarAnswer? Parse(string json) => SuiteBarClient.Parse(JsonSerializer.Deserialize<JsonElement>(json), Suite);

    [Fact]
    public void A_valid_answer_is_kept_and_the_text_stays_plain_text()
    {
        var bar = Parse("""
            {"contract": 1, "unread": 3, "unreadText": "3 unread", "complete": false, "panelUrl": "https://apps.example.com/notifications?x=1",
             "messages": [{"id": 7, "severity": "warning", "text": "Break on <b>Saturday</b>\n8–10.", "link": "https://status.example.com/", "ends": "2026-12-13T08:00:00Z"},
                          {"id": 8, "severity": "danger", "text": "Welcome", "link": null}]}
            """)!;
        Assert.Equal((3, "3 unread", false, "https://apps.example.com/notifications?x=1", "3"), (bar.Unread, bar.UnreadText, bar.Complete, bar.PanelUrl, bar.Badge));
        Assert.Equal([new SuiteBarMessage(7, "warning", "Break on <b>Saturday</b> 8–10.", "https://status.example.com/"), new SuiteBarMessage(8, "info", "Welcome", null)],
            bar.Messages);
        Assert.Equal("99+", (bar with { Unread = 100 }).Badge);
    }

    [Theory]
    [InlineData("""{"contract": 2, "unread": 1, "unreadText": "1 unread"}""")]
    [InlineData("""{"unread": 1, "unreadText": "1 unread"}""")]
    [InlineData("""{"contract": 1, "unread": -1, "unreadText": "x"}""")]
    [InlineData("""{"contract": 1, "unread": 1.5, "unreadText": "x"}""")]
    [InlineData("""{"contract": 1, "unread": "1", "unreadText": "x"}""")]
    [InlineData("""{"contract": 1, "unread": 1}""")]
    [InlineData("""{"contract": 1, "unread": 1, "unreadText": " "}""")]
    [InlineData("""{"contract": 1, "unread": 1, "unreadText": "this text is far longer than forty characters"}""")]
    [InlineData("""[]""")]
    public void An_answer_that_does_not_fit_gives_no_bar(string json) => Assert.Null(Parse(json));

    [Fact]
    public void Messages_that_do_not_fit_are_left_out_and_bad_links_dropped()
    {
        var many = string.Join(",", Enumerable.Range(1, 15).Select(i => $$"""{"id": {{i + 100}}, "severity": "info", "text": "Message {{i}}"}"""));
        var bar = Parse($$"""
            {"contract": 1, "unread": 0, "unreadText": "0 unread", "panelUrl": "https://apps.example.com.evil.example/notifications",
             "messages": [{"id": 0, "text": "zero"}, {"id": -3, "text": "negative"}, {"id": "4", "text": "string id"}, {"id": 5, "text": ""},
                          {"id": 6, "text": "{{new string('x', 501)}}"}, {"id": 9, "text": "javascript link", "link": "javascript:alert(1)"},
                          {"id": 9, "text": "the same id again"}, {{many}}]}
            """)!;
        Assert.Equal($"{Suite}/notifications", bar.PanelUrl);
        Assert.Equal(10, bar.Messages.Count);
        Assert.Equal(new SuiteBarMessage(9, "info", "javascript link", null), bar.Messages[0]);
        Assert.Equal(Enumerable.Range(101, 9).Select(i => (long)i), bar.Messages.Skip(1).Select(m => m.Id));
        Assert.True(bar.Complete);
    }

    [Theory]
    [InlineData("https://apps.example.com/notifications", true)]
    [InlineData("https://apps.example.com", true)]
    [InlineData("https://apps.example.com.evil.example/notifications", false)]
    [InlineData("https://other.example.com/notifications", false)]
    [InlineData("/notifications", false)]
    [InlineData("javascript:alert(1)", false)]
    public void The_panel_link_must_be_under_the_suite_address(string url, bool under) => Assert.Equal(under, SuiteBarClient.IsUnder(url, Suite));
}

/// <summary>
/// The suite dashboard's <c>/api/suite-bar</c> in memory. Records every request; a queued answer replaces the next
/// default answer.
/// </summary>
public sealed class FakeDashboard : HttpMessageHandler
{
    public const string InternalUrl = "http://portal.example.test";

    public const string DefaultAnswer = """
        {"contract": 1, "unread": 3, "unreadText": "3 unread", "complete": true, "panelUrl": "http://suite.example.test/notifications",
         "messages": [{"id": 7, "severity": "warning", "text": "Service break on <b>Saturday</b>.", "link": "https://status.example.com/", "ends": "2027-03-27T08:00:00Z"},
                      {"id": 8, "severity": "info", "text": "New version of the suite", "link": null}]}
        """;

    public sealed record Received(HttpMethod Method, Uri Url, string? Authorization, string? Language, string? Body = null, string? ContentType = null);

    /// <summary>The language the person has chosen in the suite, in the default answers; a <c>PUT</c> changes it.</summary>
    public string? Language { get; set; }

    public ConcurrentQueue<Received> Requests { get; } = new();

    public ConcurrentQueue<Func<CancellationToken, Task<HttpResponseMessage>>> Answers { get; } = new();

    public void Answer(HttpStatusCode status, string? json = null) => Answers.Enqueue(_ => Task.FromResult(Json(status, json)));

    public void Down() => Answers.Enqueue(_ => throw new HttpRequestException("Connection refused (test)."));

    public void Hang() => Answers.Enqueue(async ct =>
    {
        await Task.Delay(Timeout.Infinite, ct);
        return Json(HttpStatusCode.OK, DefaultAnswer);
    });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue(new Received(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("Accept-Language", out var values) ? string.Join(",", values) : null, body, request.Content?.Headers.ContentType?.ToString()));
        if (Answers.TryDequeue(out var answer))
        {
            return await answer(cancellationToken);
        }
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path == "/api/suite-bar")
        {
            return Json(HttpStatusCode.OK, Language is null ? DefaultAnswer : DefaultAnswer.Replace("{\"contract\": 1,", $"{{\"contract\": 1, \"language\": \"{Language}\",", StringComparison.Ordinal));
        }
        if (request.Method == HttpMethod.Put && path == "/api/suite-bar/language")
        {
            Language = JsonSerializer.Deserialize<JsonElement>(body!).GetProperty("language").GetString();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (request.Method == HttpMethod.Post && path.StartsWith("/api/suite-bar/messages/", StringComparison.Ordinal) && path.EndsWith("/dismiss", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        return Json(HttpStatusCode.NotFound, """{"error": "not_found", "message": "Not found."}""");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string? json) =>
        new(status) { Content = new StringContent(json ?? "", Encoding.UTF8, "application/json") };
}

/// <summary>The app with single sign-on (and passwords), SUITE_URL and SUITE_INTERNAL_URL, the fake provider and a fake dashboard.</summary>
public sealed class SuiteBarFixture : IAsyncLifetime
{
    public FakeOidcProvider Provider { get; } = new();

    public FakeDashboard Dashboard { get; } = new();

    public WebApp App { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var settings = FakeOidcProvider.Settings(localLogin: true);
        settings["SUITE_INTERNAL_URL"] = FakeDashboard.InternalUrl + "/";
        App = await WebApp.StartAsync(Provider, settings, services => services.AddHttpClient(SuiteBarClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new ForwardingHandler(Dashboard)));
        await App.UserAsync("Oliver");
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        Provider.Dispose();
        Dashboard.Dispose();
    }
}

public sealed class SuiteBarTests : IClassFixture<SuiteBarFixture>
{
    private readonly SuiteBarFixture fixture;
    private readonly FakeOidcProvider provider;
    private readonly FakeDashboard dashboard;

    public SuiteBarTests(SuiteBarFixture fixture)
    {
        this.fixture = fixture;
        provider = fixture.Provider;
        dashboard = fixture.Dashboard;
        dashboard.Requests.Clear();
        dashboard.Answers.Clear();
        provider.RefuseRefresh = false;
        provider.NextAccessToken = null;
    }

    private IServiceProvider Services => fixture.App.Services;

    private SuiteBarClient Bar => Services.GetRequiredService<SuiteBarClient>();

    private SuiteTokenStore Tokens => Services.GetRequiredService<SuiteTokenStore>();

    /// <summary>A signed-in person with a new session whose tokens are in the store, as after single sign-on.</summary>
    private async Task<ClaimsPrincipal> SessionAsync(string accessToken = "dashboard-token", TimeSpan? lifetime = null, bool tokens = true)
    {
        await using var db = await fixture.App.DbAsync();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Email == "oliver@example.com");
        var principal = AccountService.Principal(user);
        if (tokens)
        {
            var now = fixture.App.Time.GetUtcNow();
            var session = Tokens.Add(user.Id, new SuiteTokenSet
            {
                AccessToken = accessToken,
                AccessTokenExpiresAt = now + (lifetime ?? TimeSpan.FromMinutes(5)),
                RefreshToken = provider.IssueRefreshToken(),
                RefreshTokenExpiresAt = now.AddMinutes(30),
            });
            ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(SuiteTokenStore.SessionClaim, session));
        }
        return principal;
    }

    [Fact]
    public async Task The_bar_comes_from_the_internal_address_with_the_persons_token_and_is_kept_for_a_minute()
    {
        var user = await SessionAsync("token-of-oliver");

        var bar = await Bar.GetAsync(user, "fi", default);

        Assert.NotNull(bar);
        Assert.Equal((3, "3 unread", "http://suite.example.test/notifications"), (bar.Unread, bar.UnreadText, bar.PanelUrl));
        Assert.Equal([7L, 8L], bar.Messages.Select(m => m.Id));
        Assert.Equal("Service break on <b>Saturday</b>.", bar.Messages[0].Text);
        var request = Assert.Single(dashboard.Requests);
        Assert.Equal((HttpMethod.Get, $"{FakeDashboard.InternalUrl}/api/suite-bar", "Bearer token-of-oliver", "fi"),
            (request.Method, request.Url.AbsoluteUri, request.Authorization, request.Language));

        // The same session asks again within a minute: no new call. Another language is asked on its own.
        Assert.Equal(bar, await Bar.GetAsync(user, "fi", default));
        Assert.Single(dashboard.Requests);
        await Bar.GetAsync(user, "en", default);
        Assert.Equal(2, dashboard.Requests.Count);

        // A dismissal is forwarded with the token and forgets the kept answers.
        await Bar.DismissAsync(user, 7, "fi", default);
        var dismissal = dashboard.Requests.Last();
        Assert.Equal((HttpMethod.Post, $"{FakeDashboard.InternalUrl}/api/suite-bar/messages/7/dismiss", "Bearer token-of-oliver"),
            (dismissal.Method, dismissal.Url.AbsoluteUri, dismissal.Authorization));
        await Bar.GetAsync(user, "fi", default);
        Assert.Equal(4, dashboard.Requests.Count);
    }

    [Fact]
    public async Task Without_a_stored_token_there_is_no_bar_and_no_call()
    {
        Assert.Null(await Bar.GetAsync(await SessionAsync(tokens: false), "en", default));
        Assert.Empty(dashboard.Requests);
    }

    [Theory]
    [InlineData("down")]
    [InlineData("500")]
    [InlineData("401")]
    [InlineData("garbage")]
    [InlineData("contract")]
    public async Task When_the_dashboard_fails_there_is_no_bar(string failure)
    {
        var user = await SessionAsync();
        switch (failure)
        {
            case "down":
                dashboard.Down();
                break;
            case "500":
                dashboard.Answer(HttpStatusCode.InternalServerError, """{"error": "internal", "message": "Oops."}""");
                break;
            case "401":
                dashboard.Answer(HttpStatusCode.Unauthorized, """{"error": "invalid_token", "message": "No."}""");
                break;
            case "garbage":
                dashboard.Answer(HttpStatusCode.OK, "<html>not json</html>");
                break;
            default:
                dashboard.Answer(HttpStatusCode.OK, """{"contract": 2, "unread": 1, "unreadText": "1 unread"}""");
                break;
        }

        Assert.Null(await Bar.GetAsync(user, "en", default));
        Assert.Single(dashboard.Requests);

        // A failed answer is kept for a minute too, so a dashboard in trouble is not asked again at once.
        Assert.Null(await Bar.GetAsync(user, "en", default));
        Assert.Single(dashboard.Requests);
    }

    [Fact]
    public async Task A_dashboard_that_does_not_answer_in_three_seconds_gives_no_bar()
    {
        var user = await SessionAsync();
        dashboard.Hang();
        var started = TimeProvider.System.GetTimestamp();

        Assert.Null(await Bar.GetAsync(user, "en", default));

        Assert.InRange(TimeProvider.System.GetElapsedTime(started), TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task An_expiring_token_is_refreshed_first_and_a_refused_refresh_gives_no_bar()
    {
        provider.NextAccessToken = () => "fresh-token";
        var before = provider.Refreshes;
        var user = await SessionAsync(lifetime: TimeSpan.FromSeconds(10));

        Assert.NotNull(await Bar.GetAsync(user, "en", default));
        Assert.Equal(before + 1, provider.Refreshes);
        Assert.Equal("Bearer fresh-token", Assert.Single(dashboard.Requests).Authorization);

        provider.RefuseRefresh = true;
        dashboard.Requests.Clear();
        Assert.Null(await Bar.GetAsync(await SessionAsync(lifetime: TimeSpan.FromSeconds(10)), "en", default));
        Assert.Empty(dashboard.Requests);
    }

    [Fact]
    public async Task A_failed_dismissal_is_ignored()
    {
        var user = await SessionAsync();
        dashboard.Down();
        await Bar.DismissAsync(user, 7, "en", default);
        dashboard.Answer(HttpStatusCode.NotFound, """{"error": "not_found", "message": "Unknown message."}""");
        await Bar.DismissAsync(user, 8, "en", default);
        Assert.Equal(2, dashboard.Requests.Count);
    }

    [Fact]
    public async Task The_page_endpoints_answer_the_signed_in_person_and_the_dismissal_needs_the_antiforgery_token()
    {
        var (client, callback) = await SingleSignOnTests.SignInAsync(fixture.App, provider,
            FakeOidcProvider.Person("sub-bar", "bar.person@example.com", "employee"), next: "/");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);

        // The single sign-on session keeps its tokens because of SUITE_URL alone.
        var cookie = callback.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("ts.auth=", StringComparison.Ordinal));
        var options = Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);
        Assert.NotNull(options.TicketDataFormat.Unprotect(cookie["ts.auth=".Length..cookie.IndexOf(';', StringComparison.Ordinal)])!.Principal
            .FindFirst(SuiteTokenStore.SessionClaim));

        var response = await client.GetAsync(new Uri(SuiteBarClient.Path, UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // A signed-in answer also gets "private"; what counts is that nothing stores it.
        Assert.True(response.Headers.CacheControl!.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((3, "3 unread", true, "http://suite.example.test/notifications"), (body.GetProperty("unread").GetInt32(),
            body.GetProperty("unreadText").GetString(), body.GetProperty("complete").GetBoolean(), body.GetProperty("panelUrl").GetString()));
        var message = body.GetProperty("messages")[0];
        Assert.Equal((7, "warning", "Service break on <b>Saturday</b>.", "https://status.example.com/"), (message.GetProperty("id").GetInt32(),
            message.GetProperty("severity").GetString(), message.GetProperty("text").GetString(), message.GetProperty("link").GetString()));
        Assert.False(body.TryGetProperty("badge", out _));

        // Signed out: no bar, and no redirect to the sign-in page.
        var anonymous = await fixture.App.Client().GetAsync(new Uri(SuiteBarClient.Path, UriKind.Relative));
        Assert.Equal(HttpStatusCode.NoContent, anonymous.StatusCode);

        // The dismissal: refused without the antiforgery token, forwarded with it.
        var dismiss = new Uri(SuiteBarClient.Path + "/messages/7/dismiss", UriKind.Relative);
        using (var empty = new FormUrlEncodedContent([]))
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(dismiss, empty)).StatusCode);
        }
        Assert.DoesNotContain(dashboard.Requests, r => r.Method == HttpMethod.Post);
        var page = await client.GetStringAsync(new Uri("/account", UriKind.Relative));
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = SingleSignOnTests.Antiforgery().Match(page).Groups[1].Value });
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync(dismiss, form)).StatusCode);
        Assert.Contains(dashboard.Requests, r => r.Method == HttpMethod.Post && r.Url.AbsolutePath == "/api/suite-bar/messages/7/dismiss");

        // The pages work as before; the bar itself appears only after the page has appeared, from the open page.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/account", UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task Without_the_suite_address_a_single_sign_on_session_keeps_no_tokens_and_has_no_bar()
    {
        var settings = FakeOidcProvider.Settings(localLogin: false);
        settings.Remove("SUITE_URL");
        await using var app = await WebApp.StartAsync(provider, settings);
        var (client, callback) = await SingleSignOnTests.SignInAsync(app, provider, FakeOidcProvider.Person("sub-nobar", "nobar@example.com", "employee"), next: "/");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var cookie = callback.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("ts.auth=", StringComparison.Ordinal));
        var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);
        Assert.Null(options.TicketDataFormat.Unprotect(cookie["ts.auth=".Length..cookie.IndexOf(';', StringComparison.Ordinal)])!.Principal
            .FindFirst(SuiteTokenStore.SessionClaim));

        Assert.False(app.Services.GetRequiredService<SuiteBarClient>().Enabled);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(new Uri(SuiteBarClient.Path, UriKind.Relative))).StatusCode);
        var page = await client.GetStringAsync(new Uri("/account", UriKind.Relative));
        Assert.DoesNotContain("suite-bell", page, StringComparison.Ordinal);
        Assert.Empty(dashboard.Requests);
    }
}
