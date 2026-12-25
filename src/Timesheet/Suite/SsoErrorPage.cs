using System.Text.Encodings.Web;
using System.Text.Unicode;
using Timesheet.Localization;

namespace Timesheet.Suite;

/// <summary>The page shown when single sign-on does not succeed: a plain document with a translated message.</summary>
public static class SsoErrorPage
{
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    public static async Task WriteAsync(HttpContext http, int statusCode, string messageKey)
    {
        ArgumentNullException.ThrowIfNull(http);
        var language = SingleSignOn.RequestLanguage(http);
        string T(string key) => Encoder.Encode(Text.Get(language, key));
        http.Response.StatusCode = statusCode;
        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers.CacheControl = "no-store";
        await http.Response.WriteAsync($"""
            <!DOCTYPE html>
            <html lang="{language}">
            <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                <meta name="color-scheme" content="light dark" />
                <title>{T("sso.error_title")} – {T("app.name")}</title>
                <link rel="icon" type="image/svg+xml" href="/favicon.svg" />
                <link rel="stylesheet" href="/app.css" />
            </head>
            <body>
                <div class="auth">
                    <main class="auth-card" id="main">
                        <div class="card card-body stack">
                            <h1>{T("sso.error_title")}</h1>
                            <div class="alert alert-error" role="alert">{T(messageKey)}</div>
                            <a class="btn btn-primary btn-block" href="/login">{T("sso.back_to_sign_in")}</a>
                        </div>
                    </main>
                </div>
            </body>
            </html>
            """, http.RequestAborted);
    }
}
