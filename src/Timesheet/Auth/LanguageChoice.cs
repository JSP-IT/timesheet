using Timesheet.Localization;

namespace Timesheet.Auth;

/// <summary>
/// Takes a language into use for the person of a request: chosen with the app's own switch, or in JSP-IT Business Suite.
/// </summary>
public static class LanguageChoice
{
    /// <summary>One of the app's languages exactly as given, or null: an unknown language changes nothing.</summary>
    public static string? Known(string? language) => language is not null && Text.Languages.Contains(language) ? language : null;

    /// <summary>Keeps the language in the browser, for the pages before sign-in.</summary>
    public static void Remember(HttpContext http, string language)
    {
        ArgumentNullException.ThrowIfNull(http);
        http.Response.Cookies.Append(LanguageProvider.CookieName, language, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = http.Request.IsHttps,
            MaxAge = TimeSpan.FromDays(365),
        });
    }

    /// <summary>Keeps the language in the browser and, for a signed-in person, in the account and the session.</summary>
    public static async Task SaveAsync(HttpContext http, string language)
    {
        ArgumentNullException.ThrowIfNull(http);
        Remember(http, language);
        if (http.User.Identity?.IsAuthenticated != true)
        {
            return;
        }
        var accounts = http.RequestServices.GetRequiredService<AccountService>();
        if (await accounts.SetLanguageAsync(http.User.Id(), language) is { } user)
        {
            await AccountService.RenewAsync(http, user);
        }
    }
}
