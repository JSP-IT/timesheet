using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Timesheet.Auth;
using Timesheet.Domain;
using Timesheet.Suite;
using Timesheet.Work;
using static Timesheet.Tests.TestApp;

namespace Timesheet.Tests;

public sealed class SsoIdentityTests
{
    [Theory]
    [InlineData(new string[0], null)]
    [InlineData(new[] { "unknown", "manage-account" }, null)]
    [InlineData(new[] { "employee" }, UserRole.Employee)]
    [InlineData(new[] { "employee", "supervisor" }, UserRole.Supervisor)]
    [InlineData(new[] { "supervisor", "admin", "employee" }, UserRole.Admin)]
    [InlineData(new[] { "Admin", "employee" }, UserRole.Admin)]
    [InlineData(new[] { " SUPERVISOR ", "viewer" }, UserRole.Supervisor)]
    public void The_most_privileged_known_role_wins(string[] roles, UserRole? expected) => Assert.Equal(expected, SsoIdentity.RoleFor(roles));

    [Fact]
    public void Claims_are_read_from_a_token_without_claim_mapping()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "sub-1"),
            new Claim("email", "a@example.com"),
            new Claim("email_verified", "true"),
            new Claim("preferred_username", "alice"),
            new Claim("resource_access", """{"timesheet":{"roles":["admin"]},"other-app":{"roles":["employee"]}}""", "JSON"),
        ], "test"));
        var identity = SsoIdentity.FromClaims(principal, "timesheet")!;
        Assert.Equal(("sub-1", "a@example.com", true, "alice"), (identity.Subject, identity.Email, identity.EmailVerified, identity.Name));
        Assert.Equal(UserRole.Admin, identity.Role);

        // The roles of another client do not count, and a malformed claim gives no roles.
        Assert.Null(SsoIdentity.FromClaims(principal, "another-client")!.Role);
        var malformed = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "x"), new Claim("resource_access", "{not json")], "test"));
        Assert.Empty(SsoIdentity.FromClaims(malformed, "timesheet")!.Roles);
        Assert.False(SsoIdentity.FromClaims(malformed, "timesheet")!.EmailVerified);

        // Without a subject there is no identity.
        Assert.Null(SsoIdentity.FromClaims(new ClaimsPrincipal(new ClaimsIdentity([new Claim("email", "a@example.com")], "test")), "timesheet"));
    }
}

public sealed class SuiteSettingsTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static SuiteSettings Load(Dictionary<string, string?> values) => SuiteSettings.Load(Config(values));

    [Fact]
    public void Without_settings_single_sign_on_is_off_and_passwords_work()
    {
        var s = Load([]);
        Assert.False(s.Enabled);
        Assert.True(s.LocalLogin);
        Assert.Equal("timesheet", s.ClientId);
        Assert.Equal("", s.IssuerOrigin);
    }

    [Fact]
    public void Single_sign_on_settings_are_read_and_trimmed()
    {
        var secretFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(secretFile, "from-file\n");
            var s = Load(new()
            {
                ["OIDC_ISSUER"] = "https://auth.example.com/realms/suite/",
                ["OIDC_CLIENT_SECRET_FILE"] = secretFile,
                ["AUTH_LOCAL_LOGIN"] = "false",
                ["PUBLIC_URL"] = "https://timesheet.example.com/",
                ["SUITE_URL"] = "https://example.com/",
            });
            Assert.True(s.Enabled);
            Assert.False(s.LocalLogin);
            Assert.Equal(("https://auth.example.com/realms/suite", "from-file"), (s.Issuer, s.ClientSecret));
            Assert.Equal(("https://timesheet.example.com/auth/oidc/callback", "https://timesheet.example.com/"), (s.RedirectUri, s.PostLogoutRedirectUri));
            Assert.Equal(("https://example.com", "https://auth.example.com"), (s.SuiteUrl, s.IssuerOrigin));
        }
        finally
        {
            File.Delete(secretFile);
        }
    }

    [Fact]
    public void The_suite_bar_needs_single_sign_on_and_the_suite_url_and_calls_the_internal_address()
    {
        var sso = new Dictionary<string, string?>
        {
            ["OIDC_ISSUER"] = "https://auth.example.com/realms/suite",
            ["OIDC_CLIENT_SECRET"] = "secret",
            ["PUBLIC_URL"] = "https://timesheet.example.com",
        };
        Assert.False(Load(new(sso)).SuiteBarEnabled);
        Assert.False(Load(new(sso)).KeepsTokens);
        Assert.False(Load(new() { ["SUITE_URL"] = "https://apps.example.com" }).SuiteBarEnabled);

        var bar = Load(new(sso) { ["SUITE_URL"] = "https://apps.example.com/" });
        Assert.Equal((true, true, "https://apps.example.com"), (bar.SuiteBarEnabled, bar.KeepsTokens, bar.SuiteApiUrl));
        var inside = Load(new(sso) { ["SUITE_URL"] = "https://apps.example.com", ["SUITE_INTERNAL_URL"] = "http://portal:8080/" });
        Assert.Equal(("http://portal:8080", "https://apps.example.com"), (inside.SuiteApiUrl, inside.SuiteUrl));
        // Looking up customers alone needs the tokens too.
        Assert.True(Load(new(sso) { ["SUITE_DIRECTORY_URL"] = "http://quotation:8080" }).KeepsTokens);

        var e = Assert.Throws<InvalidOperationException>(() => Load(new(sso) { ["SUITE_URL"] = "https://apps.example.com", ["SUITE_INTERNAL_URL"] = "portal:8080" }));
        Assert.Contains("SUITE_INTERNAL_URL must start with", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "false", null, null, "AUTH_LOCAL_LOGIN=false needs single sign-on")]
    [InlineData("https://auth.example.com/realms/suite", null, null, "secret", "PUBLIC_URL is required")]
    [InlineData("https://auth.example.com/realms/suite", null, "https://timesheet.example.com", null, "OIDC_CLIENT_SECRET")]
    [InlineData("auth.example.com", null, "https://timesheet.example.com", "secret", "OIDC_ISSUER must start with")]
    [InlineData(null, "maybe", null, null, "AUTH_LOCAL_LOGIN must be true or false")]
    public void Inconsistent_settings_stop_the_start(string? issuer, string? localLogin, string? publicUrl, string? secret, string message)
    {
        var e = Assert.Throws<InvalidOperationException>(() => Load(new()
        {
            ["OIDC_ISSUER"] = issuer,
            ["AUTH_LOCAL_LOGIN"] = localLogin,
            ["PUBLIC_URL"] = publicUrl,
            ["OIDC_CLIENT_SECRET"] = secret,
        }));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fi", "fi")]
    [InlineData("en-GB,en;q=0.8", "en")]
    [InlineData("sv-SE, en;q=0.5", "en")]
    [InlineData("fi;q=0.1, en;q=0.9", "en")]
    [InlineData("de", "fi")]
    [InlineData("", "fi")]
    public void The_language_of_an_answer_follows_accept_language(string header, string expected) =>
        Assert.Equal(expected, SingleSignOn.Language(header, "fi"));
}

