using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Timesheet.Domain;
using Timesheet.Suite;

namespace Timesheet.Tests;

public sealed class IsolatedModeTests
{
    /// <summary>Every setting that would connect out, and single sign-on as the only way in.</summary>
    private static Dictionary<string, string> Everything(string value = "true")
    {
        var settings = FakeOidcProvider.Settings(localLogin: false);
        settings["SUITE_INTERNAL_URL"] = "http://portal.example.test";
        settings["SUITE_DIRECTORY_URL"] = "http://customers.example.test, http://directory.example.test";
        settings["SUITE_PROJECTS_URL"] = "http://projects.example.test";
        settings["SUITE_INVOICED_TIME_URL"] = "http://invoicing.example.test";
        settings["SUITE_ABSENCES_URL"] = "http://staff.example.test";
        settings["ISOLATED_MODE"] = value;
        return settings;
    }

    private static SuiteSettings Load(Dictionary<string, string> settings) =>
        SuiteSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(settings!).Build());

    [Fact]
    public void Isolated_mode_wins_over_the_other_settings_and_false_changes_nothing()
    {
        var s = Load(Everything());
        Assert.Equal((true, false, true, false, false, false, false, "", 0, ""),
            (s.Isolated, s.Enabled, s.LocalLogin, s.SuiteBarEnabled, s.DirectoryEnabled, s.ProjectsEnabled, s.KeepsTokens, s.SuiteUrl, s.DirectoryUrls.Count, s.ProjectsUrl));
        Assert.Equal(["AUTH_LOCAL_LOGIN", "OIDC_CLIENT_SECRET", "OIDC_ISSUER", "OIDC_PROVIDER_NAME", "SUITE_ABSENCES_URL", "SUITE_DIRECTORY_URL", "SUITE_INTERNAL_URL", "SUITE_INVOICED_TIME_URL", "SUITE_PROJECTS_URL", "SUITE_URL"],
            s.Ignored.Order());
        Assert.Equal((false, ""), (s.InvoicedTimeEnabled, s.InvoicedTimeUrl));
        Assert.Equal((false, ""), (s.AbsencesEnabled, s.AbsencesUrl));

        var off = Load(Everything("false"));
        Assert.Equal((false, true, false, true, true, true), (off.Isolated, off.Enabled, off.LocalLogin, off.SuiteBarEnabled, off.DirectoryEnabled, off.ProjectsEnabled));
        Assert.Contains("ISOLATED_MODE must be true or false", Assert.Throws<InvalidOperationException>(() => Load(Everything("ture"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_app_works_alone_and_nothing_connects_out()
    {
        var log = new Lines();
        // The provider would answer, but nothing may ask it.
        using var provider = new FakeOidcProvider();
        await using var app = await WebApp.StartAsync(provider, Everything(), services => services.AddLogging(l => l.AddProvider(log).AddFilter<Lines>(null, LogLevel.Information)));
        var admin = await app.UserAsync("Ada", UserRole.Admin);
        var eero = await app.UserAsync("Eero");

        await SingleSignOnWithPasswordsTests.IsOffAsync(app.Client());
        var ignored = Assert.Single(log.All, l => l.StartsWith("Isolated mode", StringComparison.Ordinal));
        Assert.Contains("OIDC_ISSUER", ignored, StringComparison.Ordinal);
        Assert.DoesNotContain("example.test", ignored, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeOidcProvider.ClientSecret, ignored, StringComparison.Ordinal);

        // People sign in with passwords. Administrators see the badge on every page and the notice in the settings.
        var client = await app.SignInAsync(admin);
        var settings = await client.GetStringAsync("/admin/settings");
        Assert.Contains("isolated-badge\">Isolated<", settings, StringComparison.Ordinal);
        Assert.Contains("this app makes no outbound connections", settings, StringComparison.Ordinal);
        Assert.Contains("isolated-badge", await client.GetStringAsync("/"), StringComparison.Ordinal);
        Assert.DoesNotContain("suite.example.test", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("isolated-badge", await (await app.SignInAsync(eero)).GetStringAsync("/"), StringComparison.Ordinal);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = await WebApp.TokenAsync(client, "/"), ["language"] = "fi" });
        await client.PostAsync("/language", form);
        settings = WebUtility.HtmlDecode(await client.GetStringAsync("/admin/settings"));
        Assert.Contains("isolated-badge\">Eristetty<", settings, StringComparison.Ordinal);
        Assert.Contains("ei avaa yhteyksiä ulospäin", settings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_gate_refuses_every_client_before_a_connection_is_opened()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var address = new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/");
        await using var app = await WebApp.StartAsync(settings: Everything());
        var clients = app.Services.GetRequiredService<IHttpClientFactory>();
        foreach (var name in new[] { SuiteBarClient.HttpClientName, SuiteDirectory.HttpClientName, SuiteProjects.HttpClientName, SuiteInvoicedTime.HttpClientName, SuiteAbsences.HttpClientName, "a client added later" })
        {
            using var client = clients.CreateClient(name);
            var refused = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(address));
            Assert.Contains("Isolated mode", refused.Message, StringComparison.Ordinal);
        }
        Assert.False(server.Pending());
        // The sign-in handlers have clients of their own, so they do not exist at all.
        Assert.Equal(["Cookies"], (await app.Services.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync()).Select(s => s.Name));
    }

    [Fact]
    public async Task Without_an_administrator_who_can_sign_in_the_setup_page_gives_one_a_password_with_the_code_from_the_log()
    {
        var log = new Lines();
        await using var app = await WebApp.StartAsync(settings: Everything(), services: services => services.AddLogging(l => l.AddProvider(log)));
        User ada;
        await using (var db = await app.DbAsync())
        {
            ada = new User { Name = "Ada", Email = "ada@example.com", Role = UserRole.Admin, OidcSubject = "sub-ada" };
            db.Users.Add(ada);
            await db.SaveChangesAsync();
        }
        var client = app.Client();
        Assert.Equal("/setup", (await client.GetAsync("/login")).Headers.Location!.PathAndQuery);
        var code = Assert.Single(log.All, l => l.Contains("setup page", StringComparison.Ordinal)).Split(' ')[^1];
        Assert.Equal(16, code.Length);
        var page = await client.GetStringAsync("/setup");
        Assert.Contains("Input.Code", page, StringComparison.Ordinal);
        Assert.DoesNotContain(code, page, StringComparison.Ordinal);

        foreach (var wrong in new[] { "", "wrong", code.ToUpperInvariant() + "x" })
        {
            var refused = await SetUpAsync(client, wrong);
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            Assert.Contains("The code is not correct", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        await using (var db = await app.DbAsync())
        {
            Assert.False((await db.Users.SingleAsync()).HasPassword);
        }

        Assert.Equal(HttpStatusCode.Redirect, (await SetUpAsync(client, code)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/users")).StatusCode);
        await using (var db = await app.DbAsync())
        {
            var user = await db.Users.SingleAsync();
            Assert.Equal((ada.Id, "Ada", "sub-ada", true), (user.Id, user.Name, user.OidcSubject, user.HasPassword));
            Assert.Equal("user.setup", (await db.AuditEntries.SingleAsync()).Action);
        }
        // Now there is an administrator, so the page is closed.
        Assert.Equal("/login", (await app.Client().GetAsync("/setup")).Headers.Location!.PathAndQuery);
    }

    [Fact]
    public async Task The_first_setup_of_an_empty_app_needs_no_code()
    {
        var log = new Lines();
        await using var app = await WebApp.StartAsync(settings: Everything(), services: services => services.AddLogging(l => l.AddProvider(log)));
        var client = app.Client();
        Assert.DoesNotContain("Input.Code", await client.GetStringAsync("/setup"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, (await SetUpAsync(client, code: null)).StatusCode);
        Assert.DoesNotContain(log.All, l => l.Contains("setup page", StringComparison.Ordinal));
    }

    private static async Task<HttpResponseMessage> SetUpAsync(HttpClient client, string? code)
    {
        var fields = new Dictionary<string, string>
        {
            ["_handler"] = "setup",
            ["__RequestVerificationToken"] = await WebApp.TokenAsync(client, "/setup"),
            ["Input.Name"] = "Somebody",
            ["Input.Email"] = "ADA@example.com",
            ["Input.Password"] = WebApp.Password,
        };
        if (code is not null)
        {
            fields["Input.Code"] = code;
        }
        using var form = new FormUrlEncodedContent(fields);
        return await client.PostAsync("/setup", form);
    }

    private sealed class Lines : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> All { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            All.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }
}
