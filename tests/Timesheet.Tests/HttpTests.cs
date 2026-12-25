using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Timesheet.Domain;
using Timesheet.Work;
using static Timesheet.Tests.TestApp;

namespace Timesheet.Tests;

public sealed class HttpTests
{
    [Fact]
    public async Task Nothing_but_the_sign_in_is_open_without_an_account()
    {
        await using var app = await WebApp.StartAsync();
        await app.UserAsync("Ada", UserRole.Admin);
        var client = app.Client();

        foreach (var url in new[] { "/", "/week/2027-W06", "/people/1/2027-W06", "/approvals", "/admin/users", "/admin/teams", "/admin/projects", "/admin/settings", "/admin/audit", "/account", "/account/password", "/people/1/personal-data.json", "/reports/1/2027-W06.csv", "/reports/1/2027-W06.pdf" })
        {
            var response = await client.GetAsync(url);
            Assert.True(response.StatusCode == HttpStatusCode.Redirect, $"{url}: {response.StatusCode}");
            Assert.StartsWith("/login", response.Headers.Location!.PathAndQuery, StringComparison.Ordinal);
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/_framework/blazor.web.js")).StatusCode);
        var login = await client.GetAsync("/login");
        Assert.Equal(SecurityHeaders.ContentSecurityPolicy, login.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", login.Headers.GetValues("X-Content-Type-Options").Single());
        // The first administrator exists, so nobody else can become one.
        Assert.Equal("/login", (await client.GetAsync("/setup")).Headers.Location!.PathAndQuery);
    }

    [Fact]
    public async Task The_pages_of_a_role_are_closed_to_others()
    {
        await using var app = await WebApp.StartAsync();
        var employee = await app.SignInAsync(await app.UserAsync("Eero"));
        var supervisor = await app.SignInAsync(await app.UserAsync("Sanna", UserRole.Supervisor));
        var admin = await app.SignInAsync(await app.UserAsync("Ada", UserRole.Admin));

        var denied = await employee.GetAsync("/approvals");
        Assert.True(denied.StatusCode == HttpStatusCode.Forbidden, $"{denied.StatusCode} {denied.Headers.Location} {await denied.Content.ReadAsStringAsync()}");
        Assert.Equal(HttpStatusCode.OK, (await supervisor.GetAsync("/approvals")).StatusCode);
        foreach (var url in new[] { "/admin/users", "/admin/teams", "/admin/projects", "/admin/settings", "/admin/audit" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await supervisor.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(url)).StatusCode);
        }
    }

    [Fact]
    public async Task Only_the_person_the_teams_approver_and_an_administrator_get_a_report()
    {
        await using var app = await WebApp.StartAsync();
        var eero = await app.UserAsync("Eero");
        var other = await app.UserAsync("Olli");
        var lead = await app.UserAsync("Sanna", UserRole.Supervisor);
        var stranger = await app.UserAsync("Sami", UserRole.Supervisor);
        var admin = await app.UserAsync("Ada", UserRole.Admin);
        var services = app.Services;
        await services.GetRequiredService<AdminService>().SaveTeamAsync(Actor.For(admin), null, new() { Name = "North", MemberIds = [eero.Id], LeadIds = [lead.Id] });
        await services.GetRequiredService<TimeEntryService>().CreateAsync(Actor.For(eero), At("08:00", "11:00"));

        foreach (var format in new[] { "csv", "pdf" })
        {
            var url = $"/reports/{eero.Id}/{Week}.{format}";
            foreach (var (user, expected) in new[] { (eero, 200), (lead, 200), (admin, 200), (other, 404), (stranger, 404) })
            {
                Assert.Equal((user.Name, expected), (user.Name, (int)(await (await app.SignInAsync(user)).GetAsync(url)).StatusCode));
            }
        }
        var client = await app.SignInAsync(eero);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/reports/{eero.Id}/2027-W60.csv")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/reports/{eero.Id}/{Week}.xml")).StatusCode);
        var pdf = await client.GetByteArrayAsync($"/reports/{eero.Id}/{Week}.pdf");
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
    }
}

public sealed class SessionTests
{
    [Fact]
    public async Task A_closed_account_and_a_lost_role_stop_working_in_an_open_session()
    {
        await using var app = await WebApp.StartAsync();
        var admin = await app.UserAsync("Ada", UserRole.Admin);
        var eero = await app.UserAsync("Eero", UserRole.Supervisor);
        var client = await app.SignInAsync(eero);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/approvals")).StatusCode);

        await app.Services.GetRequiredService<AdminService>().SaveUserAsync(Actor.For(admin), eero.Id, new() { Name = "Eero", Email = eero.Email, IsActive = false });

        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/approvals")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await WebApp.SignInAsync(app.Client(), eero.Email, WebApp.Password)).StatusCode);
    }

    [Fact]
    public async Task Repeated_wrong_passwords_lock_the_account_for_a_while()
    {
        await using var app = await WebApp.StartAsync();
        var eero = await app.UserAsync("Eero");
        var client = app.Client();
        for (var i = 0; i < Auth.AccountService.MaxFailedLogins; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await WebApp.SignInAsync(client, eero.Email, "wrong password")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await WebApp.SignInAsync(client, eero.Email, WebApp.Password)).StatusCode);

        app.Time.Now += Auth.AccountService.LockoutDuration + TimeSpan.FromSeconds(1);
        Assert.Equal(HttpStatusCode.Redirect, (await WebApp.SignInAsync(client, eero.Email, WebApp.Password)).StatusCode);
    }

    [Fact]
    public async Task Signing_out_and_changing_the_language_need_the_antiforgery_token()
    {
        await using var app = await WebApp.StartAsync();
        var eero = await app.UserAsync("Eero");
        var client = await app.SignInAsync(eero);
        using var empty = new FormUrlEncodedContent([]);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/logout", empty)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/language", empty)).StatusCode);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = await WebApp.TokenAsync(client, "/"),
            ["language"] = "fi",
            ["returnUrl"] = "//evil.example",
        });
        var changed = await client.PostAsync("/language", form);
        Assert.Equal("/", changed.Headers.Location!.OriginalString);
        Assert.Contains("Oma viikko", await client.GetStringAsync("/"), StringComparison.Ordinal);
        await using var db = await app.DbAsync();
        Assert.Equal("fi", (await db.Users.SingleAsync(u => u.Id == eero.Id)).Locale);
    }

    [Fact]
    public async Task Changing_the_password_ends_the_other_sessions()
    {
        await using var app = await WebApp.StartAsync();
        var eero = await app.UserAsync("Eero");
        var here = await app.SignInAsync(eero);
        var elsewhere = await app.SignInAsync(eero);
        async Task<string> ChangeAsync(string current, string next)
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["_handler"] = "password",
                ["__RequestVerificationToken"] = await FormTokenAsync(here),
                ["Input.Current"] = current,
                ["Input.New"] = next,
                ["Input.Repeat"] = next,
            });
            return await (await here.PostAsync("/account/password", form)).Content.ReadAsStringAsync();
        }
        Assert.Contains("current password is wrong", await ChangeAsync("not the password", "another long one"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await elsewhere.GetAsync("/")).StatusCode);
        Assert.Contains("Password changed", await ChangeAsync(WebApp.Password, "another long one"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, (await elsewhere.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await here.GetAsync("/")).StatusCode);
    }

    private static Task<string> FormTokenAsync(HttpClient client) => WebApp.TokenAsync(client, "/account/password");
}