public sealed class SsoLinkingTests : IAsyncLifetime
{
    private TestApp app = null!;

    public async ValueTask InitializeAsync() => app = await CreateAsync();

    public ValueTask DisposeAsync() => app.DisposeAsync();

    [Fact]
    public async Task People_are_linked_by_subject_then_verified_email_or_created()
    {
        var anna = await UserAsync("Anna");
        await UserAsync("Taken");

        // The email of an existing user is linked only when the provider has verified it.
        var unverified = await app.Accounts.LinkSingleSignOnAsync("s1", "Anna@Example.com", emailVerified: false, "Anna A", UserRole.Admin, "fi", signIn: true);
        Assert.Equal(SsoLinkOutcome.EmailUnverified, unverified.Outcome);
        Assert.Null((await app.Accounts.GetAsync(anna.Id))!.OidcSubject);

        var linked = await app.Accounts.LinkSingleSignOnAsync("s1", "anna@example.com", emailVerified: true, "Anna A", UserRole.Admin, "fi", signIn: true);
        Assert.Equal(SsoLinkOutcome.Success, linked.Outcome);
        Assert.Equal((anna.Id, "s1", UserRole.Admin, "Anna A", true, "en"),
            (linked.User!.Id, linked.User.OidcSubject, linked.User.Role, linked.User.Name, linked.User.HasPassword, linked.User.Locale));
        Assert.NotEqual(anna.SecurityStamp, linked.User.SecurityStamp);
        Assert.Equal(StartTime.UtcDateTime, linked.User.LastLoginUtc);

        // Another subject with the same email address is refused.
        Assert.Equal(SsoLinkOutcome.EmailLinkedToOther,
            (await app.Accounts.LinkSingleSignOnAsync("s2", "anna@example.com", emailVerified: true, null, UserRole.Employee, "fi", signIn: true)).Outcome);

        // By subject a changed address is taken over, unless another user has it.
        var moved = await app.Accounts.LinkSingleSignOnAsync("s1", "anna.new@example.com", emailVerified: false, "Anna A", UserRole.Admin, "fi", signIn: true);
        Assert.Equal("anna.new@example.com", moved.User!.Email);
        var taken = await app.Accounts.LinkSingleSignOnAsync("s1", "taken@example.com", emailVerified: true, "Anna A", UserRole.Admin, "fi", signIn: true);
        Assert.Equal("anna.new@example.com", taken.User!.Email);

        // A new person gets a user without a password, in the language of the request, who cannot use a password.
        var created = await app.Accounts.LinkSingleSignOnAsync("s3", "new@example.com", emailVerified: false, " ", UserRole.Employee, "fi", signIn: false);
        Assert.Equal(("new@example.com", "new@example.com", false, true, "fi"),
            (created.User!.Email, created.User.Name, created.User.HasPassword, created.User.IsActive, created.User.Locale));
        Assert.Null(created.User.LastLoginUtc);
        Assert.Equal(LoginOutcome.Invalid, (await app.Accounts.LoginAsync("new@example.com", "")).Outcome);
        Assert.Null(await app.Accounts.ChangePasswordAsync(created.User.Id, "", "a long enough password"));
    }

