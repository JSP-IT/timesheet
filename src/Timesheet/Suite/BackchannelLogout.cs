using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Timesheet.Data;
using Timesheet.Domain;
using MediaTypeHeaderValue = Microsoft.Net.Http.Headers.MediaTypeHeaderValue;

namespace Timesheet.Suite;

/// <summary>
/// OpenID Connect Back-Channel Logout 1.0: the provider tells the app that a person has signed out, wherever that
/// happened, and the app ends its sessions that came from there. A session is a signed cookie without a row on the
/// server, so the app keeps the ended ones (<see cref="EndedSession"/>) and refuses their cookies: at the next request, and
/// for an open page at its next check, which is within a minute.
/// </summary>
public static partial class BackchannelLogout
{
    public const string Path = "/auth/oidc/backchannel-logout";

    public const int MaxBodyBytes = 64 * 1024;

    private const string SessionIdClaim = "ts:sso_sid";
    private const string SubjectClaim = "ts:sso_sub";
    private const string IssuedAtClaim = "ts:sso_iat";

    private const string LogoutEvent = "http://schemas.openid.net/event/backchannel-logout";

    /// <summary>The length of the database columns.</summary>
    private const int MaxIdLength = 255;

    /// <summary>An ended session is remembered at least this long, also if the setting for the cookie's life was longer before.</summary>
    private static readonly TimeSpan KeptAtLeast = TimeSpan.FromDays(30);

    public static void MapBackchannelLogout(this IEndpointRouteBuilder app) =>
        // The signature of the token is the authorization: no cookie, and so nothing for an antiforgery token to protect.
        app.MapPost(Path, async (HttpContext http, SuiteSettings suite, IOptionsMonitor<JwtBearerOptions> bearer, IOptionsMonitor<CookieAuthenticationOptions> cookies,
            IDbContextFactory<TimesheetDbContext> dbFactory, SuiteTokenStore tokens, TimeProvider clock, ILoggerFactory loggers) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!suite.Enabled)
            {
                return Results.NotFound();
            }

            var logger = loggers.CreateLogger(typeof(BackchannelLogout));
            EndedSession? ended;
            string problem;
            try
            {
                (ended, problem) = await ReadTokenAsync(http.Request, http.RequestAborted) is { } token
                    ? await ValidateAsync(token, bearer.Get(SingleSignOn.BearerScheme), http.RequestAborted)
                    : (null, "no logout token in the request");
            }
            catch (Exception e) when (SingleSignOn.IsUnavailable(e))
            {
                LogUnavailable(logger, e);
                return Results.Json(new { error = "unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            if (ended is null)
            {
                LogRefused(logger, problem);
                return Results.Json(new { error = "invalid_request" }, statusCode: StatusCodes.Status400BadRequest);
            }

            var cookieLife = cookies.Get(CookieAuthenticationDefaults.AuthenticationScheme).ExpireTimeSpan;
            var now = clock.GetUtcNow();
            ended.ExpiresAt = (now + (cookieLife > KeptAtLeast ? cookieLife : KeptAtLeast)).ToUnixTimeSeconds();
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                // Finished also if the provider hangs up: it does not try again.
                await StoreAsync(db, ended, now.ToUnixTimeSeconds());
            }
            tokens.RemoveEnded(ended);
            return Results.Ok();
        }).AllowAnonymous().DisableAntiforgery();

    /// <summary>
    /// Adds the names of the provider's session to the claims of a session that came from single sign-on, for
    /// <see cref="HasEndedAsync"/>. They come from the ID token that the cookie keeps for signing out, so the sessions from
    /// before this feature have them too.
    /// </summary>
    public static void NameSession(ClaimsPrincipal? principal, AuthenticationProperties properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        if (principal?.Identity is not ClaimsIdentity identity || principal.HasClaim(c => c.Type == SubjectClaim)
            || properties.GetTokenValue(SingleSignOn.IdTokenName) is not { } idToken || Payload(idToken) is not { } claims
            || Id(claims, "sub") is not { } subject)
        {
            return;
        }
        identity.AddClaim(new Claim(SubjectClaim, subject));
        identity.AddClaim(new Claim(IssuedAtClaim, (IssuedAt(claims) ?? 0).ToString(CultureInfo.InvariantCulture)));
        if (Id(claims, "sid") is { } sessionId)
        {
            identity.AddClaim(new Claim(SessionIdClaim, sessionId));
        }
    }

