using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Features;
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

        app.MapPost("/language", async (HttpContext context, IAntiforgery antiforgery, SuiteBarClient bar) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.BadRequest();
            }
            var form = await context.Request.ReadFormAsync();
            var language = Text.Normalize(form["language"]);
            var returnUrl = form["returnUrl"].ToString();
            await LanguageChoice.SaveAsync(context, language);
            // Also when the person has already left the page: the choice holds in the whole suite.
            await bar.ChooseLanguageAsync(context.User, language, CancellationToken.None);
            return Results.LocalRedirect(IsLocal(returnUrl) ? returnUrl : "/");
        });

        app.MapSingleSignOn();

        app.MapGet("/people/{userId:int}/personal-data.json", PersonalDataAsync).RequireAuthorization();

        app.MapPost("/admin/references.json", ReferencesAsync).RequireAuthorization();

        app.MapGet("/reports/invoiced-time.csv", InvoicedTimeAsync).RequireAuthorization();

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

    /// <summary>The same entries as on the page of the invoicing status. What is not known is told so in the file too.</summary>
    private static async Task<IResult> InvoicedTimeAsync(ClaimsPrincipal principal, AccountService accounts, SuiteInvoicedTime invoiced, string? from, string? to, string? show, CancellationToken ct)
    {
        if (!SuiteApi.TryGetDay(from, out var first) || !SuiteApi.TryGetDay(to, out var last))
        {
            return Results.NotFound();
        }
        try
        {
            var report = await invoiced.GetAsync(principal, await accounts.ActorAsync(principal, ct), first, last, Text.CurrentLanguage, ct);
            return Results.File(WeekReport.Csv(report.Visible(InvoicedShow.Normalize(show)), Text.CurrentLanguage), "text/csv; charset=utf-8", $"invoicing-status-{from}-{to}.csv");
        }
        catch (WorkException)
        {
            return Results.NotFound();
        }
    }

    /// <summary>The project reference file. It belongs to the suite's features, so without single sign-on there is none.</summary>
    private static async Task<IResult> ReferencesAsync(HttpContext context, IAntiforgery antiforgery, SuiteSettings suite, AccountService accounts, ReferenceFileService references)
    {
        if (!suite.Enabled)
        {
            return Results.NotFound();
        }
        // Read first: every customer and project may be chosen, which is more fields than a form has by default.
        await context.Request.ReadFormAsync(new FormOptions { ValueCountLimit = 10 * ReferenceFileService.MaxRecords }, context.RequestAborted);
        if (!await antiforgery.IsRequestValidAsync(context))
        {
            return Results.BadRequest();
        }
        List<int> Numbers(string name) => [.. context.Request.Form[name].Select(v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)];
        try
        {
            var file = await references.ExportAsync(await accounts.ActorAsync(context.User, context.RequestAborted), Numbers("customer"), Numbers("project"), context.RequestAborted);
            return Results.File(file, "application/json", "project-references.json");
        }
        catch (WorkException e) when (e.Key is "references_none" or "references_too_many")
        {
            return Results.LocalRedirect("/admin/references?refused=" + e.Key);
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
