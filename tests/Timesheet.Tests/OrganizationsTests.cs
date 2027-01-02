using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Timesheet.Hosting;
using Timesheet.Suite;

namespace Timesheet.Tests;

/// <summary>A process with several organizations that listens to a real port, as in use.</summary>
public sealed class OrganizationsProcess : IAsyncDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ts-orgs-").FullName;
    private readonly Dictionary<string, FakeOidcProvider> providers = [];
    private WebApplication app = null!;

    public Uri Address { get; private set; } = null!;

    public string Files => Path.Combine(root, "organizations");

    public string Data => Path.Combine(root, "data");

    public FakeOidcProvider Provider(string name) => providers[name];

    public static async Task<OrganizationsProcess> StartAsync(params (string Name, Dictionary<string, string> Settings)[] organizations)
    {
        var process = new OrganizationsProcess();
        Directory.CreateDirectory(process.Files);
        foreach (var (name, settings) in organizations)
        {
            process.Write(name, settings);
        }
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production", ApplicationName = "Timesheet" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [OrganizationSettings.FolderKey] = process.Files,
            [OrganizationSettings.DataKey] = process.Data,
            ["App:DefaultLanguage"] = "en",
            ["Logging:LogLevel:Default"] = "None",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "None",
            ["Security:SignInAttemptsPerMinute"] = "1000",
        });
        builder.Services.AddSingleton<Action<OrganizationSettings, IServiceCollection>>((settings, services) =>
        {
            if (settings.Values.ContainsKey("OIDC_ISSUER"))
            {
                var provider = process.providers[settings.Name] = new FakeOidcProvider();
                services.Configure<OpenIdConnectOptions>(SingleSignOn.Scheme, o => o.BackchannelHttpHandler = provider);
                services.Configure<JwtBearerOptions>(SingleSignOn.BearerScheme, o => o.BackchannelHttpHandler = provider);
            }
        });
        process.app = OrganizationsApp.Build(builder, process.Files);
        await process.app.StartAsync();
        process.Address = new Uri(process.app.Urls.Single());
        await process.ReadAsync();
        return process;
    }

    public void Write(string name, Dictionary<string, string> settings) => File.WriteAllText(Path.Combine(Files, name + ".json"), JsonSerializer.Serialize(settings));

    public void Remove(string name) => File.Delete(Path.Combine(Files, name + ".json"));

    /// <summary>What the process does by itself every few seconds.</summary>
    public Task ReadAsync() => app.Services.GetRequiredService<Organizations>().ReadAsync(TestContext.Current.CancellationToken);

    /// <summary>A browser whose requests all go to the process, whatever the host in the address is.</summary>
    public HttpClient Browser(string host, CookieContainer? cookies = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = cookies is not null,
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(Address.Host, Address.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        if (cookies is not null)
        {
            handler.CookieContainer = cookies;
        }
        return new HttpClient(handler) { BaseAddress = new Uri("http://" + host) };
    }

    /// <summary>The first administrator of an organization, signed in.</summary>
    public async Task<(HttpClient Client, string Cookies)> AdminAsync(string host, string name)
    {
        var jar = new CookieContainer();
        var client = Browser(host, jar);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "setup",
            ["__RequestVerificationToken"] = await WebApp.TokenAsync(client, "/setup"),
            ["Input.Name"] = name,
            ["Input.Email"] = name.ToLowerInvariant() + "@example.com",
            ["Input.Password"] = WebApp.Password,
        });
        var answer = await client.PostAsync(new Uri("/setup", UriKind.Relative), form);
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return (client, jar.GetCookieHeader(client.BaseAddress!));
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
        foreach (var provider in providers.Values)
        {
            provider.Dispose();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}