    [Fact]
    public async Task The_provider_may_demote_the_last_administrator_but_not_reactivate_a_user()
    {
        var admin = (await app.Accounts.LinkSingleSignOnAsync("admin", "admin@example.com", true, "Admin", UserRole.Admin, "en", signIn: true)).User!;
        var other = (await app.Accounts.LinkSingleSignOnAsync("other", "other@example.com", true, "Other", UserRole.Admin, "en", signIn: true)).User!;
        await app.Accounts.LinkSingleSignOnAsync("other", "other@example.com", true, "Other", UserRole.Employee, "en", signIn: true);

        // An administrator in the app cannot remove the last administrator...
        var form = new UserForm { Name = "Admin", Email = admin.Email, Role = UserRole.Employee };
        Assert.Equal("own_account", (await Assert.ThrowsAsync<WorkException>(() => app.Admin.SaveUserAsync(Actor.For(admin), admin.Id, form))).Key);

        // ...but the provider decides the role.
        var demoted = await app.Accounts.LinkSingleSignOnAsync("admin", "admin@example.com", true, "Admin", UserRole.Employee, "en", signIn: true);
        Assert.Equal(UserRole.Employee, demoted.User!.Role);

        await using (var db = await app.DbAsync())
        {
            await db.Users.Where(u => u.Id == other.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
        }
        Assert.Equal(SsoLinkOutcome.Inactive,
            (await app.Accounts.LinkSingleSignOnAsync("other", "other@example.com", true, "Other", UserRole.Admin, "en", signIn: true)).Outcome);
        Assert.Equal(UserRole.Employee, (await app.Accounts.GetAsync(other.Id))!.Role);
    }

    [Fact]
    public async Task First_requests_at_the_same_time_add_one_user_and_a_new_role_is_in_the_audit_trail()
    {
        Task<SsoLinkResult> Link(UserRole role) => app.Accounts.LinkSingleSignOnAsync("same", "same@example.com", true, "Same", role, "en", signIn: false);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Link(UserRole.Employee))));
        Assert.All(results, r => Assert.Equal(SsoLinkOutcome.Success, r.Outcome));
        var id = Assert.Single(results.Select(r => r.User!.Id).Distinct());
        await Link(UserRole.Supervisor);
        await Link(UserRole.Supervisor);

        await using var db = await app.DbAsync();
        var rows = await db.AuditEntries.Where(a => a.Action == "user.sso").OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(["role:Employee", "role:Supervisor"], rows.Select(r => r.Detail));
        Assert.All(rows, r => Assert.Equal(id, r.ActorId));
    }

    private async Task<User> UserAsync(string name)
    {
        await using var db = await app.DbAsync();
        var user = new User { Name = name, Email = name.ToLowerInvariant() + "@example.com", Locale = "en", PasswordHash = "not a real hash" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }
}

/// <summary>An app with single sign-on only (AUTH_LOCAL_LOGIN=false), the fake provider, an administrator and an employee.</summary>
public sealed class SsoOnlyFixture : IAsyncLifetime
{
    public FakeOidcProvider Provider { get; } = new();

    public WebApp App { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        App = await WebApp.StartAsync(Provider, FakeOidcProvider.Settings(localLogin: false));
        await App.UserAsync("Admin", UserRole.Admin);
        await App.UserAsync("Employee");
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        Provider.Dispose();
    }
}

public sealed partial class SingleSignOnTests(SsoOnlyFixture fixture) : IClassFixture<SsoOnlyFixture>
{
    private readonly WebApp app = fixture.App;
    private readonly FakeOidcProvider provider = fixture.Provider;

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    internal static partial Regex Antiforgery();

    internal static HttpClient Client(WebApp app) => app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>Starts single sign-on like a browser and returns the parameters of the authorization request.</summary>
    internal static async Task<(HttpClient Client, Dictionary<string, string> Query)> StartAsync(WebApp app, string next = "/account", string? language = null, string? lang = null)
    {
        var client = Client(app);
        if (language is not null)
        {
            client.DefaultRequestHeaders.Add("Accept-Language", language);
        }
        var start = await client.GetAsync(new Uri("/auth/oidc/login?next=" + Uri.EscapeDataString(next) + (lang is null ? "" : "&lang=" + Uri.EscapeDataString(lang)), UriKind.Relative));
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var location = start.Headers.Location!;
        Assert.StartsWith(FakeOidcProvider.AuthorizationEndpoint + "?", location.AbsoluteUri, StringComparison.Ordinal);
        var query = QueryHelpers.ParseQuery(location.Query).ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
        return (client, query);
    }

    /// <summary>Runs the browser side of single sign-on with an ID token made from the claims.</summary>
    internal static async Task<(HttpClient Client, HttpResponseMessage Callback)> SignInAsync(WebApp app, FakeOidcProvider provider,
        Dictionary<string, object?> claims, string next = "/account", string? language = null, string? lang = null)
    {
        var (client, query) = await StartAsync(app, next, language, lang: lang);
        claims.TryAdd("nonce", query["nonce"]);
        var code = provider.IssueCode(provider.Sign(claims), query["code_challenge"]);
        var callback = await client.GetAsync(new Uri($"/auth/oidc/callback?code={code}&state={Uri.EscapeDataString(query["state"])}", UriKind.Relative));
        return (client, callback);
    }

