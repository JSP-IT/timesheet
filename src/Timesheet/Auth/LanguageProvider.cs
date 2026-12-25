using Microsoft.AspNetCore.Localization;
using Timesheet.Localization;

namespace Timesheet.Auth;

/// <summary>
/// The language of a request: the signed-in user's own choice, otherwise the language cookie set on the sign-in
/// page, otherwise the browser's preference, otherwise the configured default.
/// </summary>
public sealed class LanguageProvider : RequestCultureProvider
{
    public const string CookieName = "ts.lang";

    public override Task<ProviderCultureResult?> DetermineProviderCultureResult(HttpContext httpContext)
    {
        var language = httpContext.User.FindFirst(AccountService.LocaleClaim)?.Value
            ?? httpContext.Request.Cookies[CookieName];
        if (language is null)
        {
            var header = httpContext.Request.Headers.AcceptLanguage.ToString();
            if (header.StartsWith("fi", StringComparison.OrdinalIgnoreCase))
            {
                language = "fi";
            }
            else if (header.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            {
                language = "en";
            }
        }
        if (language is null)
        {
            return NullProviderCultureResult;
        }
        var culture = Text.Culture(language).Name;
        return Task.FromResult<ProviderCultureResult?>(new ProviderCultureResult(culture, culture));
    }
}
