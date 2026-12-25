#:package Microsoft.Playwright@1.66.1
#:property PublishAot=false
#:property TreatWarningsAsErrors=false
#:property RestorePackagesWithLockFile=false
#:property ManagePackageVersionsCentrally=false

// Takes the README's screenshots with Google Chrome from a running application with the sample data:
//   dotnet run scripts/screenshots.cs http://localhost:8080
using Microsoft.Playwright;

var address = args.Length > 0 ? args[0] : "http://localhost:8080";
var folder = Path.Combine(Directory.GetCurrentDirectory(), "docs", "screenshots");
using var playwright = await Playwright.CreateAsync();
await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "chrome" });

async Task<IPage> SignInAsync(string user, string language, ColorScheme theme = ColorScheme.Light, int width = 1280)
{
    var context = await browser.NewContextAsync(new() { BaseURL = address, ColorScheme = theme, Locale = language == "fi" ? "fi-FI" : "en-GB", ViewportSize = new() { Width = width, Height = 800 } });
    var page = await context.NewPageAsync();
    await page.GotoAsync("/login");
    await page.FillAsync("#email", user + "@example.com");
    await page.FillAsync("#password", "sample-password");
    await page.ClickAsync("button.btn-block");
    await page.WaitForSelectorAsync("fieldset.ready:enabled");
    var other = page.Locator($"form[action='/language'] button[value='{language}']").First;
    if (await page.EvaluateAsync<string>("document.documentElement.lang") != language)
    {
        await other.ClickAsync();
        await page.WaitForFunctionAsync("l => document.documentElement.lang === l", language);
    }
    return page;
}

async Task ShootAsync(IPage page, string url, string name)
{
    await page.GotoAsync(url);
    await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
    await page.ScreenshotAsync(new() { Path = Path.Combine(folder, name + ".png"), FullPage = true });
    Console.WriteLine(name);
}

foreach (var language in new[] { "en", "fi" })
{
    var suffix = language == "fi" ? "-fi" : "";
    await ShootAsync(await SignInAsync("employee", language), "/", "week" + suffix);
    var lead = await SignInAsync("supervisor", language);
    await ShootAsync(lead, "/approvals", "approvals" + suffix);
    await ShootAsync(lead, (await lead.Locator("table a").First.GetAttributeAsync("href"))!, "approve" + suffix);
}
await ShootAsync(await SignInAsync("employee", "en", ColorScheme.Dark), "/", "week-dark");
await ShootAsync(await SignInAsync("employee", "en", width: 390), "/", "week-phone");
await ShootAsync(await SignInAsync("admin", "en"), "/admin/audit", "audit");
