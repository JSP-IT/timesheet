using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Timesheet.Suite;
using static Microsoft.Playwright.Assertions;

namespace Timesheet.Tests;

public sealed partial class BrowserTests
{
    /// <summary>
    /// Single sign-on and the suite bar as a person sees them. The browser finds the app at its public address, and the
    /// provider's pages come from a small server, so nothing leaves the computer.
    /// </summary>
    [Fact]
    public async Task A_person_comes_in_through_single_sign_on_and_sees_the_suite_bar()
    {
        using var provider = new FakeOidcProvider();
        using var dashboard = new FakeDashboard();
        await using var app = await WebApp.StartAsync(provider, FakeOidcProvider.Settings(localLogin: false), services => services.AddHttpClient(SuiteBarClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new ForwardingHandler(dashboard)));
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
            // A deep link leads through the provider back to the page without a click.
            await page.GotoAsync("/week/2027-W05");
            await Expect(page.Locator("#week-total")).ToBeVisibleAsync();
            Assert.Equal(FakeOidcProvider.PublicUrl + "/week/2027-W05", page.Url);

            var bell = page.GetByRole(AriaRole.Link, new() { Name = "Notifications, 3 unread" });
            await Expect(bell).ToHaveAttributeAsync("href", "http://suite.example.test/notifications");
            var messages = page.GetByRole(AriaRole.Region, new() { Name = "Messages from Business Suite" });
            await Expect(messages).ToContainTextAsync("Service break on <b>Saturday</b>.");
            // The way back to the dashboard comes first, before the name of the app.
            var back = page.GetByRole(AriaRole.Link, new() { Name = "Business Suite", Exact = true });
            await Expect(back).ToHaveAttributeAsync("href", "http://suite.example.test/");
            await Expect(page.Locator(".topbar-inner > a").First).ToHaveClassAsync("suite-link");
            await Shot(page, "suite-light");
            await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
            await Shot(page, "suite-dark");
            // The header fits at every width, for an administrator with a long name in the language with the longer texts.
            await page.GetByRole(AriaRole.Button, new() { Name = "FI", Exact = true }).ClickAsync();
            await Expect(page.Locator(".suite-bell")).ToBeVisibleAsync();
            foreach (var width in new[] { 320, 390, 480, 481, 640, 768, 1024, 1248, 1249, 1366, 1920 })
            {
                await page.SetViewportSizeAsync(width, 844);
                await Expect(back).ToHaveTextAsync(BackText());
                Assert.Equal([], (await page.EvaluateAsync<string[]>(HeaderProblems)).Select(p => $"{width}: {p}"));
            }
            await page.SetViewportSizeAsync(390, 844);
            await Shot(page, "suite-phone");
            await page.SetViewportSizeAsync(1280, 900);
            await page.GetByRole(AriaRole.Button, new() { Name = "EN", Exact = true }).ClickAsync();
            await Expect(messages).ToContainTextAsync("Service break");

            await messages.GetByRole(AriaRole.Button, new() { Name = "Dismiss" }).First.ClickAsync();
            await Expect(messages).Not.ToContainTextAsync("Service break");
            await Expect(page.Locator("#main")).ToBeFocusedAsync();
            // The message is gone from the page at once, and the dashboard hears of it right after.
            for (var i = 0; i < 50 && !dashboard.Requests.Any(r => r.Method == HttpMethod.Post); i++)
            {
                await Task.Delay(100);
            }
            Assert.Contains(dashboard.Requests, r => r.Url.AbsolutePath == "/api/suite-bar/messages/7/dismiss");

            // With the dashboard down the page is as before, without the bar.
            dashboard.Down();
            await page.ReloadAsync();
            await page.FillAsync("#e-duration", "1:30");
            await page.ClickAsync("#entry-form .btn-primary");
            await Expect(page.Locator("#week-total")).ToHaveTextAsync("1:30");
            await Expect(page.Locator(".suite-bell")).ToHaveCountAsync(0);

            await page.Locator(".nav-right summary").Last.ClickAsync();
            await page.Locator(".nav-right").GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
            await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("You have signed out.");

            // A page opened in the older language follows the language chosen in the suite, with one new load.
            dashboard.Language = "fi";
            await using (var other = await browser.NewContextAsync(new() { BaseURL = FakeOidcProvider.PublicUrl, Locale = "en-GB" }))
            {
                var second = await other.NewPageAsync();
                await second.GotoAsync("/auth/oidc/login?next=%2Faccount&lang=en");
                await Expect(second.Locator("html[lang=fi]")).ToBeAttachedAsync();
                await Expect(second.Locator(".brand")).ToContainTextAsync("Tuntikirjaus");
                Assert.EndsWith("/account", second.Url, StringComparison.Ordinal);
            }
            Assert.Empty(problems);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"{e.Message}\n{string.Join('\n', problems)}\n--- {page.Url}\n{await page.Locator("body").InnerTextAsync()}", e);
        }
    }

    [GeneratedRegex(@"^\s*←\s*Business Suite\s*$")]
    private static partial Regex BackText();

    /// <summary>What does not fit: parts of the header outside the screen or on top of each other, and a page wider than the screen.</summary>
    private const string HeaderProblems = """
        () => {
            const parts = [...document.querySelectorAll('.topbar a, .topbar summary, .topbar button, .suite-bell-badge')]
                .filter(e => e.checkVisibility()).map(e => ({ e, name: e.textContent.trim(), box: e.getBoundingClientRect() }));
            const found = parts.filter(p => p.box.left < 0 || p.box.right > innerWidth + 1).map(p => `${p.name} is outside`);
            parts.forEach((a, i) => parts.slice(i + 1).forEach(b => {
                const wide = Math.min(a.box.right, b.box.right) - Math.max(a.box.left, b.box.left);
                const high = Math.min(a.box.bottom, b.box.bottom) - Math.max(a.box.top, b.box.top);
                if (!a.e.contains(b.e) && wide > 1 && high > 1) found.push(`${a.name} and ${b.name} overlap`);
            }));
            if (document.documentElement.scrollWidth > innerWidth) found.push(`the page is ${document.documentElement.scrollWidth} wide`);
            return found;
        }
        """;

    /// <summary>The provider's pages for a person who already has a session there: straight back, signing in and out.</summary>
    private static WebApplication ProviderPages(FakeOidcProvider provider)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var pages = builder.Build();
        pages.MapGet(new Uri(FakeOidcProvider.AuthorizationEndpoint).AbsolutePath, (HttpRequest request) =>
        {
            var claims = FakeOidcProvider.Person("sub-browser", "browser@example.com", "admin");
            claims["name"] = "Maija-Liisa Meikäläinen-Virtanen";
            claims["nonce"] = request.Query["nonce"].ToString();
            var code = provider.IssueCode(provider.Sign(claims), request.Query["code_challenge"].ToString());
            return Results.Redirect($"{request.Query["redirect_uri"]}?code={code}&state={Uri.EscapeDataString(request.Query["state"].ToString())}");
        });
        pages.MapGet(new Uri(FakeOidcProvider.EndSessionEndpoint).AbsolutePath, (HttpRequest request) => Results.Redirect(request.Query["post_logout_redirect_uri"].ToString()));
        return pages;
    }
}
