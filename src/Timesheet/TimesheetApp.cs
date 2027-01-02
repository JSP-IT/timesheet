using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Timesheet.Auth;
using Timesheet.Components;
using Timesheet.Data;
using Timesheet.Localization;
using Timesheet.Suite;
using Timesheet.Work;

namespace Timesheet;

/// <summary>
/// The whole application for one organization: its services, its database brought up to date, and its pages. It reads only the configuration of
/// the builder it is given, and keeps nothing in static fields, so that one process can hold several of them (<see cref="Hosting.Organizations"/>).
/// </summary>
internal static class TimesheetApp
{
    public static async Task<WebApplication> BuildAsync(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var secureCookies = config.GetValue("Security:SecureCookies", false);
        var trustedNetworks = TrustedNetworks.Read(config);
        var suite = SuiteSettings.Load(config);

        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddTimesheetDatabase(config);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddWorkServices();
        builder.Services.AddSingleton<AccountService>();
        builder.Services.AddSingleton(suite);
        builder.Services.AddSingleton<SuiteTokenStore>();
        builder.Services.AddSingleton<SuiteBarClient>();
        builder.Services.AddSingleton<SuiteReader>();
        builder.Services.AddSingleton<SuiteCalls>();
        builder.Services.AddSingleton<SuiteDirectory>();
        builder.Services.AddSingleton<SuiteProjects>();
        builder.Services.AddSingleton<SuiteTime>();
        builder.Services.AddSingleton<SuiteInvoicedTime>();
        builder.Services.AddSingleton<SuiteAbsences>();
        builder.Services.ConfigureHttpClientDefaults(client => client.AddHttpMessageHandler(() => new OutboundGate(suite)));
        builder.Services.AddHttpClient(SuiteBarClient.HttpClientName, client => client.Timeout = SuiteBarClient.Timeout);
        builder.Services.AddHttpClient(SuiteDirectory.HttpClientName, client => client.Timeout = SuiteCalls.Timeout);
        builder.Services.AddHttpClient(SuiteProjects.HttpClientName, client => client.Timeout = SuiteCalls.Timeout);
        builder.Services.AddHttpClient(SuiteInvoicedTime.HttpClientName, client => client.Timeout = SuiteCalls.Timeout);
        builder.Services.AddHttpClient(SuiteAbsences.HttpClientName, client => client.Timeout = SuiteCalls.Timeout);
        builder.Services.AddSingleton<Text>();

        var dataProtection = builder.Services.AddDataProtection().SetApplicationName("jsp-timesheet");
        if (config["DataProtection:KeysPath"] is { Length: > 0 } keysPath)
        {
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
        }

        var authentication = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
        {
            options.Cookie.Name = "ts.auth";
            options.Cookie.HttpOnly = true;
            // With single sign-on the browser comes back from the provider in a cross-site navigation, which does not carry
            // SameSite=Strict cookies. Lax still keeps the cookie out of cross-site posts.
            options.Cookie.SameSite = suite.Enabled ? SameSiteMode.Lax : SameSiteMode.Strict;
            options.Cookie.SecurePolicy = secureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
            options.ExpireTimeSpan = TimeSpan.FromMinutes(config.GetValue("Security:SessionMinutes", 480));
            options.SlidingExpiration = true;
            options.LoginPath = "/login";
            options.LogoutPath = "/logout";
            options.Events.OnValidatePrincipal = async context =>
            {
                var accounts = context.HttpContext.RequestServices.GetRequiredService<AccountService>();
                BackchannelLogout.NameSession(context.Principal, context.Properties);
                if (context.Principal is null || await accounts.ValidateAsync(context.Principal, context.HttpContext.RequestAborted) is null)
                {
                    context.HttpContext.RequestServices.GetRequiredService<SuiteTokenStore>().Remove(context.Principal);
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });
        if (suite.Enabled)
        {
            authentication.AddSingleSignOn(suite, secureCookies);
        }
        builder.Services.AddAuthorization();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddScoped<AuthenticationStateProvider, RevalidatingAuthStateProvider>();

        var signInLimit = config.GetValue("Security:SignInAttemptsPerMinute", 10);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                HttpMethods.IsPost(context.Request.Method)
                && (context.Request.Path.StartsWithSegments("/login") || context.Request.Path.StartsWithSegments("/setup"))
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = signInLimit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
                    : RateLimitPartition.GetNoLimiter("none"));
        });
        builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database");
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            foreach (var proxy in (config["Security:TrustedProxies"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (System.Net.IPAddress.TryParse(proxy, out var address))
                {
                    options.KnownProxies.Add(address);
                }
            }
            foreach (var range in trustedNetworks)
            {
                options.KnownIPNetworks.Add(range);
            }
        });

        var app = builder.Build();
        if (suite.Isolated)
        {
            StartupLog.Isolated(app.Logger, suite.Ignored.Count > 0 ? string.Join(", ", suite.Ignored) : "none");
        }
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<TimesheetDbContext>>().CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
            if (db.Database.IsSqlite())
            {
                // Write-ahead logging lets pages read while an entry is being saved.
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
            }
        }

        if (config.GetValue("Seed:SampleData", false))
        {
            await SampleData.AddAsync(app.Services, Text.Normalize(config["App:DefaultLanguage"] ?? "fi"));
        }

        if (suite.Isolated)
        {
            // Writes the code for the setup page to the log when no administrator can sign in with a password.
            await app.Services.GetRequiredService<AccountService>().SetupStateAsync(isolated: true);
        }

        app.UseForwardedHeaders();
        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/error", createScopeForErrors: true);
        }
        app.UseMiddleware<SecurityHeaders>();
        // Friendly pages for errors of page loads. Re-executing a form post would run the antiforgery check again and turn
        // "429 Too Many Requests" into "400 Bad Request", so other methods keep the plain status.
        app.UseStatusCodePagesWithReExecute("/status/{0}", createScopeForStatusCodePages: true);
        app.Use((context, next) =>
        {
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)
                && context.Features.Get<IStatusCodePagesFeature>() is { } statusCodePages)
            {
                statusCodePages.Enabled = false;
            }
            return next(context);
        });
        app.UseLocalLoginGuard(suite);
        app.UseAuthentication();

        // After authentication, so that the signed-in person's own language is known.
        var defaultLanguage = Text.Normalize(config["App:DefaultLanguage"] ?? "fi");
        app.UseRequestLocalization(options =>
        {
            var cultures = Text.Languages.Select(Text.Culture).ToList();
            options.DefaultRequestCulture = new RequestCulture(Text.Culture(defaultLanguage));
            options.SupportedCultures = cultures;
            options.SupportedUICultures = cultures;
            options.RequestCultureProviders = [new LanguageProvider()];
        });
        app.UseRateLimiter();
        app.UseAuthorization();
        app.UseAntiforgery();

        app.MapStaticAssets();
        app.MapHealthChecks("/health");
        Endpoints.Map(app);
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        return app;
    }
}

internal static partial class StartupLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Isolated mode: no outbound connections. Ignored settings: {Names}")]
    public static partial void Isolated(ILogger logger, string names);
}
