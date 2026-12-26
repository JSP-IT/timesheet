using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Timesheet.Auth;
using Timesheet.Data;
using Timesheet.Suite;

namespace Timesheet.Tests;

/// <summary>An app with single sign-on next to passwords, and the fake provider.</summary>
public sealed class BackchannelLogoutFixture : IAsyncLifetime
{
    public FakeOidcProvider Provider { get; } = new();

    public WebApp App { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        App = await WebApp.StartAsync(Provider, FakeOidcProvider.Settings(localLogin: true));
        await App.UserAsync("Eero");
        await App.UserAsync("Eila");
        await App.UserAsync("Paula");
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        Provider.Dispose();
    }
}

/// <summary>Signing out at the provider ends the app's sessions that came from there (OpenID Connect Back-Channel Logout).</summary>
public sealed class BackchannelLogoutTests(BackchannelLogoutFixture fixture) : IClassFixture<BackchannelLogoutFixture>
{
    private const string LogoutEvent = "http://schemas.openid.net/event/backchannel-logout";

    private readonly WebApp app = fixture.App;
    private readonly FakeOidcProvider provider = fixture.Provider;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Uri Page(string path) => new(path, UriKind.Relative);

    /// <summary>The claims of a person's ID token, in the provider's session with the given id.</summary>
    private static Dictionary<string, object?> Person(string subject, string sessionId, string? email = null) =>
        new(FakeOidcProvider.Person(subject, email ?? subject + "@example.com", "employee")) { ["sid"] = sessionId };

    /// <summary>Signs in with single sign-on in a browser of its own.</summary>
    private async Task<HttpClient> SignInAsync(Dictionary<string, object?> person)
    {
        var (client, callback) = await SingleSignOnTests.SignInAsync(app, provider, person);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.True(await IsSignedInAsync(client));
        return client;
    }

