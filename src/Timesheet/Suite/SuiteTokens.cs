using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Timesheet.Auth;
using Timesheet.Domain;

namespace Timesheet.Suite;

/// <summary>
/// The provider's tokens of one single sign-on session: what the app needs to call the other apps of JSP-IT Business
/// Suite as the person. The class has no readable string form, so the tokens cannot end up in a log by accident.
/// </summary>
public sealed class SuiteTokenSet
{
    public required string AccessToken { get; init; }

    public string? RefreshToken { get; init; }

    public required DateTimeOffset AccessTokenExpiresAt { get; init; }

    /// <summary>When the refresh token expires, or null when the provider does not say.</summary>
    public DateTimeOffset? RefreshTokenExpiresAt { get; init; }

    public override string ToString() => nameof(SuiteTokenSet);

    /// <summary>
    /// Reads a token endpoint response (<c>access_token</c>, <c>expires_in</c>, <c>refresh_token</c> and Keycloak's
    /// <c>refresh_expires_in</c>). Null when there is no access token.
    /// </summary>
    public static SuiteTokenSet? FromResponse(OpenIdConnectMessage? response, DateTimeOffset now)
    {
        if (response is null || string.IsNullOrEmpty(response.AccessToken))
        {
            return null;
        }

        // Without a lifetime the token is used for a minute at most and then refreshed.
        var accessSeconds = Seconds(response.ExpiresIn) ?? 60;
        var refreshSeconds = Seconds(response.GetParameter("refresh_expires_in"));
        return new SuiteTokenSet
        {
            AccessToken = response.AccessToken,
            RefreshToken = string.IsNullOrEmpty(response.RefreshToken) ? null : response.RefreshToken,
            AccessTokenExpiresAt = now.AddSeconds(accessSeconds),
            // Keycloak sends 0 for a refresh token without its own expiry (an offline token).
            RefreshTokenExpiresAt = refreshSeconds is > 0 ? now.AddSeconds(refreshSeconds.Value) : null,
        };

        static int? Seconds(string? value) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
    }
}

