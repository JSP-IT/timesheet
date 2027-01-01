using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Timesheet.Auth;
using Timesheet.Domain;
using Timesheet.Localization;
using StringWithQualityHeaderValue = Microsoft.Net.Http.Headers.StringWithQualityHeaderValue;

namespace Timesheet.Suite;

/// <summary>
/// Sign-in through an OpenID Connect provider such as the Keycloak of Business Suite: authorization code flow
/// with PKCE, state and nonce. The provider's person is linked to a local user, who then gets the same cookie session
/// as after a password sign-in.
/// </summary>
public static partial class SingleSignOn
{
    /// <summary>The OpenID Connect sign-in scheme.</summary>
    public const string Scheme = "oidc";

    /// <summary>The bearer scheme for the provider's access tokens, used by the suite endpoints and the integration API.</summary>
    public const string BearerScheme = "suite-bearer";

    public const string LoginPath = "/auth/oidc/login";
    public const string CallbackPath = "/auth/oidc/callback";

    /// <summary>Set for a minute when the sign-in page has sent the browser to single sign-on by itself.</summary>
    public const string AutoRedirectCookie = "ts.sso_auto";

    /// <summary>Set by signing out, for the notice on the next sign-in page.</summary>
    public const string SignedOutCookie = "ts.signed_out";

    /// <summary>The name of the ID token among the tokens kept with the session.</summary>
    internal const string IdTokenName = "id_token";

    /// <summary>The access and refresh tokens of a callback, until the person is linked to a user.</summary>
    private const string PendingTokensKey = "ts:suite-tokens";

    /// <summary>The language chosen in the suite, in the protected state of a sign-in and in the request that handles it.</summary>
    private const string LanguageKey = "suite_language";

    public static AuthenticationBuilder AddSingleSignOn(this AuthenticationBuilder builder, SuiteSettings suite, bool secureCookies)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(suite);
        // A local suite may run its provider on plain http; metadata over http is allowed only then.
        var httpsMetadata = suite.Issuer.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var cookieSecurity = secureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;

        builder.AddOpenIdConnect(Scheme, o =>
        {
            o.Authority = suite.Issuer;
            o.RequireHttpsMetadata = httpsMetadata;
            o.ClientId = suite.ClientId;
            o.ClientSecret = suite.ClientSecret;
            o.ResponseType = OpenIdConnectResponseType.Code;
            // The code comes back in the query string of a top-level GET: a cross-site form post (the default
            // form_post mode) would not carry the SameSite=Lax correlation and nonce cookies.
            o.ResponseMode = OpenIdConnectResponseMode.Query;
            o.UsePkce = true;
            o.PushedAuthorizationBehavior = PushedAuthorizationBehavior.Disable;
            o.Scope.Clear();
            o.Scope.Add("openid");
            o.Scope.Add("profile");
            o.Scope.Add("email");
            o.CallbackPath = CallbackPath;
            o.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            // Only the ID token goes into the session cookie (for signing out). The access and refresh tokens, which
            // the app needs to call the other apps of the suite as the person, stay on the server: see SuiteTokenStore.
            o.SaveTokens = false;
            o.GetClaimsFromUserInfoEndpoint = false;
            o.MapInboundClaims = false;
            o.DisableTelemetry = true;
            o.TokenValidationParameters.NameClaimType = "name";

            // State, nonce and PKCE verifier live for ten minutes in HttpOnly cookies. They must be SameSite=Lax:
            // the callback is a cross-site navigation from the provider.
            o.RemoteAuthenticationTimeout = TimeSpan.FromMinutes(10);
            o.ProtocolValidator.NonceLifetime = TimeSpan.FromMinutes(10);
            o.CorrelationCookie.Name = "ts.oidc.state.";
            o.CorrelationCookie.SameSite = SameSiteMode.Lax;
            o.CorrelationCookie.SecurePolicy = cookieSecurity;
            o.NonceCookie.Name = "ts.oidc.nonce.";
            o.NonceCookie.SameSite = SameSiteMode.Lax;
            o.NonceCookie.SecurePolicy = cookieSecurity;

            o.Events = new OpenIdConnectEvents
            {
                // The redirect URI comes from the configured public URL, never from request headers.
                OnRedirectToIdentityProvider = context =>
                {
                    context.ProtocolMessage.RedirectUri = suite.RedirectUri;
                    if (context.Properties.Items.TryGetValue(LanguageKey, out var language))
                    {
                        context.ProtocolMessage.UiLocales = language;
                    }
                    return Task.CompletedTask;
                },
                OnTokenValidated = KeepTokens,
                OnTicketReceived = TicketReceivedAsync,
                OnRemoteFailure = RemoteFailureAsync,
            };
        });

