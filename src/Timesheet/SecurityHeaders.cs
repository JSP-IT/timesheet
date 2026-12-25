using Timesheet.Suite;

namespace Timesheet;

/// <summary>Security headers for every response: a strict Content Security Policy, no framing and no caching of signed-in pages.</summary>
public sealed class SecurityHeaders(RequestDelegate next, SuiteSettings suite)
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; " +
        "connect-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'self'; object-src 'none'";

    /// <summary>With single sign-on, signing out continues at the provider, which is a form that leads there.</summary>
    private readonly string policy = suite.Enabled
        ? ContentSecurityPolicy.Replace("form-action 'self'", $"form-action 'self' {suite.IssuerOrigin}", StringComparison.Ordinal)
        : ContentSecurityPolicy;

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = policy;
            headers.XFrameOptions = "DENY";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "same-origin";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            if (context.Request.IsHttps)
            {
                headers.StrictTransportSecurity = "max-age=31536000";
            }
            if (context.User.Identity?.IsAuthenticated == true)
            {
                headers.CacheControl = "no-store, private";
            }
            return Task.CompletedTask;
        });
        return next(context);
    }
}
