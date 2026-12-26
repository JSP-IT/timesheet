using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Timesheet.Auth;
using Timesheet.Domain;
using Timesheet.Suite;

namespace Timesheet.Tests;

/// <summary>The language of the app and of JSP-IT Business Suite are one: chosen in either, it holds in both.</summary>
public sealed partial class SuiteLanguageTests : IClassFixture<SuiteBarFixture>
{
    private const string Page = "/account";
    private const string Follow = SuiteBarClient.Path + "/language";

    private readonly SuiteBarFixture fixture;
    private readonly FakeDashboard dashboard;

    public SuiteLanguageTests(SuiteBarFixture fixture)
    {
        this.fixture = fixture;
        dashboard = fixture.Dashboard;
        dashboard.Requests.Clear();
        dashboard.Answers.Clear();
        dashboard.Language = null;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [GeneratedRegex("<html lang=\"([a-z]+)\"")]
    private static partial Regex HtmlLanguage();

    /// <summary>Signs in with single sign-on; the language is the one in the dashboard's link to the app.</summary>
    private async Task<(HttpClient Client, HttpResponseMessage Callback)> SignInAsync(string subject, string? lang = null)
    {
        var (client, callback) = await SingleSignOnTests.SignInAsync(fixture.App, fixture.Provider,
            FakeOidcProvider.Person(subject, subject + "@example.com", "employee"), lang: lang);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        return (client, callback);
    }

    /// <summary>The person as the app reads them from the session cookie that a response sets.</summary>
    private ClaimsPrincipal Session(HttpResponseMessage response)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.Cookie = string.Join("; ", response.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        var options = fixture.App.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);
        return options.TicketDataFormat.Unprotect(options.CookieManager.GetRequestCookie(http, options.Cookie.Name!))!.Principal;
    }

    private static async Task<string> PageLanguageAsync(HttpClient client) =>
        HtmlLanguage().Match(await client.GetStringAsync(new Uri(Page, UriKind.Relative), Ct)).Groups[1].Value;