/// <summary>
/// Keeps the access and refresh tokens of single sign-on sessions in the server's memory, refreshes them before they
/// expire and discards them when the session ends. The session cookie carries only a random session id
/// (<see cref="SessionClaim"/>), so the tokens never reach the browser. A restart of the app forgets the tokens: the
/// integrations then ask the person to sign in again.
/// </summary>
public sealed partial class SuiteTokenStore(TimeProvider clock, SuiteSettings suite, IOptionsMonitor<OpenIdConnectOptions> oidc,
    IOptionsMonitor<CookieAuthenticationOptions> cookies, ILogger<SuiteTokenStore> logger)
{
    /// <summary>The claim in the session cookie that names the session's tokens in this store.</summary>
    public const string SessionClaim = "ts:suite_session";

    /// <summary>An access token that expires within this time is refreshed before a call.</summary>
    public static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(30);

    /// <summary>Time limit of one call to another app or to the provider's token endpoint.</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, Entry> sessions = new(StringComparer.Ordinal);
    private DateTimeOffset nextSweep;

    /// <summary>The number of sessions with tokens, for tests and diagnostics.</summary>
    public int Count => sessions.Count;

    /// <summary>The idle lifetime of the session cookie; tokens unused for longer belong to an ended session.</summary>
    private TimeSpan SessionLifetime => cookies.Get(CookieAuthenticationDefaults.AuthenticationScheme).ExpireTimeSpan;

    /// <summary>
    /// Keeps the tokens of a new session and returns its random id for the session cookie. The provider's session and
    /// subject are for <see cref="RemoveEnded"/>.
    /// </summary>
    public string Add(int userId, SuiteTokenSet tokens, string? providerSession = null, string? subject = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        Sweep();
        var id = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        sessions[id] = new Entry(userId, tokens, clock.GetUtcNow()) { ProviderSession = providerSession, Subject = subject };
        return id;
    }

    /// <summary>Discards the tokens of a session that ends.</summary>
    public void Remove(string? sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            sessions.TryRemove(sessionId, out _);
        }
    }

    /// <summary>Discards the tokens of the sessions that the provider has ended.</summary>
    public void RemoveEnded(EndedSession ended)
    {
        ArgumentNullException.ThrowIfNull(ended);
        foreach (var (id, entry) in sessions)
        {
            if (ended.SessionId is null ? entry.Subject == ended.Subject : entry.ProviderSession == ended.SessionId)
            {
                sessions.TryRemove(id, out _);
            }
        }
    }

    /// <summary>Discards the tokens of the session of a signed-in person.</summary>
    public void Remove(ClaimsPrincipal? principal) => Remove(principal?.FindFirstValue(SessionClaim));

    /// <summary>
    /// Discards the tokens of the session in the request's session cookie, if there is one. Reads the cookie directly,
    /// without the cookie handler's events, so it is safe in the middle of another sign-in.
    /// </summary>
    public void RemoveCookieSession(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var options = cookies.Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var cookie = options.CookieManager.GetRequestCookie(http, options.Cookie.Name!);
        if (!string.IsNullOrEmpty(cookie))
        {
            Remove(options.TicketDataFormat.Unprotect(cookie)?.Principal);
        }
    }

    /// <summary>
    /// A valid access token of the signed-in person's session, refreshed first when it expires within
    /// <see cref="RefreshMargin"/>; or null when the person must sign in again: the session has no tokens (it started
    /// before this version, with a password, or before a restart) or the refresh failed. Refreshes of one session are
    /// serialized, so parallel calls never use one refresh token twice.
    /// </summary>
    public async Task<string?> AccessTokenAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        var id = user.FindFirstValue(SessionClaim);
        var userId = user.Id();
        if (id is null || userId == 0 || !sessions.TryGetValue(id, out var entry) || entry.UserId != userId)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        if (entry.ExpiresAt(SessionLifetime) <= now)
        {
            Remove(id);
            return null;
        }

        entry.LastUsed = now;
        if (entry.Tokens.AccessTokenExpiresAt - RefreshMargin > now)
        {
            return entry.Tokens.AccessToken;
        }

        Task<string?> refresh;
        lock (entry)
        {
            // The first caller starts the refresh; parallel callers wait for the same one.
            entry.Refreshing ??= RefreshAsync(id, entry);
            refresh = entry.Refreshing;
        }

        return await refresh.WaitAsync(ct);
    }

    private async Task<string?> RefreshAsync(string id, Entry entry)
    {
        // Let the caller's lock statement finish before anything else happens.
        await Task.Yield();
        try
        {
            var now = clock.GetUtcNow();
            var current = entry.Tokens;
            if (current.AccessTokenExpiresAt - RefreshMargin > now)
            {
                return current.AccessToken;
            }

            if (current.RefreshToken is null || current.RefreshTokenExpiresAt <= now)
            {
                Remove(id);
                return null;
            }

            var refreshed = await RequestAsync(current.RefreshToken, id);
            if (refreshed is null)
            {
                return null;
            }

            // A provider that does not rotate refresh tokens sends none back: the old one stays valid.
            entry.Tokens = refreshed.RefreshToken is null
                ? new SuiteTokenSet
                {
                    AccessToken = refreshed.AccessToken,
                    AccessTokenExpiresAt = refreshed.AccessTokenExpiresAt,
                    RefreshToken = current.RefreshToken,
                    RefreshTokenExpiresAt = current.RefreshTokenExpiresAt,
                }
                : refreshed;
            return refreshed.AccessToken;
        }
        finally
        {
            lock (entry)
            {
                entry.Refreshing = null;
            }
        }
    }

    /// <summary>
    /// Asks the provider's token endpoint for new tokens (<c>grant_type=refresh_token</c> with the app's client id and
    /// secret). A refusal discards the session's tokens; an unreachable provider keeps them for a later try.
    /// </summary>
    private async Task<SuiteTokenSet?> RequestAsync(string refreshToken, string id)
    {
        using var timeout = new CancellationTokenSource(CallTimeout);
        try
        {
            var options = oidc.Get(SingleSignOn.Scheme);
            var configuration = await options.ConfigurationManager!.GetConfigurationAsync(timeout.Token);
            using var request = new HttpRequestMessage(HttpMethod.Post, configuration.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = refreshToken,
                    ["client_id"] = suite.ClientId,
                    ["client_secret"] = suite.ClientSecret,
                }),
            };
            using var response = await options.Backchannel.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                LogRefreshRefused(logger, (int)response.StatusCode);
                if ((int)response.StatusCode is >= 400 and < 500)
                {
                    Remove(id);
                }

                return null;
            }

            var tokens = SuiteTokenSet.FromResponse(new OpenIdConnectMessage(await response.Content.ReadAsStringAsync(timeout.Token)), clock.GetUtcNow());
            if (tokens is null)
            {
                Remove(id);
            }

            return tokens;
        }
        catch (Exception e) when (SingleSignOn.IsUnavailable(e) || e is OperationCanceledException or ArgumentException or System.Text.Json.JsonException)
        {
            LogRefreshFailed(logger, e.GetType().Name);
            return null;
        }
    }

    /// <summary>Drops the tokens of sessions that have ended without signing out, at most once a minute.</summary>
    private void Sweep()
    {
        var now = clock.GetUtcNow();
        if (now < nextSweep)
        {
            return;
        }

        nextSweep = now + SweepInterval;
        var lifetime = SessionLifetime;
        foreach (var (id, entry) in sessions)
        {
            if (entry.ExpiresAt(lifetime) <= now)
            {
                sessions.TryRemove(id, out _);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The single sign-on provider refused to refresh a session's tokens ({Status})")]
    private static partial void LogRefreshRefused(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refreshing a session's tokens failed: {Reason}")]
    private static partial void LogRefreshFailed(ILogger logger, string reason);

    private sealed class Entry(int userId, SuiteTokenSet tokens, DateTimeOffset now)
    {
        public int UserId { get; } = userId;

        public string? ProviderSession { get; init; }

        public string? Subject { get; init; }

        public SuiteTokenSet Tokens { get; set; } = tokens;

        public DateTimeOffset LastUsed { get; set; } = now;

        public Task<string?>? Refreshing { get; set; }

        /// <summary>
        /// The session has ended when it has been idle longer than the session cookie lives, or when its tokens can no
        /// longer be used or refreshed.
        /// </summary>
        public DateTimeOffset ExpiresAt(TimeSpan sessionLifetime)
        {
            var idle = LastUsed + sessionLifetime;
            var usable = Tokens.RefreshToken is null
                ? Tokens.AccessTokenExpiresAt
                : Tokens.RefreshTokenExpiresAt ?? DateTimeOffset.MaxValue;
            return idle < usable ? idle : usable;
        }
    }
}