    /// <summary>Whether the provider has ended the session that the person's cookie came from. Never true for a password session.</summary>
    public static async Task<bool> HasEndedAsync(TimesheetDbContext db, ClaimsPrincipal principal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.FindFirstValue(SubjectClaim) is not { } subject)
        {
            return false;
        }
        var sessionId = principal.FindFirstValue(SessionIdClaim);
        _ = long.TryParse(principal.FindFirstValue(IssuedAtClaim), NumberStyles.None, CultureInfo.InvariantCulture, out var issuedAt);
        return await db.EndedSessions.AnyAsync(e => (e.SessionId != null && e.SessionId == sessionId) || (e.Subject == subject && e.IssuedAt >= issuedAt), ct);
    }

    private static async Task StoreAsync(TimesheetDbContext db, EndedSession ended, long now)
    {
        await db.EndedSessions.Where(e => e.ExpiresAt < now).ExecuteDeleteAsync();
        if (!await db.EndedSessions.AnyAsync(e => e.SessionId == ended.SessionId && e.Subject == ended.Subject && (e.SessionId != null || e.IssuedAt >= ended.IssuedAt)))
        {
            db.EndedSessions.Add(ended);
            await db.SaveChangesAsync();
        }
    }

    /// <summary>The logout token of the form, or null. Reads no more than <see cref="MaxBodyBytes"/>.</summary>
    private static async Task<string?> ReadTokenAsync(HttpRequest request, CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) || !type.MediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var body = new byte[MaxBodyBytes + 1];
        var length = await request.Body.ReadAtLeastAsync(body, body.Length, throwOnEndOfStream: false, ct);
        return length <= MaxBodyBytes && QueryHelpers.ParseQuery(Encoding.UTF8.GetString(body, 0, length)).TryGetValue("logout_token", out var values) && values.Count == 1
            ? values[0]
            : null;
    }

    /// <summary>
    /// Checks a logout token and returns what it ends, or null and the reason for the log. The signature, issuer, audience
    /// and expiry are checked exactly as for the access tokens and with the same keys. A token with a key that is not known
    /// makes the app fetch the keys again, at most once in the configuration manager's refresh interval.
    /// </summary>
    private static async Task<(EndedSession? Ended, string Problem)> ValidateAsync(string token, JwtBearerOptions options, CancellationToken ct)
    {
        // Throws when the provider has never answered; the token handler would call the token invalid.
        await options.ConfigurationManager!.GetConfigurationAsync(ct);
        var parameters = options.TokenValidationParameters.Clone();
        parameters.ConfigurationManager = options.ConfigurationManager as BaseConfigurationManager;
        var result = await options.TokenHandlers[0].ValidateTokenAsync(token, parameters);
        if (!result.IsValid || Payload(token) is not { } claims)
        {
            return (null, result.Exception?.GetType().Name ?? "not readable");
        }

        // An ID token or an access token of the same provider has no such event, and an ID token has a nonce.
        if (!claims.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Object || !events.TryGetProperty(LogoutEvent, out _))
        {
            return (null, "not a logout token");
        }
        if (claims.TryGetProperty("nonce", out _))
        {
            return (null, "it has a nonce");
        }
        // The same clock as the token handler's.
        if (IssuedAt(claims) is not { } issuedAt || issuedAt > (DateTimeOffset.UtcNow + parameters.ClockSkew).ToUnixTimeSeconds())
        {
            return (null, "no valid time of issue");
        }
        // With a session id the person's other sessions go on. A session id that cannot be read must not end them all.
        if (claims.TryGetProperty("sid", out _))
        {
            return Id(claims, "sid") is { } sessionId ? (new EndedSession { SessionId = sessionId, IssuedAt = issuedAt }, "") : (null, "no valid session id");
        }
        return Id(claims, "sub") is { } subject ? (new EndedSession { Subject = subject, IssuedAt = issuedAt }, "") : (null, "no session id or subject");
    }

    /// <summary>The claims of a signed token whose signature has been checked already, or null.</summary>
    private static JsonElement? Payload(string token)
    {
        try
        {
            if (token.Split('.') is not [_, var payload, _])
            {
                return null;
            }
            using var document = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(payload));
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }

    private static string? Id(JsonElement claims, string name) =>
        claims.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= MaxIdLength } id ? id : null;

    private static long? IssuedAt(JsonElement claims) =>
        claims.TryGetProperty("iat", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) ? seconds : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "A sign-out from the single sign-on provider was not checked: the provider's keys are not available")]
    private static partial void LogUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A sign-out from the single sign-on provider was refused: {Reason}")]
    private static partial void LogRefused(ILogger logger, string reason);
}