    /// <summary>The language saved for the person: that of a new browser after a sign-in without a language.</summary>
    private async Task<string> SavedLanguageAsync(string subject) => await PageLanguageAsync((await SignInAsync(subject)).Client);

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string? language = null)
    {
        var page = await client.GetStringAsync(new Uri(Page, UriKind.Relative), Ct);
        var fields = new Dictionary<string, string> { ["__RequestVerificationToken"] = SingleSignOnTests.Antiforgery().Match(page).Groups[1].Value };
        if (language is not null)
        {
            fields["language"] = language;
        }
        using var form = new FormUrlEncodedContent(fields);
        return await client.PostAsync(new Uri(path, UriKind.Relative), form, Ct);
    }

    [Fact]
    public async Task The_language_of_the_sign_in_address_decides_the_first_page_and_is_saved()
    {
        // The person's saved language is English, the app's default.
        Assert.Equal("en", await SavedLanguageAsync("lang-address"));

        var (client, callback) = await SignInAsync("lang-address", "fi");
        Assert.Contains(callback.Headers.GetValues("Set-Cookie"), c => c.StartsWith(LanguageProvider.CookieName + "=fi", StringComparison.Ordinal));
        Assert.Equal("fi", await PageLanguageAsync(client));
        Assert.Equal("fi", await SavedLanguageAsync("lang-address"));

        Assert.Equal("en", await PageLanguageAsync((await SignInAsync("lang-address", "en")).Client));
        Assert.Equal("en", await SavedLanguageAsync("lang-address"));

        // A new person starts in the language too, and the sign-in service gets it.
        Assert.Equal("fi", await PageLanguageAsync((await SignInAsync("lang-new", "fi")).Client));
        Assert.Equal("fi", (await SingleSignOnTests.StartAsync(fixture.App, lang: "fi")).Query["ui_locales"]);
        // The dashboard knows its own choice: nothing is sent to it.
        Assert.DoesNotContain(dashboard.Requests, r => r.Method == HttpMethod.Put);
    }

    [Theory]
    [InlineData("sv")]
    [InlineData("FI")]
    [InlineData("fi en")]
    [InlineData("")]
    public async Task An_unknown_language_in_the_address_changes_nothing(string lang)
    {
        await SignInAsync("lang-unknown", "fi");

        Assert.DoesNotContain("ui_locales", (await SingleSignOnTests.StartAsync(fixture.App, lang: lang)).Query.Keys);
        var (client, callback) = await SignInAsync("lang-unknown", lang);
        Assert.DoesNotContain(callback.Headers.GetValues("Set-Cookie"), c => c.StartsWith(LanguageProvider.CookieName + "=", StringComparison.Ordinal));
        Assert.Equal("fi", await PageLanguageAsync(client));
    }

    [Fact]
    public async Task A_refused_sign_in_tells_it_in_the_language_of_the_address()
    {
        var (_, callback) = await SingleSignOnTests.SignInAsync(fixture.App, fixture.Provider, FakeOidcProvider.Person("lang-refused", "lang-refused@example.com"), lang: "fi");
        Assert.Equal(HttpStatusCode.Forbidden, callback.StatusCode);
        Assert.Contains("<html lang=\"fi\"", await callback.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_language_of_the_bar_is_taken_into_use_and_saved()
    {
        var (client, _) = await SignInAsync("lang-bar", "en");
        dashboard.Language = "fi";
        Assert.Contains("\"language\":\"fi\"", await client.GetStringAsync(new Uri(SuiteBarClient.Path, UriKind.Relative), Ct), StringComparison.Ordinal);

        using (var empty = new FormUrlEncodedContent([]))
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(new Uri(Follow, UriKind.Relative), empty, Ct)).StatusCode);
        }
        Assert.Equal("en", await PageLanguageAsync(client));

        // What the page sends does not matter: the language is the dashboard's.
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, Follow, "en")).StatusCode);
        Assert.Equal("fi", await PageLanguageAsync(client));
        Assert.Equal("fi", await SavedLanguageAsync("lang-bar"));
        // The session goes on with its bar, and the choice is not sent back.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri(SuiteBarClient.Path, UriKind.Relative), Ct)).StatusCode);
        Assert.DoesNotContain(dashboard.Requests, r => r.Method == HttpMethod.Put);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sv")]
    [InlineData("FI")]
    public async Task A_bar_without_a_known_language_changes_nothing(string? language)
    {
        var (client, _) = await SignInAsync("lang-none", "en");
        dashboard.Language = language;

        Assert.DoesNotContain("\"language\"", await client.GetStringAsync(new Uri(SuiteBarClient.Path, UriKind.Relative), Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, Follow)).StatusCode);
        Assert.Equal("en", await PageLanguageAsync(client));

        // Signed out there is no bar to follow.
        using var empty = new FormUrlEncodedContent([]);
        Assert.Equal(HttpStatusCode.BadRequest, (await SingleSignOnTests.Client(fixture.App).PostAsync(new Uri(Follow, UriKind.Relative), empty, Ct)).StatusCode);
    }

    [Fact]
    public async Task The_apps_own_switch_tells_the_dashboard_and_drops_the_kept_bar()
    {
        const string token = "token-of-the-person";
        fixture.Provider.NextAccessToken = () => token;
        var (client, _) = await SignInAsync("lang-switch", "en");
        fixture.Provider.NextAccessToken = null;
        dashboard.Language = "en";
        await client.GetStringAsync(new Uri(SuiteBarClient.Path, UriKind.Relative), Ct);
        dashboard.Requests.Clear();

        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(client, "/language", "fi")).StatusCode);

        var put = Assert.Single(dashboard.Requests);
        Assert.Equal((HttpMethod.Put, FakeDashboard.InternalUrl + "/api/suite-bar/language", "Bearer " + token, "{\"language\":\"fi\"}"),
            (put.Method, put.Url.AbsoluteUri, put.Authorization, put.Body));
        Assert.Equal("application/json", put.ContentType);
        Assert.Equal("fi", await PageLanguageAsync(client));
        // The bar is asked again at once, and it has the new language.
        Assert.Contains("\"language\":\"fi\"", await client.GetStringAsync(new Uri(SuiteBarClient.Path, UriKind.Relative), Ct), StringComparison.Ordinal);
        Assert.Equal(2, dashboard.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_switch_works_also_when_the_dashboard_does_not(bool down)
    {
        var subject = down ? "lang-down" : "lang-error";
        var (client, _) = await SignInAsync(subject, "en");
        dashboard.Language = "en";
        if (down)
        {
            dashboard.Down();
        }
        else
        {
            dashboard.Answer(HttpStatusCode.InternalServerError);
        }

        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(client, "/language", "fi")).StatusCode);

        Assert.Equal(HttpMethod.Put, Assert.Single(dashboard.Requests).Method);
        Assert.Equal("fi", await PageLanguageAsync(client));
        // The dashboard answers again, with the older choice that it knows: it does not turn the language back.
        Assert.DoesNotContain("\"language\"", await client.GetStringAsync(new Uri(SuiteBarClient.Path, UriKind.Relative), Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, Follow)).StatusCode);
        Assert.Equal("fi", await SavedLanguageAsync(subject));

        // The next choice gets through, and the app follows the suite again.
        await PostAsync(client, "/language", "en");
        Assert.Contains("\"language\":\"en\"", await client.GetStringAsync(new Uri(SuiteBarClient.Path, UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_that_was_on_its_way_during_the_switch_does_not_turn_the_language_back()
    {
        var (_, callback) = await SignInAsync("lang-race", "en");
        var user = Session(callback);
        var bar = fixture.App.Services.GetRequiredService<SuiteBarClient>();
        var asked = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        dashboard.Answers.Enqueue(async ct =>
        {
            asked.SetResult();
            await release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"contract": 1, "unread": 0, "unreadText": "0 unread", "language": "en"}""", Encoding.UTF8, "application/json"),
            };
        });

        var early = bar.GetAsync(user, "en", Ct);
        await asked.Task.WaitAsync(Ct);
        await bar.ChooseLanguageAsync(user, "fi", Ct);
        release.SetResult();

        Assert.Null((await early)!.Language);
        Assert.Equal("fi", (await bar.GetAsync(user, "en", Ct))!.Language);
        Assert.Equal(3, dashboard.Requests.Count);
    }
}

/// <summary>Without the suite the app's language is its own, and nothing is sent anywhere.</summary>
public sealed class LanguageWithoutTheSuiteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("without the suite address")]
    [InlineData("without single sign-on")]
    [InlineData("isolated")]
    public async Task The_switch_works_and_sends_nothing(string mode)
    {
        using var provider = new FakeOidcProvider();
        using var dashboard = new FakeDashboard { Language = "en" };
        var settings = FakeOidcProvider.Settings(localLogin: true);
        switch (mode)
        {
            case "without the suite address":
                settings.Remove("SUITE_URL");
                break;
            case "without single sign-on":
                settings = new() { ["SUITE_URL"] = settings["SUITE_URL"] };
                break;
            default:
                settings["ISOLATED_MODE"] = "true";
                break;
        }
        await using var app = await WebApp.StartAsync(settings.ContainsKey("OIDC_ISSUER") ? provider : null, settings, services => services.AddHttpClient(SuiteBarClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new ForwardingHandler(dashboard)));
        HttpClient client;
        if (mode == "without the suite address")
        {
            (client, _) = await SingleSignOnTests.SignInAsync(app, provider, FakeOidcProvider.Person("lang-alone", "lang-alone@example.com", "employee"));
        }
        else
        {
            // Without an administrator with a password the app asks for the first setup.
            await app.UserAsync("Ada", UserRole.Admin);
            client = await app.SignInAsync(await app.UserAsync("Emma"));
        }

        async Task<HttpResponseMessage> PostAsync(string path)
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = SingleSignOnTests.Antiforgery().Match(await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct)).Groups[1].Value,
                ["language"] = "fi",
            });
            return await client.PostAsync(new Uri(path, UriKind.Relative), form, Ct);
        }
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync("/language")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(SuiteBarClient.Path + "/language")).StatusCode);
        Assert.Contains("<html lang=\"fi\"", await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct), StringComparison.Ordinal);
        Assert.Empty(dashboard.Requests);
    }
}
