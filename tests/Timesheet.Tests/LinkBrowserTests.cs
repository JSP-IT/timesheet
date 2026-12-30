using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Timesheet.Suite;
using static Microsoft.Playwright.Assertions;

namespace Timesheet.Tests;

public sealed partial class BrowserTests
{
    /// <summary>An administrator links projects and customers to the other apps, and makes the file for Mileage Tracker.</summary>
    [Fact]
    public async Task An_administrator_links_projects_and_customers_to_other_apps()
    {
        using var provider = new FakeOidcProvider();
        using var dashboard = new FakeDashboard();
        using var apps = new FakeApps();
        await using var app = await WebApp.StartAsync(provider, FakeApps.Settings(localLogin: false), services =>
        {
            services.AddHttpClient(SuiteBarClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new ForwardingHandler(dashboard));
            apps.AddTo(services);
        });
        app.UseKestrel(0);
        app.StartServer();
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
            await page.GotoAsync("/admin/projects");
            await page.FillAsync("#p-name", "Club house");
            await page.FillAsync("#p-customer", "Koivurinne");
            await page.ClickAsync("form .btn-primary");
            var row = page.GetByRole(AriaRole.Row, new() { Name = "Club house" });
            await row.GetByRole(AriaRole.Button, new() { Name = "Edit" }).ClickAsync();
            var link = page.GetByRole(AriaRole.Region, new() { Name = "Link to Project Management" });
            await link.GetByLabel("Find the project in Project Management").FillAsync("club");
            await link.GetByRole(AriaRole.Button, new() { Name = "Search" }).ClickAsync();
            await Shot(page, "link-project");
            await link.GetByRole(AriaRole.Button, new() { Name = "P-2027-005 Club room renovation" }).ClickAsync();
            await Expect(link.GetByRole(AriaRole.Link)).ToHaveAttributeAsync("href", "https://projects.example.com/projects/5");
            await Expect(row.GetByRole(AriaRole.Link, new() { Name = "Project Management" })).ToBeVisibleAsync();
            await Shot(page, "linked-project");
            await page.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();

            // A new project from there: the one that is already linked cannot be chosen again.
            await page.GetByLabel("Add a project from Project Management").FillAsync("o");
            await page.ClickAsync("#m-search");
            await Expect(page.Locator("#m-found")).ToContainTextAsync("Already linked to Club house");
            await Expect(page.Locator("#m-found button")).ToHaveCountAsync(1);
            await page.GetByRole(AriaRole.Button, new() { Name = "P-2027-006 Own office" }).ClickAsync();
            await Expect(page.Locator("#p-code")).ToHaveValueAsync("P-2027-006");
            await Shot(page, "take-project");
            await page.ClickAsync("form .btn-primary");
            await Expect(page.GetByRole(AriaRole.Row, new() { Name = "Own office" })).ToContainTextAsync("Project Management");

            // The link can be removed again.
            await row.GetByRole(AriaRole.Button, new() { Name = "Edit" }).ClickAsync();
            await link.GetByRole(AriaRole.Button, new() { Name = "Remove the link" }).ClickAsync();
            await Expect(row).Not.ToContainTextAsync("Project Management");

            await page.GetByText("Manage", new() { Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "Customers", Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Link of the customer Koivurinne" }).ClickAsync();
            await page.FillAsync("#p-find", "koivu");
            await page.ClickAsync("#p-search");
            await Expect(page.GetByRole(AriaRole.Group, new() { Name = "Found in Customer Management" })).ToBeVisibleAsync();
            await Expect(page.GetByRole(AriaRole.Group, new() { Name = "Found in Contract Reminder" })).ToBeVisibleAsync();
            await Shot(page, "link-customer");
            await page.GetByRole(AriaRole.Button, new() { Name = "Asunto Oy Koivurinne (1234567-8)" }).ClickAsync();
            await Expect(page.GetByRole(AriaRole.Row, new() { Name = "Koivurinne" }).GetByRole(AriaRole.Link)).ToHaveTextAsync("Customer Management: Asunto Oy Koivurinne");

            await page.GetByRole(AriaRole.Link, new() { Name = "Project reference file" }).ClickAsync();
            await Expect(page.GetByLabel("Own office")).ToBeVisibleAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Choose all" }).ClickAsync();
            await Expect(page.GetByLabel("Own office")).ToBeCheckedAsync();
            await page.GetByLabel("Own office").UncheckAsync();
            await Shot(page, "references");
            var download = await page.RunAndWaitForDownloadAsync(() => page.GetByRole(AriaRole.Button, new() { Name = "Download the file" }).ClickAsync());
            Assert.Equal("project-references.json", download.SuggestedFilename);
            using var file = JsonDocument.Parse(await File.ReadAllBytesAsync(await download.PathAsync()));
            Assert.Equal(("customer:12", "Club house"), (file.RootElement.GetProperty("customers")[0].GetProperty("id").GetString(), file.RootElement.GetProperty("projects")[0].GetProperty("name").GetString()));
            Assert.Equal(1, file.RootElement.GetProperty("projects").GetArrayLength());

            // In Finnish, on a phone and in the dark theme nothing is wider than the screen.
            await page.GotoAsync("/admin/references");
            await page.GetByRole(AriaRole.Button, new() { Name = "FI", Exact = true }).ClickAsync();
            await Expect(page.Locator("h1")).ToHaveTextAsync("Projektien viitetiedosto");
            await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
            await page.SetViewportSizeAsync(390, 844);
            foreach (var name in new[] { "references", "customers", "projects" })
            {
                await page.GotoAsync("/admin/" + name);
                await Expect(page.Locator("fieldset.ready:enabled")).ToBeVisibleAsync();
                if (name == "projects")
                {
                    await page.GetByRole(AriaRole.Row, new() { Name = "Club house" }).GetByRole(AriaRole.Button, new() { Name = "Muokkaa" }).ClickAsync();
                    await page.ClickAsync("#m-search");
                    await Expect(page.Locator("#m-found")).ToBeVisibleAsync();
                }
                await Shot(page, "phone-" + name);
                Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"), name);
            }
            Assert.Empty(problems);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"{e.Message}\n{string.Join('\n', problems)}\n--- {page.Url}\n{await page.Locator("body").InnerTextAsync()}", e);
        }
    }
}