    private async Task<HttpClient> PasswordSignInAsync(string email)
    {
        var client = app.Client();
        var page = await client.GetStringAsync(Page("/login"), Ct);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["__RequestVerificationToken"] = SingleSignOnTests.Antiforgery().Match(page).Groups[1].Value,
            ["Input.Email"] = email,
            ["Input.Password"] = WebApp.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, (await client.PostAsync(Page("/login"), form, Ct)).StatusCode);
        Assert.True(await IsSignedInAsync(client));
        return client;
    }

    private static async Task<bool> IsSignedInAsync(HttpClient client)
    {
        var page = await client.GetAsync(Page("/account"), Ct);
        if (page.StatusCode != HttpStatusCode.OK)
        {
            // The same as with a session that has expired.
            Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
            Assert.Contains("/login", page.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }
        return page.StatusCode == HttpStatusCode.OK;
    }

    /// <summary>The claims of a logout token, as Keycloak sends them.</summary>
    private static Dictionary<string, object?> Logout(string? sessionId, string? subject)
    {
        var claims = new Dictionary<string, object?>
        {
            ["aud"] = FakeOidcProvider.ClientId,
            ["jti"] = Guid.NewGuid().ToString(),
            ["typ"] = "Logout",
            ["events"] = new Dictionary<string, object> { [LogoutEvent] = new Dictionary<string, object>() },
        };
        if (sessionId is not null)
        {
            claims["sid"] = sessionId;
        }
        if (subject is not null)
        {
            claims["sub"] = subject;
        }
        return claims;
    }

    private static async Task<HttpResponseMessage> PostAsync(WebApp app, string token)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = token });
        // A caller of its own, without cookies, at the app's internal address.
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false, BaseAddress = new Uri("http://timesheet:8080") });
        return await client.PostAsync(Page(BackchannelLogout.Path), form, Ct);
    }

    private async Task EndAsync(Dictionary<string, object?> claims)
    {
        var response = await PostAsync(app, provider.Sign(claims));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(Ct));
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    private static async Task RefusedAsync(HttpResponseMessage response, string what)
    {
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{what}: {response.StatusCode}");
        Assert.Equal("""{"error":"invalid_request"}""", await response.Content.ReadAsStringAsync(Ct));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private Task<TimesheetDbContext> DbAsync() => app.Services.GetRequiredService<IDbContextFactory<TimesheetDbContext>>().CreateDbContextAsync(Ct);

    [Fact]
    public async Task Signing_out_at_the_provider_ends_the_sessions_of_that_session_only()
    {
        var phone = await SignInAsync(Person("sub-many", "sid-phone", "eero@example.com"));
        var laptop = await SignInAsync(Person("sub-many", "sid-laptop", "eero@example.com"));
        var laptopAgain = await SignInAsync(Person("sub-many", "sid-laptop", "eero@example.com"));
        var other = await SignInAsync(Person("sub-someone", "sid-someone"));
        var password = await PasswordSignInAsync("eero@example.com");
        var tokens = app.Services.GetRequiredService<SuiteTokenStore>();
        var kept = tokens.Count;

        await EndAsync(Logout("sid-laptop", "sub-many"));

        Assert.False(await IsSignedInAsync(laptop));
        Assert.False(await IsSignedInAsync(laptopAgain));
        Assert.Equal(kept - 2, tokens.Count);
        foreach (var client in new[] { phone, other, password })
        {
            Assert.True(await IsSignedInAsync(client));
        }

        // Told twice, or about a session that the app does not have: nothing more happens.
        await EndAsync(new(Logout("sid-laptop", "sub-many")) { ["iat"] = DateTimeOffset.UtcNow.AddSeconds(5).ToUnixTimeSeconds() });
        await EndAsync(Logout("sid-unknown", "sub-many"));
        Assert.True(await IsSignedInAsync(phone));

        // It is in the database, for longer than a cookie lives, so a restart does not bring the session back.
        await using (var db = await DbAsync())
        {
            var ended = await db.EndedSessions.SingleAsync(e => e.SessionId == "sid-laptop", Ct);
            Assert.True(ended.ExpiresAt >= app.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddDays(30).AddMinutes(-5).ToUnixTimeSeconds());
            Assert.Null(ended.Subject);
            await db.EndedSessions.Where(e => e.SessionId == "sid-unknown").ExecuteUpdateAsync(s => s.SetProperty(e => e.ExpiresAt, 0), Ct);
        }

        // The person signs in again, in a new session at the provider. Old rows are removed on the way.
        Assert.True(await IsSignedInAsync(await SignInAsync(Person("sub-many", "sid-new", "eero@example.com"))));
        await EndAsync(Logout("sid-another", null));
        await using (var db = await DbAsync())
        {
            Assert.False(await db.EndedSessions.AnyAsync(e => e.SessionId == "sid-unknown", Ct));
        }
    }

    [Fact]
    public async Task Without_a_session_id_all_the_sessions_of_the_person_from_single_sign_on_end()
    {
        var now = DateTimeOffset.UtcNow;
        var old = now.AddSeconds(-60).ToUnixTimeSeconds();
        var first = await SignInAsync(new(Person("sub-all", "sid-all-1", "eila@example.com")) { ["iat"] = old });
        var second = await SignInAsync(new(Person("sub-all", "sid-all-2", "eila@example.com")) { ["iat"] = old });
        var other = await SignInAsync(new(Person("sub-not-all", "sid-not-all")) { ["iat"] = old });
        var password = await PasswordSignInAsync("eila@example.com");

        await EndAsync(new(Logout(null, "sub-all")) { ["iat"] = now.AddSeconds(-30).ToUnixTimeSeconds() });

        Assert.False(await IsSignedInAsync(first));
        Assert.False(await IsSignedInAsync(second));
        Assert.True(await IsSignedInAsync(other));
        Assert.True(await IsSignedInAsync(password));
        // A session that starts after it is a new one.
        Assert.True(await IsSignedInAsync(await SignInAsync(Person("sub-all", "sid-all-3", "eila@example.com"))));
    }

    [Fact]
    public async Task Tokens_that_are_not_valid_logout_tokens_end_nothing()
    {
        var person = Person("sub-target", "sid-target");
        var session = await SignInAsync(person);
        var good = Logout("sid-target", "sub-target");
        Dictionary<string, object?> With(string name, object? value) => new(good) { [name] = value };
        Dictionary<string, object?> Without(params string[] names) => good.Where(c => !names.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value);
        var signed = provider.Sign(good).Split('.');
        var bad = new Dictionary<string, string>
        {
            ["empty"] = "",
            ["garbage"] = "not.a.token",
            ["no signature"] = Base64UrlEncoder.Encode("""{"alg":"none","typ":"JWT"}""") + "." + signed[1] + ".",
            ["signature cut off"] = signed[0] + "." + signed[1] + ".",
            ["unknown key"] = provider.SignWithUnknownKey(good),
            ["bad signature"] = provider.SignWithBadSignature(good),
            ["wrong issuer"] = provider.Sign(With("iss", "http://elsewhere.example.test/realms/suite")),
            ["wrong audience"] = provider.Sign(With("aud", "another-app")),
            ["expired"] = provider.Sign(With("exp", DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds())),
            ["issued in the future"] = provider.Sign(new(good) { ["iat"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), ["exp"] = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds() }),
            ["no events"] = provider.Sign(Without("events")),
            ["another event"] = provider.Sign(With("events", new Dictionary<string, object> { ["http://example.test/event"] = new Dictionary<string, object>() })),
            ["events as text"] = provider.Sign(With("events", LogoutEvent)),
            ["with a nonce"] = provider.Sign(With("nonce", "abc")),
            ["no session and no person"] = provider.Sign(Without("sid", "sub")),
            ["empty session id"] = provider.Sign(With("sid", "")),
            ["session id is a number"] = provider.Sign(With("sid", 1)),
            ["too long session id"] = provider.Sign(With("sid", new string('x', 256))),
            ["the session's own ID token"] = provider.Sign(person),
            ["ID token without its nonce"] = provider.Sign(Person("sub-target", "sid-target")),
        };
        foreach (var (what, token) in bad)
        {
            await RefusedAsync(await PostAsync(app, token), what);
        }

        // Nor requests that carry no token where it should be.
        var client = app.Client();
        var valid = provider.Sign(good);
        using (var json = JsonContent.Create(new { logout_token = valid }))
        {
            await RefusedAsync(await client.PostAsync(Page(BackchannelLogout.Path), json, Ct), "JSON");
        }
        using (var nothing = new FormUrlEncodedContent([]))
        {
            await RefusedAsync(await client.PostAsync(Page(BackchannelLogout.Path + "?logout_token=" + valid), nothing, Ct), "in the address");
        }
        using (var large = new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = valid, ["more"] = new string('x', BackchannelLogout.MaxBodyBytes) }))
        {
            await RefusedAsync(await client.PostAsync(Page(BackchannelLogout.Path), large, Ct), "too large");
        }

        Assert.True(await IsSignedInAsync(session));
        await using (var db = await DbAsync())
        {
            Assert.False(await db.EndedSessions.AnyAsync(e => e.SessionId == "sid-target" || e.Subject == "sub-target", Ct));
        }
        // The same claims with nothing wrong do end the session.
        await EndAsync(good);
        Assert.False(await IsSignedInAsync(session));
    }

    [Fact]
    public async Task An_open_page_ends_at_its_next_check()
    {
        var person = Person("sub-open", "sid-open");
        await SignInAsync(person);
        // The claims of an open page come from the cookie, whose ID token names the provider's session. So a session that
        // started before the app knew about this has them too.
        await using var db = await DbAsync();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.OidcSubject == "sub-open", Ct);
        var page = AccountService.Principal(user);
        var cookie = new AuthenticationProperties();
        cookie.StoreTokens([new AuthenticationToken { Name = "id_token", Value = provider.Sign(person) }]);
        BackchannelLogout.NameSession(page, cookie);
        var accounts = app.Services.GetRequiredService<AccountService>();
        Assert.NotNull(await accounts.ValidateAsync(page, Ct));

        await EndAsync(Logout("sid-open", null));

        Assert.Null(await accounts.ValidateAsync(page, Ct));
        // A session with a password has no ID token, and stays.
        var local = AccountService.Principal(user);
        BackchannelLogout.NameSession(local, new AuthenticationProperties());
        Assert.NotNull(await accounts.ValidateAsync(local, Ct));
    }

    [Fact]
    public async Task Changing_the_password_keeps_the_session_tied_to_the_provider()
    {
        var client = await SignInAsync(Person("sub-password", "sid-password", "paula@example.com"));
        var page = await client.GetStringAsync(Page("/account/password"), Ct);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "password",
            ["__RequestVerificationToken"] = SingleSignOnTests.Antiforgery().Match(page).Groups[1].Value,
            ["Input.Current"] = WebApp.Password,
            ["Input.New"] = "another long password",
            ["Input.Repeat"] = "another long password",
        });
        var changed = await client.PostAsync(Page("/account/password"), form, Ct);
        Assert.Contains(changed.Headers.GetValues("Set-Cookie"), c => c.StartsWith("ts.auth=", StringComparison.Ordinal));
        Assert.True(await IsSignedInAsync(client));

        await EndAsync(Logout("sid-password", null));
        Assert.False(await IsSignedInAsync(client));
    }

    [Fact]
    public async Task Tokens_with_unknown_keys_do_not_make_the_app_fetch_the_keys_every_time()
    {
        using var p = new FakeOidcProvider();
        await using var own = await WebApp.StartAsync(p, FakeOidcProvider.Settings(localLogin: false));
        for (var i = 0; i < 10; i++)
        {
            await RefusedAsync(await PostAsync(own, p.SignWithUnknownKey(Logout("sid-" + i, null))), "unknown key");
        }
        Assert.InRange(p.KeyRequests, 1, 2);
        // A real sign-out still gets through.
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(own, p.Sign(Logout("sid-real", null)))).StatusCode);
    }

    [Fact]
    public async Task Without_the_providers_keys_the_answer_is_503()
    {
        using var p = new FakeOidcProvider { Unreachable = true };
        await using var own = await WebApp.StartAsync(p, FakeOidcProvider.Settings(localLogin: false));
        var response = await PostAsync(own, p.Sign(Logout("sid-1", null)));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("""{"error":"unavailable"}""", await response.Content.ReadAsStringAsync(Ct));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task Without_single_sign_on_there_is_no_such_address()
    {
        await using var plain = await WebApp.StartAsync();
        var response = await PostAsync(plain, provider.Sign(Logout("sid-1", null)));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(Ct));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }
}
