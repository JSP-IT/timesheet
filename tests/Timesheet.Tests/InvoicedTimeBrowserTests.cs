using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Timesheet.Domain;
using Timesheet.Suite;
using static Microsoft.Playwright.Assertions;

namespace Timesheet.Tests;

public sealed partial class BrowserTests
{
    /// <summary>An administrator looks up what has not been invoiced, with Invoicing and without it.</summary>
    [Fact]
    public async Task An_administrator_sees_what_has_not_been_invoiced_and_when_it_is_not_known()
    {
        using var provider = new FakeOidcProvider();
        using var dashboard = new FakeDashboard();
        using var apps = new FakeApps();
        apps.Answers[FakeApps.InvoicingUrl] = (HttpStatusCode.OK, InvoicedData.Answer);
        await using var app = await WebApp.StartAsync(provider, FakeApps.Settings(localLogin: false), services =>
        {
            services.AddHttpClient(SuiteBarClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new ForwardingHandler(dashboard));
            apps.AddTo(services);
        });
        app.UseKestrel(0);
        app.StartServer();
        var sanna = await app.UserAsync("Sanna", UserRole.Supervisor);
        int yard;
        await using (var db = await app.DbAsync())
        {
            await InvoicedData.AddAsync(db, sanna);
            yard = (await db.Projects.SingleAsync(p => p.Name == "Yard")).Id;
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
            await Expect(page.Locator("fieldset.ready:enabled")).ToBeVisibleAsync();
            await page.GetByText("Manage", new() { Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "Invoicing status" }).ClickAsync();
            var entries = page.GetByRole(AriaRole.Region, new() { Name = "Entries: Not invoiced" });
            await Expect(entries.Locator("tbody tr")).ToHaveCountAsync(2);
            await Expect(entries).ToContainTextAsync("Painting");
            await Expect(page.Locator("#i-projects tfoot")).ToContainTextAsync("1:45");

            await page.GetByLabel("First day").FillAsync(InvoicedData.From);
            await page.GetByLabel("Last day").FillAsync(InvoicedData.To);
            await page.GetByLabel("Entries to show").SelectOptionAsync("All");
            await page.GetByRole(AriaRole.Button, new() { Name = "Show", Exact = true }).ClickAsync();
            entries = page.GetByRole(AriaRole.Region, new() { Name = "Entries: All" });
            await Expect(entries.Locator("tbody tr")).ToHaveCountAsync(4);
            Assert.EndsWith($"/invoiced-time?from={InvoicedData.From}&to={InvoicedData.To}&show=all", page.Url, StringComparison.Ordinal);
            await Expect(entries.GetByRole(AriaRole.Link, new() { Name = "2027-0031 Asunto Oy Koivurinne" })).ToHaveAttributeAsync("href", "https://invoices.example.com/invoices/31");
            await Expect(entries.GetByRole(AriaRole.Row, new() { Name = "Measuring" })).ToContainTextAsync("Changed after invoicing");
            await Shot(page, "invoiced");
            var download = await page.RunAndWaitForDownloadAsync(() => page.GetByRole(AriaRole.Link, new() { Name = "Download CSV" }).ClickAsync());
            Assert.Equal($"invoicing-status-{InvoicedData.From}-{InvoicedData.To}.csv", download.SuggestedFilename);
            Assert.Equal(5, (await File.ReadAllLinesAsync(await download.PathAsync())).Length);

            // In Finnish, on a phone and in the dark theme nothing is wider than the screen.
            await page.GetByRole(AriaRole.Button, new() { Name = "FI", Exact = true }).ClickAsync();
            await Expect(page.Locator("h1")).ToHaveTextAsync("Laskutustilanne");
            await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
            await page.SetViewportSizeAsync(390, 844);
            await Expect(page.Locator("#i-entries tbody tr")).ToHaveCountAsync(4);
            await Shot(page, "phone-invoiced");
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));

            // Invoicing is away: nothing is told to be not invoiced.
            apps.Answers.Remove(FakeApps.InvoicingUrl);
            await page.ReloadAsync();
            await Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Ei ole tiedossa, mitä on laskutettu.");
            await Expect(page.Locator("#i-entries tbody tr")).ToHaveCountAsync(4);
            await Expect(page.Locator("#i-entries")).Not.ToContainTextAsync("Laskuttamatta");
            await Expect(page.Locator("#i-projects")).Not.ToContainTextAsync("Laskuttamatta");
            await Shot(page, "phone-invoiced-unknown");
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));

            // The link that the other apps get of a project opens it for editing.
            await page.SetViewportSizeAsync(1280, 900);
            await page.GotoAsync($"/admin/projects?edit={yard}");
            await Expect(page.Locator("#p-name")).ToHaveValueAsync("Yard");
            Assert.Empty(problems);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"{e.Message}\n{string.Join('\n', problems)}\n--- {page.Url}\n{await page.Locator("body").InnerTextAsync()}", e);
        }
    }
}
