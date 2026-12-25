using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Timesheet.Auth;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Localization;
using Timesheet.Reports;
using Timesheet.Suite;
using Timesheet.Work;

namespace Timesheet;

/// <summary>HTTP endpoints outside the pages: sign-out, language and report files.</summary>
public static class Endpoints
{
    public static void Map(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost("/logout", async (HttpContext context, IAntiforgery antiforgery, SuiteSettings suite, SuiteTokenStore tokens) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.BadRequest();
            }
            tokens.Remove(context.User);
            // A session from single sign-on also ends at the provider, which then sends the browser back here.
            var idToken = await SingleSignOn.SessionIdTokenAsync(context);
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            SingleSignOn.RememberSignOut(context);
            var endSession = await SingleSignOn.EndSessionUrlAsync(context, suite, idToken);
            return endSession is null ? Results.LocalRedirect("/login") : Results.Redirect(endSession);
        });

        app.MapPost("/language", async (HttpContext context, IAntiforgery antiforgery, IDbContextFactory<TimesheetDbContext> dbFactory) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.BadRequest();
            }
            var form = await context.Request.ReadFormAsync();
            var language = Text.Normalize(form["language"]);
            context.Response.Cookies.Append(LanguageProvider.CookieName, language, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = context.Request.IsHttps,
                MaxAge = TimeSpan.FromDays(365),
            });
            if (context.User.Identity?.IsAuthenticated == true)
            {
                await using var db = await dbFactory.CreateDbContextAsync();
                if (await db.Users.FindAsync(context.User.Id()) is { } user)
                {
                    user.Locale = language;
                    await db.SaveChangesAsync();
                    await AccountService.RenewAsync(context, user);
                }
            }
            var returnUrl = form["returnUrl"].ToString();
            return Results.LocalRedirect(IsLocal(returnUrl) ? returnUrl : "/");
        });

        app.MapSingleSignOn();

        app.MapGet("/people/{userId:int}/personal-data.json", PersonalDataAsync).RequireAuthorization();

        app.MapGet("/reports/{userId:int}/{week}.{format}", async (int userId, string week, string format, ClaimsPrincipal principal,
            AccountService accounts, WeekService weeks, IDbContextFactory<TimesheetDbContext> dbFactory, CancellationToken ct) =>
        {
            if (!IsoWeek.TryParse(week, out var isoWeek) || format is not ("csv" or "pdf"))
            {
                return Results.NotFound();
            }
            try
            {
                var view = await weeks.GetAsync(await accounts.ActorAsync(principal, ct), userId, isoWeek, ct);
                var name = $"timesheet-{userId}-{isoWeek}.{format}";
                if (format == "csv")
                {
                    return Results.File(WeekReport.Csv(view, Text.CurrentLanguage), "text/csv; charset=utf-8", name);
                }
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var organization = await db.Settings.Select(s => s.OrganizationName).SingleAsync(ct);
                return Results.File(WeekReport.Pdf(view, organization, Text.CurrentLanguage), "application/pdf", name);
            }
            catch (WorkException)
            {
                return Results.NotFound();
            }
        }).RequireAuthorization();
    }

    private static async Task<IResult> PersonalDataAsync(int userId, ClaimsPrincipal principal, AccountService accounts, PersonalDataService data, CancellationToken ct)
    {
        try
        {
            return Results.File(await data.ExportAsync(await accounts.ActorAsync(principal, ct), userId, ct), "application/json", $"personal-data-{userId}.json");
        }
        catch (WorkException)
        {
            return Results.NotFound();
        }
    }

    public static bool IsLocal(string? url) =>
        !string.IsNullOrEmpty(url) && url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal) && !url.StartsWith("/\\", StringComparison.Ordinal)
        // Browsers leave tabs and line breaks out of an address, so "/\t/host" would mean "//host".
        && !url.Any(char.IsControl);
}
