using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Timesheet.Domain;
using Timesheet.Suite;
using static Microsoft.Playwright.Assertions;

namespace Timesheet.Tests;

public sealed partial class BrowserTests
{
    /// <summary>A supervisor sees the absences of the own week and of a team member's, and when they are not known.</summary>
    [Fact]
    public async Task The_week_tells_which_days_the_person_is_away_and_when_it_is_not_known()
    {
        using var provider = new FakeOidcProvider();
        using var dashboard = new FakeDashboard();
        using var apps = new FakeApps();
        apps.Answers[FakeApps.StaffUrl] = (HttpStatusCode.OK, WeekAbsencesTests.Answer);
        await using var app = await WebApp.StartAsync(provider, FakeApps.Settings(localLogin: false), services =>
        {
            services.AddHttpClient(SuiteBarClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new ForwardingHandler(dashboard));
            apps.AddTo(services);
        });
        app.UseKestrel(0);
        app.StartServer();
        var sanna = await app.UserAsync("Sanna", UserRole.Supervisor);
        var eero = await app.UserAsync("Eero");
        await using (var db = await app.DbAsync())
        {
            db.Teams.Add(new Team { Name = "North", Members = [new() { UserId = eero.Id }, new() { UserId = sanna.Id, IsLead = true }] });
            db.TimeEntries.AddRange(Enumerable.Range(8, 2).Select(day => new TimeEntry
            {
                UserId = eero.Id,
                WorkDate = new(2027, 2, day),
                Minutes = 90,
                TimeZoneId = "Europe/Helsinki",
                Description = "Painting",
                CreatedUtc = TestApp.StartTime.UtcDateTime,
                UpdatedUtc = TestApp.StartTime.UtcDateTime,
            }));
            await db.SaveChangesAsync();
        }
        await using var pages = ProviderPages(provider);
        await pages.StartAsync();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            Channel = Environment.GetEnvironmentVariable("TS_TEST_BROWSER") ?? "chrome",
            Args = [$"--host-resolver-rules=MAP timesheet.example.test:80 127.0.0.1:{app.ClientOptions.BaseAddress.Port}, MAP auth.example.test:80 127.0.0.1:{new Uri(pages.Urls.Single()).Port}, MAP * ~NOTFOUND, EXCLUDE 127.0.0.1"],
        });
        var context = await browser.NewContextAsync(new() { BaseURL = FakeOidcProvider.PublicUrl, Locale = "en-GB", ViewportSize = new() { Width = 1280, Height = 900 } });
        context.SetDefaultTimeout(15_000);
        var page = await context.NewPageAsync();
        var problems = new List<string>();
        page.PageError += (_, e) => problems.Add(e);
        try
        {
            await page.GotoAsync("/");
            var absences = page.GetByRole(AriaRole.Region, new() { Name = "Absences" });
            await Expect(absences.Locator("li")).ToHaveTextAsync(["Mon 8 Feb", "Thu 11 Feb – Sun 14 Feb"]);
            await Expect(absences).ToContainTextAsync("does not change the total of the week");
            await Expect(page.Locator("#week-total")).ToHaveTextAsync("0:00");
            Assert.DoesNotContain("email=", Assert.Single(apps.Requests).Url, StringComparison.Ordinal);

            // The answer does not fit another week, so nothing of it is shown there.
            await page.GetByRole(AriaRole.Link, new() { Name = "Next" }).ClickAsync();
            await Expect(page.Locator("#absences-unknown")).ToContainTextAsync("Staff Manager does not answer right now");
            await Expect(absences.Locator("li")).ToHaveCountAsync(0);

            await page.GotoAsync($"/people/{eero.Id}/2027-W06");
            await Expect(page.Locator("h1")).ToHaveTextAsync("Eero");
            await Expect(page.Locator("#absences-worked")).ToContainTextAsync("Mon 8 Feb.");
            await Expect(page.Locator(".day-row .badge")).ToHaveTextAsync(["Away"]);
            await Expect(page.Locator("#week-total")).ToHaveTextAsync("3:00");
            Assert.EndsWith("&email=eero%40example.com", apps.Requests.Last().Url, StringComparison.Ordinal);
            await Shot(page, "absences");

            // In Finnish and on a phone nothing is wider than the screen.
            apps.Answers[FakeApps.StaffUrl] = (HttpStatusCode.OK, WeekAbsencesTests.Nobody);
            await page.GetByRole(AriaRole.Button, new() { Name = "FI", Exact = true }).ClickAsync();
            await Expect(page.Locator("#absences-unknown")).ToContainTextAsync("sovellus Henkilöstö ei tunne tätä henkilöä");
            await Expect(page.Locator(".day-row .badge")).ToHaveCountAsync(0);
            await page.SetViewportSizeAsync(390, 844);
            await Shot(page, "phone-absences-unknown");
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
            Assert.Empty(problems);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"{e.Message}\n{string.Join('\n', problems)}\n--- {page.Url}\n{await page.Locator("body").InnerTextAsync()}", e);
        }
    }
}