    /// <summary>Path and query of a redirect, which may be absolute ("http://localhost/x") or relative.</summary>
    internal static string Location(HttpResponseMessage response)
    {
        var location = response.Headers.Location ?? throw new InvalidOperationException($"No redirect ({response.StatusCode})");
        return location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString;
    }

    /// <summary>The text of a page, with character references decoded.</summary>
    internal static async Task<string> TextAsync(HttpResponseMessage response) => WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

    internal static async Task<List<User>> UsersAsync(WebApp app)
    {
        await using var db = await app.DbAsync();
        return await db.Users.AsNoTracking().ToListAsync();
    }

    private static bool SetsSessionCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
        && cookies.Any(c => c.StartsWith("ts.auth=", StringComparison.Ordinal) && !c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

    private async Task<HttpResponseMessage> SummaryAsync(string? token, string? language = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/suite/summary", UriKind.Relative));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        if (language is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept-Language", language);
        }
        return await Client(app).SendAsync(request);
    }

    [Fact]
    public async Task The_authorization_request_uses_pkce_state_nonce_and_the_public_redirect_uri()
    {
        var start = await Client(app).GetAsync(new Uri("/auth/oidc/login?next=%2Faccount", UriKind.Relative));
        var cookies = start.Headers.GetValues("Set-Cookie").ToList();
        foreach (var prefix in new[] { "ts.oidc.state.", "ts.oidc.nonce." })
        {
            var cookie = Assert.Single(cookies, c => c.StartsWith(prefix, StringComparison.Ordinal));
            Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        }

        var (_, query) = await StartAsync(app);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal(FakeOidcProvider.ClientId, query["client_id"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        // Not form_post: the provider's cross-site POST would not carry the SameSite=Lax state and nonce cookies.
        Assert.True(!query.TryGetValue("response_mode", out var mode) || mode == "query", $"response_mode={mode}");
        Assert.Equal("openid profile email", query["scope"]);
        Assert.Equal(FakeOidcProvider.PublicUrl + "/auth/oidc/callback", query["redirect_uri"]);
        Assert.False(string.IsNullOrEmpty(query["code_challenge"]));
        Assert.False(string.IsNullOrEmpty(query["state"]));
        Assert.False(string.IsNullOrEmpty(query["nonce"]));
    }

    [Fact]
    public async Task A_new_person_gets_a_user_with_the_role_from_the_token()
    {
        var (client, callback) = await SignInAsync(app, provider, FakeOidcProvider.Person("sub-new", "new.person@example.com", "employee", "unknown"),
            "/week/2027-W05", "fi-FI,fi;q=0.9");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/week/2027-W05", callback.Headers.Location!.OriginalString);
        // The session cookie must reach the first page after the provider's cross-site redirect.
        Assert.Contains(callback.Headers.GetValues("Set-Cookie"), c => c.StartsWith("ts.auth=", StringComparison.Ordinal) && c.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase));

        var page = await client.GetAsync(new Uri("/account", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Test sub-new", await TextAsync(page), StringComparison.Ordinal);
        // An employee, not a supervisor or an administrator.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(new Uri("/admin/teams", UriKind.Relative))).StatusCode);

        var user = (await UsersAsync(app)).Single(u => u.Email == "new.person@example.com");
        Assert.Equal(("sub-new", UserRole.Employee, false, "fi"), (user.OidcSubject, user.Role, user.HasPassword, user.Locale));
        Assert.NotNull(user.LastLoginUtc);
    }

    [Fact]
    public async Task An_existing_user_is_linked_by_verified_email_and_takes_the_role_and_name_from_the_token()
    {
        var claims = FakeOidcProvider.Person("sub-employee", "employee@example.com", "ADMIN", "employee");
        claims["name"] = "Emma From Keycloak";
        var (client, callback) = await SignInAsync(app, provider, claims);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/admin/users", UriKind.Relative))).StatusCode);

        var user = (await UsersAsync(app)).Single(u => u.Email == "employee@example.com");
        Assert.Equal(("sub-employee", UserRole.Admin, "Emma From Keycloak", true), (user.OidcSubject, user.Role, user.Name, user.HasPassword));

        // The next sign-in with a lower role replaces the role, and the earlier session with the higher role ends.
        var (_, again) = await SignInAsync(app, provider, FakeOidcProvider.Person("sub-employee", "employee@example.com", "supervisor"));
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Equal(UserRole.Supervisor, (await UsersAsync(app)).Single(u => u.Email == "employee@example.com").Role);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync(new Uri("/account", UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task People_without_access_are_refused_with_a_translated_page_and_no_session()
    {
        var (_, noRole) = await SignInAsync(app, provider, FakeOidcProvider.Person("sub-norole", "norole@example.com"), language: "fi");
        Assert.Equal(HttpStatusCode.Forbidden, noRole.StatusCode);
        Assert.Contains("Sinulla ei ole pääsyä tähän sovellukseen", await TextAsync(noRole), StringComparison.Ordinal);
        Assert.False(SetsSessionCookie(noRole));

        var otherClient = FakeOidcProvider.Person("sub-other", "other.client@example.com");
        otherClient["resource_access"] = new Dictionary<string, object> { ["another-app"] = new Dictionary<string, object> { ["roles"] = new[] { "admin" } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await SignInAsync(app, provider, otherClient)).Callback.StatusCode);

        var unverified = FakeOidcProvider.Person("sub-unverified", "admin@example.com", "admin");
        unverified["email_verified"] = false;
        var (_, conflict) = await SignInAsync(app, provider, unverified);
        Assert.Equal(HttpStatusCode.Forbidden, conflict.StatusCode);
        Assert.Contains("could not be linked to your account", await TextAsync(conflict), StringComparison.Ordinal);
        Assert.False(SetsSessionCookie(conflict));

        var noEmail = FakeOidcProvider.Person("sub-noemail", "", "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await SignInAsync(app, provider, noEmail)).Callback.StatusCode);
        Assert.DoesNotContain(await UsersAsync(app), u => u.OidcSubject is "sub-unverified" or "sub-norole" or "sub-noemail");
    }

    [Fact]
    public async Task A_deactivated_user_stays_out()
    {
        var (_, first) = await SignInAsync(app, provider, FakeOidcProvider.Person("sub-leaver", "leaver@example.com", "employee"));
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        await using (var db = await app.DbAsync())
        {
            await db.Users.Where(u => u.OidcSubject == "sub-leaver").ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
        }

        var (_, again) = await SignInAsync(app, provider, FakeOidcProvider.Person("sub-leaver", "leaver@example.com", "admin"), language: "fi");
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
        Assert.Contains("passiivinen", await TextAsync(again), StringComparison.Ordinal);
        Assert.False(SetsSessionCookie(again));
        Assert.Equal(HttpStatusCode.Forbidden, (await SummaryAsync(provider.Sign(FakeOidcProvider.Person("sub-leaver", "leaver@example.com", "employee")))).StatusCode);
    }

    public static TheoryData<string> BadIdTokens => ["wrong issuer", "wrong audience", "expired", "unknown key", "bad signature", "wrong nonce"];

    [Theory]
    [MemberData(nameof(BadIdTokens))]
    public async Task Invalid_id_tokens_are_refused(string problem)
    {
        var (client, query) = await StartAsync(app);
        var claims = FakeOidcProvider.Person("sub-bad", "bad@example.com", "admin");
        claims["nonce"] = query["nonce"];
        string token;
        switch (problem)
        {
            case "wrong issuer":
                claims["iss"] = "http://elsewhere.example.test/realms/suite";
                token = provider.Sign(claims);
                break;
            case "wrong audience":
                claims["aud"] = "another-app";
                token = provider.Sign(claims);
                break;
            case "expired":
                claims["exp"] = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();
                claims["iat"] = DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeSeconds();
                token = provider.Sign(claims);
                break;
            case "unknown key":
                token = provider.SignWithUnknownKey(claims);
                break;
            case "bad signature":
                token = provider.SignWithBadSignature(claims);
                break;
            default:
                claims["nonce"] = "not-the-nonce";
                token = provider.Sign(claims);
                break;
        }

        var code = provider.IssueCode(token, query["code_challenge"]);
        var callback = await client.GetAsync(new Uri($"/auth/oidc/callback?code={code}&state={Uri.EscapeDataString(query["state"])}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);
        Assert.Contains("Single sign-on did not succeed", await TextAsync(callback), StringComparison.Ordinal);
        Assert.False(SetsSessionCookie(callback));
        Assert.DoesNotContain(await UsersAsync(app), u => u.OidcSubject == "sub-bad");
    }

    [Fact]
    public async Task A_wrong_state_or_a_callback_from_another_browser_fails()
    {
        var (client, query) = await StartAsync(app);
        var claims = FakeOidcProvider.Person("sub-state", "state@example.com", "employee");
        claims["nonce"] = query["nonce"];
        var code = provider.IssueCode(provider.Sign(claims), query["code_challenge"]);
        var wrongState = await client.GetAsync(new Uri($"/auth/oidc/callback?code={code}&state=forged", UriKind.Relative));
        Assert.Equal(HttpStatusCode.BadRequest, wrongState.StatusCode);

        // Without the state cookie the callback fails too.
        code = provider.IssueCode(provider.Sign(claims), query["code_challenge"]);
        var elsewhere = await Client(app).GetAsync(new Uri($"/auth/oidc/callback?code={code}&state={Uri.EscapeDataString(query["state"])}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.BadRequest, elsewhere.StatusCode);

        var (_, ok) = await SignInAsync(app, provider, FakeOidcProvider.Person("sub-state", "state@example.com", "employee"));
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
    }

    [Fact]
    public async Task Without_local_login_there_are_no_passwords_setup_or_user_creation()
    {
        var client = Client(app);
        // The first visit goes on to single sign-on by itself; within a minute the page is shown.
        Assert.Equal("/auth/oidc/login?next=%2Fweek%2F2027-W05", Location(await client.GetAsync(new Uri("/login?ReturnUrl=%2Fweek%2F2027-W05", UriKind.Relative))));
        var loginPage = await client.GetStringAsync(new Uri("/login?ReturnUrl=%2Fweek%2F2027-W05", UriKind.Relative));
        Assert.DoesNotContain("type=\"password\"", loginPage, StringComparison.Ordinal);
        Assert.Contains("Sign in with Business Suite", loginPage, StringComparison.Ordinal);
        Assert.Contains("href=\"auth/oidc/login?next=%2Fweek%2F2027-W05\"", loginPage, StringComparison.Ordinal);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["Input.Email"] = "admin@example.com",
            ["Input.Password"] = WebApp.Password,
        });
        var post = await client.PostAsync(new Uri("/login", UriKind.Relative), form);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.False(SetsSessionCookie(post));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri("/setup", UriKind.Relative))).StatusCode);
        using var empty = new FormUrlEncodedContent([]);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(new Uri("/setup", UriKind.Relative), empty)).StatusCode);

        var (admin, _) = await SignInAsync(app, provider, FakeOidcProvider.Person("sub-admin", "sso.admin@example.com", "admin"));
        var account = await TextAsync(await admin.GetAsync(new Uri("/account", UriKind.Relative)));
        Assert.DoesNotContain("/account/password", account, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(new Uri("/account/password", UriKind.Relative))).StatusCode);

        // The users page has no form for a new person, and the server refuses one, and passwords too.
        var users = await TextAsync(await admin.GetAsync(new Uri("/admin/users", UriKind.Relative)));
        Assert.DoesNotContain("u-password", users, StringComparison.Ordinal);
        Assert.Contains("Users come from single sign-on.", users, StringComparison.Ordinal);
        var people = await UsersAsync(app);
        var (service, actor) = (app.Services.GetRequiredService<AdminService>(), Actor.For(people.Single(u => u.OidcSubject == "sub-admin")));
        await RefusedAsync("sso_managed", () => service.SaveUserAsync(actor, null, new() { Name = "New", Email = "n@example.com", Password = "a long enough password" }));
        var person = people.Single(u => u.Email == "admin@example.com");
        await RefusedAsync("sso_managed", () => service.SaveUserAsync(actor, person.Id, new() { Name = "A", Email = person.Email, Password = "a long enough password" }));
        await service.SaveUserAsync(actor, person.Id, new() { Name = "Admin", Email = person.Email, Role = UserRole.Admin });

        // The header links back to the suite.
        Assert.Contains("href=\"http://suite.example.test/\"", users, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sign_in_page_goes_straight_to_single_sign_on_once_a_minute()
    {
        var client = Client(app);
        var login = await client.GetAsync(new Uri("/login", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/auth/oidc/login?next=%2F", Location(login));
        var guard = Assert.Single(login.Headers.GetValues("Set-Cookie"), c => c.StartsWith(SingleSignOn.AutoRedirectCookie + "=", StringComparison.Ordinal));
        foreach (var part in new[] { "max-age=60", "httponly", "samesite=lax", "path=/" })
        {
            Assert.Contains(part, guard, StringComparison.OrdinalIgnoreCase);
        }

        // Within the minute the page is shown with its button, so a lost session cookie cannot cause a loop.
        var again = await client.GetAsync(new Uri("/login", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Contains("Sign in with Business Suite", await TextAsync(again), StringComparison.Ordinal);

        // A protected page leads through the sign-in page to single sign-on and, after it, back to the page.
        var browser = Client(app);
        var page = await browser.GetAsync(new Uri("/account?q=door", UriKind.Relative));
        Assert.StartsWith("/login?ReturnUrl=", Location(page), StringComparison.Ordinal);
        var redirected = await browser.GetAsync(new Uri(Location(page), UriKind.Relative));
        Assert.Equal("/auth/oidc/login?next=%2Faccount%3Fq%3Ddoor", Location(redirected));
        var start = await browser.GetAsync(new Uri(Location(redirected), UriKind.Relative));
        var query = QueryHelpers.ParseQuery(start.Headers.Location!.Query).ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
        var claims = FakeOidcProvider.Person("sub-auto", "auto@example.com", "employee");
        claims["nonce"] = query["nonce"];
        var code = provider.IssueCode(provider.Sign(claims), query["code_challenge"]);
        var callback = await browser.GetAsync(new Uri($"/auth/oidc/callback?code={code}&state={Uri.EscapeDataString(query["state"])}", UriKind.Relative));
        Assert.Equal("/account?q=door", Location(callback));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync(new Uri("/account?q=door", UriKind.Relative))).StatusCode);

        // Only local paths are passed on.
        foreach (var unsafeUrl in new[] { "//evil.example", "https://evil.example", "/\\evil.example", "/\t/evil.example" })
        {
            var response = await Client(app).GetAsync(new Uri("/login?ReturnUrl=" + Uri.EscapeDataString(unsafeUrl), UriKind.Relative));
            Assert.Equal("/auth/oidc/login?next=%2F", Location(response));
        }
    }

    [Fact]
    public async Task Pages_with_a_message_are_shown_instead_of_going_to_single_sign_on()
    {
        var changed = await Client(app).GetAsync(new Uri("/login?changed=true", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Contains("Password changed.", await TextAsync(changed), StringComparison.Ordinal);

        // A failed single sign-on shows its message with a way back, and does not start again by itself.
        var (client, query) = await StartAsync(app);
        var failed = await client.GetAsync(new Uri($"/auth/oidc/callback?code=unknown&state={Uri.EscapeDataString(query["state"])}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        var text = await TextAsync(failed);
        Assert.Contains("Single sign-on did not succeed", text, StringComparison.Ordinal);
        Assert.Contains("href=\"/login\"", text, StringComparison.Ordinal);
        Assert.Null(failed.Headers.Location);
    }

    [Fact]
    public async Task After_signing_out_the_sign_in_page_stays_with_a_notice()
    {
        var (client, _) = await SignInAsync(app, provider, FakeOidcProvider.Person("sub-bye", "bye@example.com", "employee"));
        var page = await client.GetStringAsync(new Uri("/account", UriKind.Relative));
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = Antiforgery().Match(page).Groups[1].Value });
        var signedOut = await client.PostAsync(new Uri("/logout", UriKind.Relative), form);
        Assert.StartsWith(FakeOidcProvider.EndSessionEndpoint + "?", signedOut.Headers.Location!.AbsoluteUri, StringComparison.Ordinal);
        var note = Assert.Single(signedOut.Headers.GetValues("Set-Cookie"), c => c.StartsWith(SingleSignOn.SignedOutCookie + "=", StringComparison.Ordinal));
        Assert.Contains("httponly", note, StringComparison.OrdinalIgnoreCase);

        // The provider returns to the start page, which leads to the sign-in page: it stays, with the notice.
        var start = await client.GetAsync(new Uri("/", UriKind.Relative));
        var login = await client.GetAsync(new Uri(Location(start), UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var text = await TextAsync(login);
        Assert.Contains("You have signed out.", text, StringComparison.Ordinal);
        Assert.Contains("Sign in with Business Suite", text, StringComparison.Ordinal);

        // The notice is shown once; the next visit goes to single sign-on again.
        Assert.Equal("/auth/oidc/login?next=%2F", Location(await client.GetAsync(new Uri("/login", UriKind.Relative))));

        // In Finnish too.
        var (fi, _) = await SignInAsync(app, provider, FakeOidcProvider.Person("sub-hei", "hei@example.com", "employee"), language: "fi");
        var fiPage = await fi.GetStringAsync(new Uri("/account", UriKind.Relative));
        using var fiForm = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = Antiforgery().Match(fiPage).Groups[1].Value });
        await fi.PostAsync(new Uri("/logout", UriKind.Relative), fiForm);
        Assert.Contains("Olet kirjautunut ulos.", await TextAsync(await fi.GetAsync(new Uri("/login", UriKind.Relative))), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signing_out_ends_the_session_at_the_provider()
    {
        var (client, _) = await SignInAsync(app, provider, FakeOidcProvider.Person("sub-out", "out@example.com", "employee"));
        var page = await client.GetAsync(new Uri("/account", UriKind.Relative));
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("form-action 'self' http://auth.example.test;", csp, StringComparison.Ordinal);
        var token = Antiforgery().Match(await page.Content.ReadAsStringAsync()).Groups[1].Value;

        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token });
        var signedOut = await client.PostAsync(new Uri("/logout", UriKind.Relative), form);
        Assert.Equal(HttpStatusCode.Redirect, signedOut.StatusCode);
        var location = signedOut.Headers.Location!;
        Assert.StartsWith(FakeOidcProvider.EndSessionEndpoint + "?", location.AbsoluteUri, StringComparison.Ordinal);
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal(FakeOidcProvider.PublicUrl + "/", query["post_logout_redirect_uri"].ToString());
        Assert.Equal(FakeOidcProvider.ClientId, query["client_id"].ToString());
        Assert.Equal(3, query["id_token_hint"].ToString().Split('.').Length);

        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync(new Uri("/account", UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task The_summary_requires_a_valid_access_token_for_this_app()
    {
        var missing = await SummaryAsync(null);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal("Bearer", missing.Headers.WwwAuthenticate.Single().Scheme);
        Assert.Equal("no-store", missing.Headers.CacheControl!.ToString());
        // Problem details with the code and a message in the language of Accept-Language.
        var english = await ProblemAsync(missing, "unauthorized");
        Assert.StartsWith("Sign in through single sign-on", english.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal((401, "A bearer token is required."), (english.GetProperty("status").GetInt32(), english.GetProperty("title").GetString()));
        var finnish = await ProblemAsync(await SummaryAsync(null, "fi-FI,fi;q=0.9"), "unauthorized");
        Assert.StartsWith("Kirjaudu kertakirjautumisella", finnish.GetProperty("message").GetString(), StringComparison.Ordinal);

        var admin = FakeOidcProvider.Person("sub-summary-admin", "summary.admin@example.com", "admin");
        var bad = new Dictionary<string, string>
        {
            ["garbage"] = "not.a.token",
            ["unknown key"] = provider.SignWithUnknownKey(admin),
            ["bad signature"] = provider.SignWithBadSignature(admin),
            ["wrong issuer"] = provider.Sign(new(admin) { ["iss"] = "http://elsewhere.example.test/realms/suite" }),
            ["wrong audience"] = provider.Sign(new(admin) { ["aud"] = "another-app" }),
            ["expired"] = provider.Sign(new(admin) { ["exp"] = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds() }),
        };
        foreach (var (problem, token) in bad)
        {
            var response = await SummaryAsync(token);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{problem}: {response.StatusCode}");
            Assert.Contains("invalid_token", response.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
            await ProblemAsync(response, "invalid_token");
        }

        var noRole = await SummaryAsync(provider.Sign(FakeOidcProvider.Person("sub-summary-none", "summary.none@example.com", "viewer")), "fi");
        Assert.Equal(HttpStatusCode.Forbidden, noRole.StatusCode);
        Assert.Equal("no-store", noRole.Headers.CacheControl!.ToString());
        Assert.Equal("Sinulla ei ole pääsyä tähän sovellukseen. Ota yhteys ylläpitäjään.",
            (await ProblemAsync(noRole, "forbidden")).GetProperty("message").GetString());
    }

    internal static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, string code)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, body.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("message").GetString()), code);
        Assert.Equal((int)response.StatusCode, body.GetProperty("status").GetInt32());
        return body;
    }

    [Fact]
    public async Task An_unreachable_provider_gives_a_friendly_error()
    {
        using var p = new FakeOidcProvider { Unreachable = true };
        await using var apart = await WebApp.StartAsync(p, FakeOidcProvider.Settings(localLogin: false));
        var response = await Client(apart).GetAsync(new Uri("/auth/oidc/login", UriKind.Relative));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("The sign-in service is not reachable right now", await TextAsync(response), StringComparison.Ordinal);
    }
}

/// <summary>Single sign-on next to passwords (AUTH_LOCAL_LOGIN=true), and the app without single sign-on.</summary>
public sealed class SingleSignOnWithPasswordsTests
{
    [Fact]
    public async Task Both_ways_to_sign_in_work_when_local_login_is_on()
    {
        using var provider = new FakeOidcProvider();
        await using var app = await WebApp.StartAsync(provider, FakeOidcProvider.Settings(localLogin: true));
        var admin = await app.UserAsync("Ada", UserRole.Admin);
        var login = await app.Client().GetStringAsync("/login");
        Assert.Contains("type=\"password\"", login, StringComparison.Ordinal);
        Assert.Contains("auth/oidc/login", login, StringComparison.Ordinal);

        var client = await app.SignInAsync(admin);
        // A password session has no tokens, so there is no suite bar.
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync("/suite-bar")).StatusCode);
        Assert.Contains("u-password", await client.GetStringAsync("/admin/users"), StringComparison.Ordinal);
        Assert.Contains("/account/password", await client.GetStringAsync("/account"), StringComparison.Ordinal);

        // A password session signs out locally, without the provider.
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = await WebApp.TokenAsync(client, "/account") });
        Assert.Equal("/login", (await client.PostAsync("/logout", form)).Headers.Location!.OriginalString);
        var afterSignOut = await client.GetStringAsync("/login");
        Assert.Contains("You have signed out.", afterSignOut, StringComparison.Ordinal);
        Assert.Contains("type=\"password\"", afterSignOut, StringComparison.Ordinal);

        var (sso, callback) = await SingleSignOnTests.SignInAsync(app, provider, FakeOidcProvider.Person("sub-both", "both@example.com", "employee"));
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        // A user from single sign-on has no password to change, and changing the language keeps the session at the provider.
        Assert.DoesNotContain("/account/password", await sso.GetStringAsync("/account"), StringComparison.Ordinal);
        using var language = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = await WebApp.TokenAsync(sso, "/account"),
            ["language"] = "fi",
        });
        Assert.Equal(HttpStatusCode.Redirect, (await sso.PostAsync("/language", language)).StatusCode);
        using var leave = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = await WebApp.TokenAsync(sso, "/account") });
        Assert.StartsWith(FakeOidcProvider.EndSessionEndpoint + "?", (await sso.PostAsync("/logout", leave)).Headers.Location!.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_an_issuer_the_app_behaves_as_before()
    {
        await using var app = await WebApp.StartAsync();
        var user = await app.UserAsync("Eero");
        await IsOffAsync(app.Client());

        // The session cookie stays SameSite=Strict, and passwords can still be changed.
        var client = app.Client();
        var signIn = await WebApp.SignInAsync(client, user.Email, WebApp.Password);
        Assert.Contains(signIn.Headers.GetValues("Set-Cookie"), c => c.StartsWith("ts.auth=", StringComparison.Ordinal) && c.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/account/password")).StatusCode);
        Assert.DoesNotContain("isolated-badge", await client.GetStringAsync("/account"), StringComparison.Ordinal);
    }

    /// <summary>No single sign-on and no suite: the endpoints are not there, and the sign-in page has only passwords.</summary>
    internal static async Task IsOffAsync(HttpClient client)
    {
        foreach (var url in new[] { "/auth/oidc/login", "/auth/oidc/callback?code=x&state=y", "/api/suite/summary", "/api/suite/feed?date=2027-02-10&tz=Europe/Helsinki", "/api/suite/agenda?from=2027-02-10&to=2027-02-11", "/api/suite/notifications?since=not-a-time" })
        {
            var response = await client.GetAsync(url);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{url}: {response.StatusCode}");
            Assert.True(!url.StartsWith("/api", StringComparison.Ordinal) || (await response.Content.ReadAsStringAsync()).Length == 0, url);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(BackchannelLogout.Path, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync("/suite-bar")).StatusCode);
        var login = await client.GetAsync("/login");
        var html = await login.Content.ReadAsStringAsync();
        Assert.Contains("type=\"password\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("auth/oidc/login", html, StringComparison.Ordinal);
        Assert.Contains("form-action 'self';", login.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
    }
}