/// <summary>Several organizations in one process: nobody gets to another's data by any address, cookie or token.</summary>
public sealed class OrganizationsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string> At(string host, params (string Key, string Value)[] more) =>
        new(more.Select(m => KeyValuePair.Create(m.Key, m.Value))) { ["PUBLIC_URL"] = "http://" + host };

    private static Uri Page(string path) => new(path, UriKind.Relative);

    /// <summary>What a page that needs a sign-in answers in every organization, whether it has people or not.</summary>
    private const HttpStatusCode Runs = HttpStatusCode.Redirect;

    private static async Task<HttpStatusCode> StatusAsync(OrganizationsProcess process, string host, string path = "/account")
    {
        using var client = process.Browser(host);
        return (await client.GetAsync(Page(path), Ct)).StatusCode;
    }

    [Fact]
    public async Task EachHasPeopleAndRecordsOfItsOwn()
    {
        await using var process = await OrganizationsProcess.StartAsync(("acme", At("acme.test")), ("beta", At("beta.test")));
        var (anna, _) = await process.AdminAsync("acme.test", "Anna");
        // The first administrator of the other one can be made after this: its database is another.
        var (bill, _) = await process.AdminAsync("beta.test", "Bill");

        var acme = await anna.GetStringAsync(Page("/admin/users"), Ct);
        var beta = await bill.GetStringAsync(Page("/admin/users"), Ct);
        Assert.Contains("anna@example.com", acme, StringComparison.Ordinal);
        Assert.DoesNotContain("bill@example.com", acme, StringComparison.Ordinal);
        Assert.Contains("bill@example.com", beta, StringComparison.Ordinal);
        Assert.DoesNotContain("anna@example.com", beta, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(process.Data, "acme", "timesheet.db")));
        Assert.True(File.Exists(Path.Combine(process.Data, "beta", "timesheet.db")));

        // The password of one is nothing in the other.
        var stranger = process.Browser("beta.test", new CookieContainer());
        Assert.Equal(HttpStatusCode.OK, (await WebApp.SignInAsync(stranger, "anna@example.com", WebApp.Password)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await stranger.GetAsync(Page("/account"), Ct)).StatusCode);
    }

    [Fact]
    public async Task OnPostgresEachHasADatabaseOfItsOwn()
    {
        Assert.SkipUnless(TestApp.UsesPostgres, "Only with TS_TEST_POSTGRES.");
        var names = new[] { await TestApp.CreateDatabaseAsync(), await TestApp.CreateDatabaseAsync() };
        try
        {
            (string, string)[] On(string name) => [.. TestApp.Settings(name).Where(s => s.Key is "Database:Provider" or "ConnectionStrings:Default").Select(s => (s.Key, s.Value!))];
            await using var process = await OrganizationsProcess.StartAsync(
                ("acme", At("acme.test", On(names[0]))), ("beta", At("beta.test", On(names[1]))), ("copy", At("copy.test", On(names[0]))));
            var (anna, _) = await process.AdminAsync("acme.test", "Anna");
            var (bill, _) = await process.AdminAsync("beta.test", "Bill");
            Assert.DoesNotContain("bill@example.com", await anna.GetStringAsync(Page("/admin/users"), Ct), StringComparison.Ordinal);
            Assert.DoesNotContain("anna@example.com", await bill.GetStringAsync(Page("/admin/users"), Ct), StringComparison.Ordinal);
            // The third has been given the database of the first, by mistake or not.
            Assert.NotEqual(Runs, await StatusAsync(process, "copy.test"));
            // When one has stopped, nothing keeps its database open: it can be restored or dropped.
            process.Remove("copy");
            process.Remove("acme");
            await process.ReadAsync();
            Assert.Equal(0, await TestApp.ConnectionsAsync(names[0]));
        }
        finally
        {
            foreach (var name in names)
            {
                await TestApp.DropDatabaseAsync(name);
            }
        }
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/account")]
    [InlineData("/approvals")]
    [InlineData("/admin/users")]
    [InlineData("/admin/audit")]
    [InlineData("/admin/projects")]
    [InlineData("/people/1/personal-data.json")]
    [InlineData("/reports/1/2027-W06.csv")]
    public async Task ACookieOfOneIsNothingInAnother(string path)
    {
        await using var process = await OrganizationsProcess.StartAsync(("acme", At("acme.test")), ("beta", At("beta.test")));
        var (_, cookies) = await process.AdminAsync("acme.test", "Anna");
        await process.AdminAsync("beta.test", "Bill");

        // Both have the person number 1, so only the keys of the cookie tell them apart.
        using var own = process.Browser("acme.test");
        own.DefaultRequestHeaders.Add("Cookie", cookies);
        Assert.Equal(HttpStatusCode.OK, (await own.GetAsync(Page(path), Ct)).StatusCode);
        using var other = process.Browser("beta.test");
        other.DefaultRequestHeaders.Add("Cookie", cookies);
        var answer = await other.GetAsync(Page(path), Ct);
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Contains("/login", answer.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOpenPageOfOneCannotBeContinuedInAnother()
    {
        await using var process = await OrganizationsProcess.StartAsync(("acme", At("acme.test")), ("beta", At("beta.test")));
        using var acme = process.Browser("acme.test");
        using var beta = process.Browser("beta.test");
        var answer = await acme.PostAsync(Page("/_blazor/negotiate?negotiateVersion=1"), null, Ct);
        var token = (await answer.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("connectionToken").GetString();
        var poll = Page("/_blazor?id=" + Uri.EscapeDataString(token!));
        Assert.Equal(HttpStatusCode.NotFound, (await beta.GetAsync(poll, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await acme.GetAsync(poll, Ct)).StatusCode);
    }

    [Fact]
    public async Task ATokenIsGoodOnlyWithTheProviderOfItsOrganization()
    {
        // The same issuer, client and key id in both, so that nothing but the key itself is different.
        (string, string)[] sso = [.. FakeOidcProvider.Settings(localLogin: false).Where(s => s.Key != "PUBLIC_URL").Select(s => (s.Key, s.Value))];
        await using var process = await OrganizationsProcess.StartAsync(("acme", At("acme.test", sso)), ("beta", At("beta.test", sso)));
        var token = process.Provider("acme").Sign(FakeOidcProvider.Person("anna", "anna@example.com", "admin"));
        foreach (var (host, expected) in new[] { ("acme.test", HttpStatusCode.OK), ("beta.test", HttpStatusCode.Unauthorized) })
        {
            using var client = process.Browser(host);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            Assert.Equal(expected, (await client.GetAsync(Page("/api/suite/summary"), Ct)).StatusCode);
        }
    }

    [Fact]
    public async Task OnlyTheHostHeaderChooses()
    {
        await using var process = await OrganizationsProcess.StartAsync(("acme", At("acme.test", ("HOSTS", "acme-timesheet, 10.1.2.3"))), ("beta", At("beta.test")));
        foreach (var host in new[] { "acme.test", "ACME.test", "acme.test:8080", "acme-timesheet:8080", "10.1.2.3" })
        {
            Assert.Equal(Runs, await StatusAsync(process, host));
        }
        foreach (var host in new[] { "gamma.test", "www.acme.test", "acme", "127.0.0.1" })
        {
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(process, host));
        }
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(process, "127.0.0.1", "/health"));

        using var client = process.Browser("nobody.test");
        foreach (var header in new[] { "X-Forwarded-Host", "X-Original-Host", "Forwarded" })
        {
            client.DefaultRequestHeaders.Add(header, header == "Forwarded" ? "host=acme.test" : "acme.test");
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Page("/login"), Ct)).StatusCode);
    }

    [Theory]
    [InlineData("GET /login HTTP/1.1\r\nHost: acme.test\r\nHost: beta.test\r\nConnection: close\r\n\r\n", "400")]
    [InlineData("GET http://acme.test/login HTTP/1.1\r\nHost: beta.test\r\nConnection: close\r\n\r\n", "400")]
    [InlineData("GET /login HTTP/1.1\r\nHost: acme.test,beta.test\r\nConnection: close\r\n\r\n", "400")]
    [InlineData("GET /account HTTP/1.1\r\nHost: acme.test.\r\nConnection: close\r\n\r\n", "302")]
    [InlineData("GET /login HTTP/1.0\r\n\r\n", "404")]
    public async Task AnUnclearHostOpensNobody(string request, string expected)
    {
        await using var process = await OrganizationsProcess.StartAsync(("acme", At("acme.test")), ("beta", At("beta.test")));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(process.Address.Host, process.Address.Port, Ct);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), Ct);
        using var reader = new StreamReader(stream);
        Assert.Equal(expected, (await reader.ReadLineAsync(Ct))!.Split(' ')[1]);
    }

    [Fact]
    public async Task OneConnectionCanServeBoth()
    {
        // A reverse proxy keeps its connections open and sends the requests of everybody through them.
        await using var process = await OrganizationsProcess.StartAsync(("acme", At("acme.test")), ("beta", At("beta.test")));
        var (_, cookies) = await process.AdminAsync("acme.test", "Anna");
        var connections = 0;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            MaxConnectionsPerServer = 1,
            ConnectCallback = async (_, ct) =>
            {
                connections++;
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(process.Address.Host, process.Address.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        using var proxy = new HttpClient(handler) { BaseAddress = process.Address };
        for (var i = 0; i < 20; i++)
        {
            foreach (var (host, status) in new[] { ("acme.test", HttpStatusCode.OK), ("beta.test", HttpStatusCode.Redirect), ("nobody.test", HttpStatusCode.NotFound) })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/users");
                request.Headers.Host = host;
                request.Headers.Add("Cookie", cookies);
                using var answer = await proxy.SendAsync(request, Ct);
                Assert.Equal(status, answer.StatusCode);
                Assert.Equal(host == "acme.test", (await answer.Content.ReadAsStringAsync(Ct)).Contains("anna@example.com", StringComparison.Ordinal));
            }
        }
        Assert.Equal(1, connections);
    }

    [Fact]
    public async Task FilesStartChangeAndStopWhileTheOthersGoOn()
    {
        await using var process = await OrganizationsProcess.StartAsync(("acme", At("acme.test")));
        var (anna, _) = await process.AdminAsync("acme.test", "Anna");
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(process, "beta.test"));

        process.Write("beta", At("beta.test"));
        await process.ReadAsync();
        var (bill, _) = await process.AdminAsync("beta.test", "Bill");

        process.Write("beta", At("new-beta.test"));
        await process.ReadAsync();
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(process, "beta.test"));
        Assert.Equal(Runs, await StatusAsync(process, "new-beta.test"));

        process.Remove("beta");
        await process.ReadAsync();
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(process, "new-beta.test"));
        Assert.Equal(HttpStatusCode.OK, (await anna.GetAsync(Page("/account"), Ct)).StatusCode);

        // The data stayed, and so did the session of the one who was signed in.
        process.Write("beta", At("beta.test"));
        await process.ReadAsync();
        Assert.Equal(HttpStatusCode.OK, (await bill.GetAsync(Page("/account"), Ct)).StatusCode);
    }

    [Fact]
    public async Task DataThatIsReplacedWhileTheOrganizationIsStoppedIsTakenIntoUse()
    {
        await using var process = await OrganizationsProcess.StartAsync(("acme", At("acme.test")), ("beta", At("beta.test")));
        var (bill, _) = await process.AdminAsync("beta.test", "Bill");
        var data = Path.Combine(process.Data, "acme");
        process.Remove("acme");
        await process.ReadAsync();
        var backup = Directory.CreateDirectory(data + "-backup").FullName;
        foreach (var file in Directory.EnumerateFiles(data))
        {
            File.Copy(file, Path.Combine(backup, Path.GetFileName(file)));
        }
        process.Write("acme", At("acme.test"));
        await process.ReadAsync();
        await process.AdminAsync("acme.test", "Anna");

        // Back to the copy, in which nobody has an account yet.
        process.Remove("acme");
        await process.ReadAsync();
        Directory.Delete(data, recursive: true);
        Directory.Move(backup, data);
        process.Write("acme", At("acme.test"));
        await process.ReadAsync();
        var (anna, _) = await process.AdminAsync("acme.test", "Anna");
        Assert.Equal(HttpStatusCode.OK, (await anna.GetAsync(Page("/account"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bill.GetAsync(Page("/account"), Ct)).StatusCode);
    }

    [Fact]
    public async Task AFaultInOneDoesNotStopTheOthers()
    {
        await using var process = await OrganizationsProcess.StartAsync(
            ("acme", At("acme.test")),
            ("broken", At("broken.test", ("OIDC_ISSUER", "http://auth.test"))),
            ("thief", At("acme.test")),
            ("thief2", At("thief.test", ("HOSTS", "acme.test"))),
            ("typing", At("typing.test", ("AUTH_LOCAL_LOGINS", "false"))));
        File.WriteAllText(Path.Combine(process.Files, "nonsense.json"), "{");
        await process.ReadAsync();
        await process.AdminAsync("acme.test", "Anna");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await StatusAsync(process, "broken.test"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(process, "thief.test"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(process, "typing.test"));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(process, "127.0.0.1", "/health"));
    }

    [Fact]
    public async Task ARequestEndsBeforeItsOrganizationStops()
    {
        await using var process = await OrganizationsProcess.StartAsync(("acme", At("acme.test")));
        using var client = process.Browser("acme.test");
        // A page that stays open, as Blazor keeps them.
        var answer = await client.PostAsync(Page("/_blazor/negotiate?negotiateVersion=1"), null, Ct);
        var token = (await answer.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("connectionToken").GetString();
        var poll = Page("/_blazor?id=" + Uri.EscapeDataString(token!));
        await client.GetAsync(poll, Ct);
        var open = client.GetAsync(poll, Ct);
        await Task.Delay(200, Ct);
        Assert.False(open.IsCompleted);

        process.Remove("acme");
        await process.ReadAsync().WaitAsync(TimeSpan.FromSeconds(9), Ct);
        await open.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(process, "acme.test"));
    }

    [Fact]
    public async Task AnAddressIsNotFoundOnlyWhenNothingUsesTheDatabaseAnyMore()
    {
        await using var process = await OrganizationsProcess.StartAsync(("acme", At("acme.test")));
        // A form whose end has not come yet keeps the application from stopping.
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(process.Address.Host, process.Address.Port, Ct);
        var stream = tcp.GetStream();
        await stream.WriteAsync("POST /login HTTP/1.1\r\nHost: acme.test\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: 3\r\nConnection: close\r\n\r\na"u8.ToArray(), Ct);
        await Task.Delay(200, Ct);

        process.Remove("acme");
        var reading = process.ReadAsync();
        await Task.Delay(200, Ct);
        Assert.False(reading.IsCompleted);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await StatusAsync(process, "acme.test"));

        await stream.WriteAsync("=b"u8.ToArray(), Ct);
        await reading.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(process, "acme.test"));
    }
}

