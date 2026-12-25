using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;
using static Timesheet.Tests.TestApp;

namespace Timesheet.Tests;

/// <summary>The whole work of an organisation in a real browser: Google Chrome by default, or the channel in TS_TEST_BROWSER.</summary>
public sealed partial class BrowserTests
{
    [Fact]
    public async Task An_employee_records_and_submits_a_week_and_the_supervisor_approves_and_exports_it()
    {
        await using var app = new WebApp();
        await app.InitializeAsync();
        app.UseKestrel(0);
        app.StartServer();
        var address = app.ClientOptions.BaseAddress.ToString();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = Environment.GetEnvironmentVariable("TS_TEST_BROWSER") ?? "chrome" });
        var problems = new List<string>();
        var pages = new List<IPage>();

        async Task<IPage> OpenAsync()
        {
            var context = await browser.NewContextAsync(new() { BaseURL = address, Locale = "en-GB", ViewportSize = new() { Width = 1280, Height = 900 } });
            context.SetDefaultTimeout(15_000);
            var page = await context.NewPageAsync();
            page.Console += (_, m) =>
            {
                if (m.Type == "error")
                {
                    problems.Add(m.Text);
                }
            };
            page.PageError += (_, e) => problems.Add(e);
            pages.Add(page);
            return page;
        }

        async Task<IPage> SignInAsync(string email)
        {
            var page = await OpenAsync();
            await page.GotoAsync("/login");
            await page.FillAsync("#email", email);
            await page.FillAsync("#password", WebApp.Password);
            await page.ClickAsync("button.btn-block");
            await Expect(page.Locator("#week-total")).ToBeVisibleAsync();
            return page;
        }

        try
        {
            // The first administrator sets the organisation up.
            var admin = await OpenAsync();
            await admin.GotoAsync("/");
            await Expect(admin).ToHaveURLAsync(SetupUrl());
            await admin.FillAsync("#name", "Ada Admin");
            await admin.FillAsync("#email", "ada@example.com");
            await admin.FillAsync("#password", WebApp.Password);
            await admin.ClickAsync("button.btn-block");
            foreach (var (name, email, role) in new[] { ("Eero Employee", "eero@example.com", "Employee"), ("Sanna Supervisor", "sanna@example.com", "Supervisor") })
            {
                await admin.FillAsync("#u-name", name);
                await admin.FillAsync("#u-email", email);
                await admin.SelectOptionAsync("#u-role", role);
                await admin.FillAsync("#u-password", WebApp.Password);
                await admin.ClickAsync("form .btn-primary");
                await Expect(admin.GetByRole(AriaRole.Cell, new() { Name = email })).ToBeVisibleAsync();
            }
            await admin.GotoAsync("/admin/teams");
            await admin.FillAsync("#t-name", "North");
            await admin.Locator("form fieldset").Nth(0).GetByLabel("Eero Employee").CheckAsync();
            await admin.Locator("form fieldset").Nth(1).GetByLabel("Sanna Supervisor").CheckAsync();
            await admin.ClickAsync("form .btn-primary");
            await Expect(admin.GetByRole(AriaRole.Cell, new() { Name = "North" })).ToBeVisibleAsync();
            await admin.GotoAsync("/admin/projects");
            await admin.FillAsync("#p-name", "Website");
            await admin.FillAsync("#p-customer", "Acme");
            await admin.CheckAsync("#p-billable");
            await admin.ClickAsync("form .btn-primary");
            await Expect(admin.GetByRole(AriaRole.Cell, new() { Name = "Acme" })).ToBeVisibleAsync();

            // The employee records the week.
            var eero = await SignInAsync("eero@example.com");
            await eero.FillAsync("#e-start", "08:00");
            await eero.FillAsync("#e-end", "11:30");
            await eero.SelectOptionAsync("#e-project", new SelectOptionValue { Label = "Acme: Website" });
            await Expect(eero.Locator("#e-billable")).ToBeCheckedAsync();
            await eero.FillAsync("#e-text", "Front page");
            await eero.ClickAsync("#entry-form .btn-primary");
            await Expect(eero.Locator("#week-total")).ToHaveTextAsync("3:30");

            await eero.FillAsync("#e-start", "11:00");
            await eero.FillAsync("#e-end", "11:45");
            await eero.ClickAsync("#entry-form .btn-primary");
            await Expect(eero.GetByRole(AriaRole.Alert)).ToContainTextAsync("overlaps");
            await eero.FillAsync("#e-start", "");
            await eero.FillAsync("#e-end", "");
            await eero.FillAsync("#e-duration", "1:15");
            await eero.ClickAsync("#entry-form .btn-primary");
            await Expect(eero.Locator("#week-total")).ToHaveTextAsync("4:45");

            await eero.FillAsync("#timer-text", "Phone call");
            await eero.GetByRole(AriaRole.Button, new() { Name = "Start the timer" }).ClickAsync();
            await Expect(eero.GetByText("The timer has run since 12:00")).ToBeVisibleAsync();
            app.Time.Now += TimeSpan.FromMinutes(20);
            await eero.GetByRole(AriaRole.Button, new() { Name = "Stop", Exact = true }).ClickAsync();
            await Expect(eero.Locator("#week-total")).ToHaveTextAsync("5:05");
            await Shot(eero, "week");
            await eero.GetByRole(AriaRole.Button, new() { Name = "Submit for approval" }).ClickAsync();
            await Expect(eero.Locator("#week-status")).ToHaveTextAsync("Submitted");
            await Expect(eero.Locator("#entry-form")).ToHaveCountAsync(0);

            // The supervisor returns it once, and approves the corrected week.
            var sanna = await SignInAsync("sanna@example.com");
            await sanna.ClickAsync("nav a[href='/approvals']");
            await sanna.GetByRole(AriaRole.Link, new() { Name = "Eero Employee" }).ClickAsync();
            await sanna.GetByRole(AriaRole.Button, new() { Name = "Return for correction" }).ClickAsync();
            await Expect(sanna.GetByRole(AriaRole.Alert)).ToContainTextAsync("reason");
            await sanna.FillAsync("#w-note", "Which project was the call for?");
            await sanna.GetByRole(AriaRole.Button, new() { Name = "Return for correction" }).ClickAsync();
            await Expect(sanna.Locator("#week-status")).ToHaveTextAsync("Returned");

            await eero.ReloadAsync();
            await Expect(eero.GetByRole(AriaRole.Status)).ToContainTextAsync("Which project was the call for?");
            await eero.Locator("tr", new() { HasText = "Phone call" }).GetByRole(AriaRole.Button, new() { Name = "Edit" }).ClickAsync();
            await eero.SelectOptionAsync("#e-project", new SelectOptionValue { Label = "Acme: Website" });
            await eero.ClickAsync("#entry-form .btn-primary");
            await Expect(eero.Locator("tr", new() { HasText = "Phone call" })).ToContainTextAsync("Acme: Website");
            await eero.GetByRole(AriaRole.Button, new() { Name = "Submit for approval" }).ClickAsync();
            await Expect(eero.Locator("#week-status")).ToHaveTextAsync("Submitted");

            await sanna.ReloadAsync();
            await sanna.GetByRole(AriaRole.Button, new() { Name = "Approve" }).ClickAsync();
            await Expect(sanna.Locator("#week-status")).ToHaveTextAsync("Approved");
            await Shot(sanna, "approved");
            foreach (var format in new[] { "CSV", "PDF" })
            {
                var download = await sanna.RunAndWaitForDownloadAsync(() => sanna.GetByRole(AriaRole.Link, new() { Name = format, Exact = true }).ClickAsync());
                Assert.Equal($"timesheet-2-{Week}.{format.ToLowerInvariant()}", download.SuggestedFilename);
                var path = await download.PathAsync();
                if (format == "CSV")
                {
                    Assert.Equal(3, (await File.ReadAllLinesAsync(path)).Count(l => l.StartsWith("Eero Employee,2027-W06,Approved,", StringComparison.Ordinal)));
                }
                else if (Shots is { } folder)
                {
                    File.Copy(path, Path.Combine(folder, "report.pdf"), overwrite: true);
                }
            }

            // On a phone nothing is wider than the screen.
            await eero.SetViewportSizeAsync(390, 844);
            await eero.ReloadAsync();
            await Expect(eero.Locator("#week-status")).ToHaveTextAsync("Approved");
            await Shot(eero, "phone");
            var tooWide = await eero.EvaluateAsync<string[]>("""
                document.documentElement.scrollWidth <= window.innerWidth ? []
                    : [...document.querySelectorAll('body *')].filter(e => e.getBoundingClientRect().right > window.innerWidth + 1).map(e => `${e.tagName}.${e.className}`)
                """);
            Assert.Empty(tooWide);
            Assert.Empty(problems);
        }
        catch (Exception e)
        {
            var state = new List<string>();
            foreach (var page in pages)
            {
                state.Add($"--- {page.Url}\n{await page.Locator("body").InnerTextAsync()}");
            }
            throw new InvalidOperationException($"{e.Message}\nConsole: {string.Join('\n', problems)}\n{string.Join('\n', state)}", e);
        }
    }

    private static string? Shots => Environment.GetEnvironmentVariable("TS_TEST_SHOTS");

    private static async Task Shot(IPage page, string name)
    {
        if (Shots is { } folder)
        {
            await page.ScreenshotAsync(new() { Path = Path.Combine(folder, name + ".png"), FullPage = true });
        }
    }

    [GeneratedRegex("/setup$")]
    private static partial Regex SetupUrl();
}