        builder.AddJwtBearer(BearerScheme, o =>
        {
            o.Authority = suite.Issuer;
            o.RequireHttpsMetadata = httpsMetadata;
            o.Audience = suite.ClientId;
            o.MapInboundClaims = false;
            o.TokenValidationParameters.ValidateIssuer = true;
            o.TokenValidationParameters.ValidateAudience = true;
            o.TokenValidationParameters.ValidateLifetime = true;
            o.TokenValidationParameters.ValidateIssuerSigningKey = true;
            o.TokenValidationParameters.RequireExpirationTime = true;
            o.TokenValidationParameters.NameClaimType = "name";
        });
        return builder;
    }

    public static void MapSingleSignOn(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // GET /auth/oidc/login?next=/path&lang=fi starts single sign-on. The language, which the person has chosen in the
        // suite, waits beside the address and is taken into use when the person comes back (TicketReceivedAsync).
        app.MapGet(LoginPath, async (HttpContext http, SuiteSettings suite, ILoggerFactory loggers, string? next, string? lang) =>
        {
            if (!suite.Enabled)
            {
                return Results.NotFound();
            }
            var properties = new AuthenticationProperties { RedirectUri = Endpoints.IsLocal(next) ? next : "/" };
            if (LanguageChoice.Known(lang) is { } language)
            {
                properties.Items[LanguageKey] = language;
                http.Items[LanguageKey] = language;
            }
            try
            {
                await http.ChallengeAsync(Scheme, properties);
            }
            catch (Exception e) when (IsUnavailable(e))
            {
                LogUnavailable(loggers.CreateLogger(typeof(SingleSignOn)), e);
                await SsoErrorPage.WriteAsync(http, StatusCodes.Status503ServiceUnavailable, "sso.unavailable");
            }
            return Results.Empty;
        }).AllowAnonymous();

        app.MapBackchannelLogout();
        SuiteApi.Map(app);
        SuiteData.Map(app);
        SuiteTime.Map(app);
        SuiteTimeProjects.Map(app);
        SuiteApi.MapUnknown(app);
        app.MapSuiteBar();
    }

    /// <summary>
    /// With single sign-on only, the sign-in page has nothing to offer but the single sign-on button, so it starts single
    /// sign-on by itself: a person who has a session at the provider gets in without a click. Returns the address to
    /// go to, or null to show the page: password sign-in is on, or the page already did this within the last minute
    /// (which stops a loop if the session cookie is not kept). The caller leaves out the pages with a message.
    /// </summary>
    public static string? AutomaticSignInUrl(HttpContext http, SuiteSettings suite, string? returnUrl)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(suite);
        if (suite.LocalLogin || http.Request.Cookies.ContainsKey(AutoRedirectCookie))
        {
            return null;
        }
        http.Response.Cookies.Append(AutoRedirectCookie, "1", FlashCookie(http, TimeSpan.FromSeconds(60)));
        return LoginPath + "?next=" + Uri.EscapeDataString(Endpoints.IsLocal(returnUrl) ? returnUrl! : "/");
    }

    /// <summary>Leaves a note for the next sign-in page, which then says that the person has signed out.</summary>
    public static void RememberSignOut(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        http.Response.Cookies.Append(SignedOutCookie, "1", FlashCookie(http, TimeSpan.FromMinutes(5)));
    }

    /// <summary>Takes the note left by signing out: true once, on the first sign-in page after it.</summary>
    public static bool TakeSignedOut(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (!http.Request.Cookies.ContainsKey(SignedOutCookie))
        {
            return false;
        }
        http.Response.Cookies.Delete(SignedOutCookie, FlashCookie(http, TimeSpan.Zero));
        return true;
    }

    /// <summary>A short-lived HttpOnly cookie for a note between two requests, secure like the session cookie.</summary>
    private static CookieOptions FlashCookie(HttpContext http, TimeSpan maxAge) => new()
    {
        MaxAge = maxAge,
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = http.Request.IsHttps || http.RequestServices.GetRequiredService<IConfiguration>().GetValue("Security:SecureCookies", false),
        Path = "/",
        IsEssential = true,
    };

    /// <summary>
    /// Where the browser goes after the local session has ended: the provider's end-session endpoint for a session
    /// that came from single sign-on, or null.
    /// </summary>
    public static async Task<string?> EndSessionUrlAsync(HttpContext http, SuiteSettings suite, string? idToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(suite);
        if (!suite.Enabled || string.IsNullOrEmpty(idToken))
        {
            return null;
        }

        var options = http.RequestServices.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(Scheme);
        try
        {
            var configuration = await options.ConfigurationManager!.GetConfigurationAsync(http.RequestAborted);
            return string.IsNullOrEmpty(configuration.EndSessionEndpoint)
                ? null
                : QueryHelpers.AddQueryString(configuration.EndSessionEndpoint, new Dictionary<string, string?>
                {
                    ["client_id"] = suite.ClientId,
                    ["post_logout_redirect_uri"] = suite.PostLogoutRedirectUri,
                    ["id_token_hint"] = idToken,
                });
        }
        catch (Exception e) when (IsUnavailable(e))
        {
            LogUnavailable(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SingleSignOn)), e);
            return null;
        }
    }

    /// <summary>The ID token kept with a single sign-on session, for signing out at the provider.</summary>
    public static async Task<string?> SessionIdTokenAsync(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var session = await http.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return session.Properties?.GetTokenValue(IdTokenName);
    }

    /// <summary>
    /// Maps a verified identity to an active local user. On failure returns the HTTP status and the message key to
    /// show instead. A new user gets the given language.
    /// </summary>
    public static async Task<(User? User, int Status, string Message)> ResolveAsync(AccountService accounts, SsoIdentity identity, string locale,
        bool signIn, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.Role is not { } role)
        {
            return (null, StatusCodes.Status403Forbidden, "sso.no_access");
        }
        if (AccountService.NormalizeEmail(identity.Email).Length == 0)
        {
            return (null, StatusCodes.Status403Forbidden, "sso.no_email");
        }

        var result = await accounts.LinkSingleSignOnAsync(identity.Subject, identity.Email, identity.EmailVerified, identity.Name, role, locale, signIn, ct);
        return result.Outcome switch
        {
            SsoLinkOutcome.Success => (result.User, StatusCodes.Status200OK, ""),
            SsoLinkOutcome.Inactive => (null, StatusCodes.Status403Forbidden, "sso.inactive"),
            _ => (null, StatusCodes.Status403Forbidden, "sso.email_conflict"),
        };
    }

    /// <summary>
    /// The language of a request outside the pages (before request localization runs): the one chosen in the suite for
    /// this sign-in, then the language cookie, then the browser's preference, then the configured default.
    /// </summary>
    public static string RequestLanguage(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (http.Items[LanguageKey] is string chosen)
        {
            return chosen;
        }
        if (http.Request.Cookies[LanguageProvider.CookieName] is { Length: > 0 } cookie)
        {
            return Text.Normalize(cookie);
        }
        var fallback = http.RequestServices.GetRequiredService<IConfiguration>()["App:DefaultLanguage"] ?? "fi";
        return Language(http.Request.Headers.AcceptLanguage.ToString(), fallback);
    }

    /// <summary>Finnish or English from an Accept-Language header, by preference; otherwise the fallback.</summary>
    public static string Language(string? acceptLanguage, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(acceptLanguage) && StringWithQualityHeaderValue.TryParseList([acceptLanguage], out var values))
        {
            foreach (var value in values.Where(v => (v.Quality ?? 1) > 0).OrderByDescending(v => v.Quality ?? 1))
            {
                var language = value.Value.ToString().Split('-')[0].ToLowerInvariant();
                if (Text.Languages.Contains(language))
                {
                    return language;
                }
            }
        }
        return Text.Normalize(fallback);
    }

    /// <summary>The provider could not be reached (discovery, key set or token endpoint).</summary>
    public static bool IsUnavailable(Exception e)
    {
        for (var inner = e; inner is not null; inner = inner.InnerException)
        {
            if (inner is HttpRequestException or TaskCanceledException
                || (inner is InvalidOperationException && inner.Message.Contains("IDX20803", StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Keeps the ID token with the session, for signing out at the provider. The access and refresh tokens wait in the
    /// request until the response has passed every check and the person is linked (<see cref="TicketReceivedAsync"/>).
    /// </summary>
    private static Task KeepTokens(TokenValidatedContext context)
    {
        var idToken = context.TokenEndpointResponse?.IdToken ?? context.ProtocolMessage?.IdToken;
        if (!string.IsNullOrEmpty(idToken))
        {
            context.Properties ??= new AuthenticationProperties();
            context.Properties.StoreTokens([new AuthenticationToken { Name = IdTokenName, Value = idToken }]);
        }
        var now = context.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        if (SuiteTokenSet.FromResponse(context.TokenEndpointResponse, now) is { } tokens)
        {
            context.HttpContext.Items[PendingTokensKey] = tokens;
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Links the person to a local user once the response has passed every check, the nonce included (the handler
    /// checks the nonce only after the TokenValidated event), and replaces the provider's claims with the app's own.
    /// </summary>
    private static async Task TicketReceivedAsync(TicketReceivedContext context)
    {
        var http = context.HttpContext;
        var suite = http.RequestServices.GetRequiredService<SuiteSettings>();
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SingleSignOn));
        var chosen = TakeLanguage(http, context.Properties);
        var identity = context.Principal is null ? null : SsoIdentity.FromClaims(context.Principal, suite.ClientId);
        if (identity is null)
        {
            await SsoErrorPage.WriteAsync(http, StatusCodes.Status400BadRequest, "sso.failed");
            context.HandleResponse();
            return;
        }

        var accounts = http.RequestServices.GetRequiredService<AccountService>();
        var (user, status, message) = await ResolveAsync(accounts, identity, RequestLanguage(http), signIn: true, http.RequestAborted);
        if (user is null)
        {
            LogRefused(logger, message);
            await SsoErrorPage.WriteAsync(http, status, message);
            context.HandleResponse();
            return;
        }

        // The language chosen in the suite holds from the first page on, as if chosen with the app's own switch.
        if (chosen is not null)
        {
            user = await accounts.SetLanguageAsync(user.Id, chosen, http.RequestAborted) ?? user;
            LanguageChoice.Remember(http, chosen);
        }

        // The same session as after a password sign-in, with the ID token kept above.
        var providerSession = context.Principal!.FindFirstValue("sid");
        context.Principal = AccountService.Principal(user);
        context.Properties ??= new AuthenticationProperties();
        context.Properties.IsPersistent = false;

        // The session that this sign-in replaces no longer needs its tokens. With an integration that calls another
        // app, or the suite bar, the new session keeps its access and refresh tokens on the server; the cookie only
        // names them.
        var tokens = http.RequestServices.GetRequiredService<SuiteTokenStore>();
        tokens.RemoveCookieSession(http);
        if (suite.KeepsTokens && http.Items[PendingTokensKey] is SuiteTokenSet pending)
        {
            ((ClaimsIdentity)context.Principal.Identity!).AddClaim(new Claim(SuiteTokenStore.SessionClaim, tokens.Add(user.Id, pending, providerSession, identity.Subject)));
        }
    }

    /// <summary>Moves the language chosen in the suite from the state of the sign-in to the request; null without one.</summary>
    private static string? TakeLanguage(HttpContext http, AuthenticationProperties? properties)
    {
        if (properties is null || !properties.Items.Remove(LanguageKey, out var language))
        {
            return null;
        }
        http.Items[LanguageKey] = language;
        return language;
    }

    private static async Task RemoteFailureAsync(RemoteFailureContext context)
    {
        var http = context.HttpContext;
        TakeLanguage(http, context.Properties);
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SingleSignOn));
        var unavailable = context.Failure is not null && IsUnavailable(context.Failure);
        LogFailed(logger, context.Failure?.Message ?? "unknown error");
        await SsoErrorPage.WriteAsync(http, unavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status400BadRequest,
            unavailable ? "sso.unavailable" : "sso.failed");
        context.HandleResponse();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Single sign-on provider is not reachable")]
    private static partial void LogUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Single sign-on failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Single sign-on refused: {Reason}")]
    private static partial void LogRefused(ILogger logger, string reason);
}