/// <summary>The file of one organization and the settings of the process.</summary>
public sealed class OrganizationSettingsTests
{
    private static OrganizationSettings Load(string json, params (string Key, string Value)[] process)
    {
        using var file = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return OrganizationSettings.Load("acme", file, Process(process));
    }

    private static IConfiguration Process(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Key, (string?)s.Value))).Build();

    private static string Refused(Action act) => Assert.Throws<InvalidOperationException>(act).Message;

    [Theory]
    [InlineData("OIDC_ISSUER")]
    [InlineData("OIDC_CLIENT_SECRET")]
    [InlineData("SUITE_URL")]
    [InlineData("SUITE_DIRECTORY_URL")]
    [InlineData("PUBLIC_URL")]
    [InlineData("AUTH_LOCAL_LOGIN")]
    public void SettingsOfAnOrganizationAreRefusedInTheProcess(string key) =>
        Assert.Contains(key, Refused(() => OrganizationSettings.CheckProcess(Process((key, "x")))), StringComparison.Ordinal);

    [Fact]
    public void AnOrganizationGetsOnlyWhatIsForEverybody()
    {
        var settings = Load("""{"PUBLIC_URL":"https://acme.test","App:DefaultLanguage":"en"}""",
            ("App:DefaultLanguage", "fi"), ("Security:SecureCookies", "true"), ("ConnectionStrings:Default", "Data Source=/data/timesheet.db"), ("DataProtection:KeysPath", "/data/keys"),
            ("SOME_SECRET", "x"), ("ORGANIZATIONS_DATA_PATH", "/data/orgs"));
        Assert.Equal("en", settings.Values["App:DefaultLanguage"]);
        Assert.Equal("true", settings.Values["Security:SecureCookies"]);
        Assert.Equal("Data Source=/data/orgs/acme/timesheet.db", settings.Values["ConnectionStrings:Default"]);
        Assert.Equal("/data/orgs/acme/keys", settings.Values["DataProtection:KeysPath"]);
        Assert.DoesNotContain("SOME_SECRET", settings.Values.Keys);
    }

    [Theory]
    [InlineData("""{}""", "PUBLIC_URL")]
    [InlineData("""{"PUBLIC_URL":"https://a.test","OIDC_ISUER":"https://auth.test"}""", "OIDC_ISUER")]
    [InlineData("""{"PUBLIC_URL":"https://a.test","DataProtection:KeysPath":"/data/beta/keys"}""", "DataProtection:KeysPath")]
    [InlineData("""{"PUBLIC_URL":"https://a.test","ConnectionStrings:Default":"Data Source=/data/beta/timesheet.db"}""", "ConnectionStrings:Default")]
    [InlineData("""{"PUBLIC_URL":"https://a.test","Database:Provider":"postgres"}""", "ConnectionStrings:Default")]
    [InlineData("""{"PUBLIC_URL":"https://a.test","HOSTS":"not a host"}""", "HOSTS")]
    public void AFileWithAMistakeIsRefused(string json, string reason) => Assert.Contains(reason, Refused(() => Load(json)), StringComparison.Ordinal);

    [Fact]
    public void IsolatedModeOfTheProcessConcernsEverybody()
    {
        Assert.Equal("true", Load("""{"PUBLIC_URL":"https://a.test"}""", ("ISOLATED_MODE", "true")).Values["ISOLATED_MODE"]);
        Assert.Contains("ISOLATED_MODE", Refused(() => Load("""{"PUBLIC_URL":"https://a.test","ISOLATED_MODE":"false"}""", ("ISOLATED_MODE", "true"))), StringComparison.Ordinal);
    }

    [Fact]
    public void TheSameDatabaseIsSeenWhateverTheUserIs()
    {
        static string Of(string connection) => Load($$"""{"PUBLIC_URL":"https://a.test","Database:Provider":"postgres","ConnectionStrings:Default":"{{connection}}"}""").Database;
        Assert.Equal(Of("Host=db;Database=acme;Username=a;Password=x"), Of("Server=DB;Port=5432;Database=acme;Username=b;Password=y"));
        Assert.NotEqual(Of("Host=db;Database=acme;Username=a"), Of("Host=db;Database=beta;Username=a"));
    }

    [Theory]
    [InlineData("/o/acme.json", "acme")]
    [InlineData("/o/acme-2.json", "acme-2")]
    [InlineData("/o/Acme.json", null)]
    [InlineData("/o/..json", null)]
    [InlineData("/o/.hidden.json", null)]
    [InlineData("/o/acme.json.bak", null)]
    [InlineData("/o/-a.json", null)]
    public void TheNameComesFromTheFile(string file, string? name) => Assert.Equal(name, OrganizationSettings.NameOf(file));
}
