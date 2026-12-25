using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Timesheet.Auth;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Suite;

namespace Timesheet.Tests;

/// <summary>The whole application on a database of its own, at the same moment as <see cref="TestApp"/>.</summary>
public sealed partial class WebApp : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Password = "correct horse battery";

    private static readonly Lazy<string> PasswordHash = new(() => AccountService.HashPassword(new User { Name = "", Email = "" }, Password));

    private string database = "";

    /// <summary>A fake single sign-on provider that answers the app's back-channel requests in memory.</summary>
    public FakeOidcProvider? Provider { get; init; }

    /// <summary>More settings, such as those of single sign-on.</summary>
    public Dictionary<string, string> Settings { get; init; } = [];

    /// <summary>Test services in place of real ones.</summary>
    public Action<IServiceCollection>? TestServices { get; init; }

    public ManualTime Time { get; } = new(TestApp.StartTime);

    public async ValueTask InitializeAsync() => database = await TestApp.CreateDatabaseAsync();

    public async Task<User> UserAsync(string name, UserRole role = UserRole.Employee)
    {
        await using var db = await DbAsync();
        var user = new User { Name = name, Email = name.ToLowerInvariant() + "@example.com", Role = role, Locale = "en" };
        // Hashing is slow on purpose, so the tests hash their one password once.
        user.PasswordHash = PasswordHash.Value;
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    public Task<TimesheetDbContext> DbAsync() => Services.GetRequiredService<IDbContextFactory<TimesheetDbContext>>().CreateDbContextAsync();

    public static async Task<WebApp> StartAsync(FakeOidcProvider? provider = null, Dictionary<string, string>? settings = null, Action<IServiceCollection>? services = null)
    {
        var app = new WebApp { Provider = provider, Settings = settings ?? [], TestServices = services };
        await app.InitializeAsync();
        return app;
    }

    public HttpClient Client() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    public async Task<HttpClient> SignInAsync(User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var client = Client();
        Assert.Equal(HttpStatusCode.Redirect, (await SignInAsync(client, user.Email, Password)).StatusCode);
        return client;
    }

    public static async Task<HttpResponseMessage> SignInAsync(HttpClient client, string email, string password)
    {
        ArgumentNullException.ThrowIfNull(client);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["__RequestVerificationToken"] = await TokenAsync(client, "/login"),
            ["Input.Email"] = email,
            ["Input.Password"] = password,
        });
        return await client.PostAsync("/login", form);
    }

    public static async Task<string> TokenAsync(HttpClient client, string url)
    {
        ArgumentNullException.ThrowIfNull(client);
        var token = Antiforgery().Match(await client.GetStringAsync(url)).Groups[1].Value;
        Assert.NotEmpty(token);
        return token;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        // A build that is not published serves its scripts and styles from the build output only when asked to.
        builder.UseStaticWebAssets();
        foreach (var (key, value) in TestApp.Settings(database))
        {
            builder.UseSetting(key, value);
        }
        builder.UseSetting("App:DefaultLanguage", "en");
        builder.UseSetting("Logging:LogLevel:Default", "Warning");
        builder.UseSetting("Security:SignInAttemptsPerMinute", "1000");
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(Time);
            if (Provider is { } provider)
            {
                services.Configure<OpenIdConnectOptions>(SingleSignOn.Scheme, o => o.BackchannelHttpHandler = provider);
                services.Configure<JwtBearerOptions>(SingleSignOn.BearerScheme, o => o.BackchannelHttpHandler = provider);
            }
            TestServices?.Invoke(services);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await TestApp.DropDatabaseAsync(database);
        GC.SuppressFinalize(this);
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex Antiforgery();
}
