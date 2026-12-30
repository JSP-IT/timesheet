using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Timesheet.Domain;
using Timesheet.Suite;
using Timesheet.Work;
using static Timesheet.Tests.TestApp;

namespace Timesheet.Tests;

/// <summary>An organisation with a bit of everything, for the example data and for moving to another installation.</summary>
internal static class Organisation
{
    public static async Task FillAsync(TestApp app)
    {
        await using (var db = await app.DbAsync())
        {
            // Gaps in the numbers, so that people have other numbers in the new installation.
            var gone = new User { Name = "Gone", Email = "gone@example.com" };
            db.Users.Add(gone);
            await db.SaveChangesAsync();
            db.Users.Remove(gone);
            await db.SaveChangesAsync();
        }
        var ada = await app.PersonAsync("Ada", UserRole.Admin);
        var eero = await app.PersonAsync("Eero", zone: "Europe/London");
        var sanna = await app.PersonAsync("Sanna", UserRole.Supervisor);
        await app.Admin.SaveUserAsync(ada, null, new() { Name = "Leaver", Email = "leaver@example.com", Password = "a long enough password", IsActive = false, Locale = "en" });
        await app.Admin.SaveSettingsAsync(ada, "Acme Oy", "Europe/Stockholm");
        await app.Admin.SaveTeamAsync(ada, null, new() { Name = "North", MemberIds = [eero.UserId], LeadIds = [sanna.UserId] });
        await app.Admin.SaveProjectAsync(ada, null, new()
        {
            Name = "Website",
            Code = "WEB",
            CustomerName = "Northwind",
            BillableByDefault = true,
            CustomerSource = new("Northwind", "1234567-8", "contract-reminder", "Contracts", "https://contracts.old.example/partners/3", "partner:3"),
            Source = new("project:5", "Website renewal", "P-2027-005", true, "https://projects.old.example/projects/5", null),
        });
        await app.Admin.SaveProjectAsync(ada, null, new() { Name = "Old", IsActive = false });
        var project = (await app.Admin.ProjectsAsync(openOnly: true)).Single().Id;
        var week = Week.AddWeeks(-1);
        await app.Entries.CreateAsync(eero, At("08:00", "11:00", Today.AddDays(-7)) with { ProjectId = project, IsBillable = true, Description = "user:1 members:2 \"ä\"" });
        await app.Entries.CreateAsync(eero, For(60, Today.AddDays(-6)));
        await app.Entries.CreateAsync(eero, For(45, Today.AddDays(-14)));
        await app.Weeks.SubmitAsync(eero, week, 0);
        await app.Weeks.ReturnAsync(sanna, eero.UserId, week, 1, "Friday is missing.");
        await app.Weeks.SubmitAsync(eero, week, 2);
        await app.Weeks.ApproveAsync(sanna, eero.UserId, week, 3);
        await app.Weeks.SubmitAsync(eero, Week.AddWeeks(-2), 0);
        await app.Entries.StartTimerAsync(eero, project, "Phone", false);
    }

    public static async Task<JsonObject> ExportAsync(TestApp app)
    {
        await using var db = await app.DbAsync();
        return JsonSerializer.SerializeToNode(await SuiteExportData.ExportAsync(db, app.Clocks.UtcNow, default), SuiteExportData.Json)!.AsObject();
    }

    public static async Task<ImportOutcome> ImportAsync(TestApp app, JsonObject document)
    {
        var users = document["users"].Deserialize<List<ExportUser>>(SuiteExportData.Json)!;
        var data = document["data"].Deserialize<ExportData>(SuiteExportData.Json)!;
        SuiteExportData.RequireRows(users, data);
        SuiteExportData.Validate(users, data);
        await using var db = await app.DbAsync();
        return await SuiteExportData.ImportAsync(db, users, data, "export-1", app.Clocks.UtcNow, default);
    }

    public static async Task AddDemoAsync(TestApp app, string language = "fi")
    {
        await using var db = await app.DbAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        await DemoData.RemoveAsync(db, default);
        await DemoData.AddAsync(db, app.Clocks.In(TimeZoneInfo.FindSystemTimeZoneById("Europe/Helsinki")), language, default);
        await tx.CommitAsync();
    }
}

public sealed class DemoDataTests : IAsyncLifetime
{
    private TestApp app = null!;

    public async ValueTask InitializeAsync() => app = await CreateAsync();

    public ValueTask DisposeAsync() => app.DisposeAsync();

    [Fact]
    public async Task The_set_is_replaced_and_removed_and_the_organisations_own_data_stays()
    {
        await Organisation.FillAsync(app);
        var before = (await Organisation.ExportAsync(app)).ToJsonString();
        await Organisation.AddDemoAsync(app);
        int count;
        await using (var db = await app.DbAsync())
        {
            count = await DemoData.CountAsync(db, default);
            var ada = Actor.For(await db.Users.SingleAsync(u => u.Name == "Ada"));
            Assert.Equal(2, (await app.Weeks.PendingAsync(ada)).Count(w => w.Name is "Oskari Heikkinen" or "Kerttu Laakso"));
            // A real supervisor has them to approve too.
            var sanna = Actor.For(await db.Users.SingleAsync(u => u.Name == "Sanna"));
            Assert.Equal(2, (await app.Weeks.PendingAsync(sanna)).Count(w => w.Name is "Oskari Heikkinen" or "Kerttu Laakso"));
            // An example person cannot be changed into one who signs in.
            var person = await db.Users.FirstAsync(u => u.IsDemo);
            Assert.EndsWith("@demo.invalid", person.Email, StringComparison.Ordinal);
            await RefusedAsync("demo_user", () => app.Admin.SaveUserAsync(ada, person.Id, new() { Name = "X", Email = person.Email, Password = "a long enough password" }));
            Assert.Equal(SsoLinkOutcomeDemo, (await app.Accounts.LinkSingleSignOnAsync("s", person.Email, true, "X", UserRole.Admin, "fi", signIn: true)).Outcome.ToString());
            // Real time does not go to an example project, but a real project may get the example customer.
            var project = await db.Projects.FirstAsync(p => p.IsDemo);
            Assert.DoesNotContain(await app.Admin.ProjectsAsync(openOnly: true), p => p.IsDemo);
            await RefusedAsync("project", () => app.Entries.CreateAsync(ada, For(60) with { ProjectId = project.Id }));
            await app.Admin.SaveProjectAsync(ada, null, new() { Name = "Real", CustomerName = "Asunto Oy Koivurinne" });
        }
        await Organisation.AddDemoAsync(app, "en");
        await using (var db = await app.DbAsync())
        {
            Assert.Equal(count, await DemoData.CountAsync(db, default));
            Assert.Equal("Installations", (await db.Teams.SingleAsync(t => t.IsDemo)).Name);
            Assert.Null((await db.Projects.SingleAsync(p => p.Name == "Real")).CustomerId);
            await db.Projects.Where(p => p.Name == "Real").ExecuteDeleteAsync();
            await DemoData.RemoveAsync(db, default);
            Assert.Equal(0, await DemoData.CountAsync(db, default));
        }
        var after = await Organisation.ExportAsync(app);
        var audit = after["data"]!["audit"]!.AsArray();
        audit.RemoveAt(audit.Count - 1);
        Assert.Equal(before, after.ToJsonString());
    }

    private const string SsoLinkOutcomeDemo = "DemoUser";

    [Fact]
    public async Task The_set_fits_every_day_of_the_week_and_a_name_that_is_already_taken()
    {
        await app.TeamAsync("Asennus", null);
        for (var day = 0; day < 7; day++)
        {
            app.Time.Now = StartTime.AddDays(day).Date.AddMinutes(1).AddHours(-2);
            await Organisation.AddDemoAsync(app);
            await using var db = await app.DbAsync();
            Assert.Equal("Asennus 2", (await db.Teams.SingleAsync(t => t.IsDemo)).Name);
            Assert.All(await db.WeekEvents.ToListAsync(), e => Assert.True(e.Utc <= app.Time.Now.UtcDateTime));
            // The totals of the steps are those of the entries.
            foreach (var sheet in await db.WeekSheets.Include(s => s.Events).ToListAsync())
            {
                var entries = await db.TimeEntries.Where(e => e.UserId == sheet.UserId && e.WorkDate >= sheet.Monday && e.WorkDate <= sheet.Monday.AddDays(6)).ToListAsync();
                Assert.All(sheet.Events, e => Assert.Equal((entries.Sum(x => x.Minutes), entries.Where(x => x.IsBillable).Sum(x => x.Minutes)), (e.Minutes, e.BillableMinutes)));
            }
        }
    }
}

public sealed partial class SuiteExportTests : IAsyncLifetime
{
    private TestApp old = null!;
    private TestApp fresh = null!;

    public async ValueTask InitializeAsync()
    {
        (old, fresh) = (await CreateAsync(), await CreateAsync());
        await Organisation.FillAsync(old);
    }

    public async ValueTask DisposeAsync()
    {
        await old.DisposeAsync();
        await fresh.DisposeAsync();
    }

    [Fact]
    public async Task A_round_trip_gives_the_same_document_and_leaves_the_example_data_and_secrets_out()
    {
        var plain = (await Organisation.ExportAsync(old)).ToJsonString();
        await Organisation.AddDemoAsync(old);
        var document = await Organisation.ExportAsync(old);
        Assert.Equal(plain, document.ToJsonString());
        await using (var source = await old.DbAsync())
        {
            var hash = (await source.Users.SingleAsync(u => u.Name == "Leaver")).PasswordHash;
            Assert.True(hash.Length > 20 && !plain.Contains(JsonSerializer.Serialize(hash, SuiteExportData.Json), StringComparison.Ordinal));
        }
        Assert.DoesNotContain("demo.invalid", plain, StringComparison.Ordinal);

        // The person who imports is there already, with the address in another case in the document.
        await fresh.PersonAsync("Somebody");
        await fresh.PersonAsync("Eero", zone: "Europe/London");
        await Organisation.AddDemoAsync(fresh);
        document["users"]!.AsArray().Single(u => (string?)u!["name"] == "Eero")!["email"] = "EERO@Example.com";
        var outcome = await Organisation.ImportAsync(fresh, document);
        Assert.Equal((0, 1, 3), (outcome.Blocking.Count, outcome.UsersMatched, outcome.UsersCreated));

        var again = await Organisation.ExportAsync(fresh);
        // People have new numbers here, so the refs are compared by address.
        Assert.Equal(ByAddress(JsonNode.Parse(plain)!.AsObject()), ByAddress(again));
        await using var db = await fresh.DbAsync();
        Assert.Equal(0, await DemoData.CountAsync(db, default));
        Assert.Equal("export-1", (await db.Settings.SingleAsync()).LastImportId);
        Assert.All(await db.Users.Where(u => u.Name != "Eero" && u.Name != "Somebody").ToListAsync(), u => Assert.Equal((UserRole.Employee, false, (string?)null), (u.Role, u.HasPassword, u.OidcSubject)));

        // New records work after the import: the numbers continue after the imported ones.
        var ada = Actor.For(await db.Users.SingleAsync(u => u.Name == "Ada")) with { Role = UserRole.Admin };
        await fresh.Admin.SaveTeamAsync(ada, null, new() { Name = "South" });
        await fresh.Admin.SaveProjectAsync(ada, null, new() { Name = "New", CustomerName = "New customer" });
        await fresh.Entries.CreateAsync(ada, For(30));
        await fresh.Weeks.SubmitAsync(ada, Week, 0);
        // The imported approval still locks the week.
        var eero = Actor.For(await db.Users.SingleAsync(u => u.Name == "Eero"));
        await RefusedAsync("week_locked", () => fresh.Entries.CreateAsync(eero, For(30, Today.AddDays(-7))));
        await fresh.Entries.DeleteAsync(eero, (await fresh.Entries.RunningAsync(eero))!.Id, 1);
    }

    /// <summary>The document without what is this installation's own, and with each person's address in place of the ref.</summary>
    private static string ByAddress(JsonObject document)
    {
        var users = document["users"]!.AsArray().ToDictionary(u => (string)u!["ref"]!, u => (string)u!["email"]!);
        var people = users.Values.Where(e => e != "somebody@example.com").Order(StringComparer.Ordinal);
        var text = string.Join('\n', people) + document["data"]!.ToJsonString() + document["counts"]!.ToJsonString();
        return Ref().Replace(text, m => users[m.Value]);
    }

    [GeneratedRegex(@"(?<=["":,])u\d+\b")]
    private static partial Regex Ref();

    [Fact]
    public async Task An_app_with_records_of_its_own_refuses_the_import()
    {
        await fresh.ProjectAsync("Mine");
        var outcome = await Organisation.ImportAsync(fresh, await Organisation.ExportAsync(old));
        Assert.Equal([("customers", 1), ("projects", 1)], outcome.Blocking.Select(b => (b.Key, b.Value)));
        await using var db = await fresh.DbAsync();
        Assert.Equal((0, 1), (await db.Users.CountAsync(), await db.Projects.CountAsync()));
    }

    [Fact]
    public async Task A_document_that_is_not_valid_is_refused_before_anything_is_written()
    {
        var valid = await Organisation.ExportAsync(old);
        (string Path, string Value, string Problem)[] broken =
        [
            ("data.entries.0.user", "\"u999\"", "unknown"),
            ("data.entries.0.projectId", "999", "unknown"),
            ("data.entries.0.minutes", "179", "do not fit"),
            ("data.entries.0.date", "\"2027-02-04\"", "date is not"),
            ("data.entries.0.timeZone", "\"Mars/Olympus\"", "timeZone"),
            ("data.entries.0.start", "\"2027-02-03T08:00:00\"", "do not fit"),
            ("data.entries.1.id", "1", "every id"),
            ("data.entries.1.minutes", "1441", "minutes must be"),
            ("data.entries.3.start", "\"2027-02-03T09:00:00Z\"", "date is not"),
            ("data.entries.0", "null", "null"),
            ("data.projects.0.customerId", "77", "customerId"),
            ("data.projects.1.code", "\"WEB\"", "same code"),
            ("data.customers.0.sourceUrl", "\"javascript:alert(1)\"", "sourceUrl"),
            ("data.customers.0.sourceId", "\"partner 3\"", "sourceId"),
            ("data.customers.0.sourceApp", "null", "sourceId"),
            ("data.projects.0.sourceId", "null", "sourceId"),
            ("data.projects.0.sourceApp", "null", "sourceApp"),
            ("data.projects.0.sourceUrl", "\"javascript:alert(1)\"", "sourceUrl"),
            ("data.projects.1", """{"id": 2, "uid": "9b0c1b1e-3d55-4a57-9a35-2f6a6a4f1f10", "name": "Twin", "code": null, "customerId": null, "billableByDefault": false, "active": true, "sourceApp": "project-management", "sourceId": "project:5"}""", "same project"),
            ("data.teams.0.members.0.user", "\"nobody\"", "member"),
            ("data.weeks.0.status", "\"open\"", "status"),
            ("data.weeks.0.status", "\"lost\"", "status"),
            ("data.weeks.0.monday", "\"2027-02-02\"", "monday"),
            ("data.weeks.0.steps.0.actor", "\"nobody\"", "step"),
            ("data.settings.timeZone", "\"Nowhere\"", "settings"),
            ("data.settings.organizationName", "null", "organizationName"),
            ("data.audit.0.action", "\"<b>\"", "audit"),
            ("users.0.email", "\"not an address\"", "email"),
            ("users.1.ref", "\"u2\"", "ref"),
        ];
        foreach (var (path, value, problem) in broken)
        {
            var document = valid.DeepClone().AsObject();
            JsonNode at = document;
            var keys = path.Split('.');
            foreach (var key in keys[..^1])
            {
                at = int.TryParse(key, out var index) ? at[index]! : at[key]!;
            }
            if (int.TryParse(keys[^1], out var last))
            {
                at[last] = JsonNode.Parse(value);
            }
            else
            {
                at[keys[^1]] = JsonNode.Parse(value);
            }
            var refused = await Record.ExceptionAsync(() => Organisation.ImportAsync(fresh, document));
            Assert.True(refused is InvalidDocumentException or JsonException && refused.Message.Contains(problem, StringComparison.OrdinalIgnoreCase), $"{path} = {value}: {refused?.Message ?? "accepted"}");
        }
        await using var db = await fresh.DbAsync();
        Assert.False(await db.Users.AnyAsync());
    }

    [Fact]
    public async Task A_document_from_before_the_links_is_still_imported()
    {
        var document = await Organisation.ExportAsync(old);
        foreach (var (list, fields) in new[] { ("customers", new[] { "sourceId", "sourceTitle" }), ("projects", ["sourceApp", "sourceId", "sourceTitle", "sourceUrl"]) })
        {
            foreach (var row in document["data"]![list]!.AsArray())
            {
                Assert.All(fields, f => Assert.True(row!.AsObject().Remove(f)));
            }
        }
        Assert.Empty((await Organisation.ImportAsync(fresh, document)).Blocking);
        await using var db = await fresh.DbAsync();
        var customer = await db.Customers.SingleAsync();
        Assert.Equal(("contract-reminder", "https://contracts.old.example/partners/3", null), (customer.SourceApp, customer.SourceUrl, customer.SourceId));
        Assert.All(await db.Projects.ToListAsync(), p => Assert.Null(p.SourceApp));
    }

    [Fact]
    public async Task Overlapping_entries_and_a_timer_in_a_submitted_week_are_refused()
    {
        var document = await Organisation.ExportAsync(old);
        var entries = document["data"]!["entries"]!.AsArray();
        var twin = entries[0]!.DeepClone();
        (twin["id"], twin["uid"]) = (99, Guid.NewGuid());
        entries.Add(twin);
        Assert.Contains("overlaps", (await Assert.ThrowsAsync<InvalidDocumentException>(() => Organisation.ImportAsync(fresh, document))).Message, StringComparison.Ordinal);

        (twin["start"], twin["end"], twin["minutes"]) = ("2027-02-03T16:00:00Z", null, 0);
        entries.RemoveAt(entries.IndexOf(entries.Single(e => e!["start"] is not null && e["end"] is null && (int)e["id"]! != 99)));
        Assert.Contains("a timer runs", (await Assert.ThrowsAsync<InvalidDocumentException>(() => Organisation.ImportAsync(fresh, document))).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://a.example/x/1", "https://long.example/1")]
    [InlineData("https://a.example/y", "https://b.example/y")]
    [InlineData("https://other.example/x", "https://other.example/x")]
    [InlineData(null, null)]
    public void The_longest_beginning_of_an_address_is_rewritten(string? url, string? expected) =>
        Assert.Equal(expected, SuiteData.Rewrite(url, [("https://a.example/x", "https://long.example"), ("https://a.example", "https://b.example")]));
}

public sealed class SuiteDataEndpointTests
{
    private static async Task<HttpResponseMessage> SendAsync(WebApp app, HttpMethod method, string url, string? token, JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(url, UriKind.Relative));
        request.Headers.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        request.Content = body is null ? null : new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await app.Client().SendAsync(request);
    }

    [Fact]
    public async Task The_suites_administrator_moves_the_data_to_an_empty_installation()
    {
        using var provider = new FakeOidcProvider();
        await using var app = await WebApp.StartAsync(provider, FakeOidcProvider.Settings(localLogin: false));
        string Token(string role) => provider.Sign(FakeOidcProvider.Person("sub-" + role, role + "@example.com", role));
        foreach (var (method, url) in new[] { ("POST", SuiteData.DemoPath), ("DELETE", SuiteData.DemoPath), ("GET", SuiteData.ExportPath), ("GET", SuiteData.ImportPath), ("POST", SuiteData.ImportPath) })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(app, new(method), url, null)).StatusCode);
            var refused = await SendAsync(app, new(method), url, Token("supervisor"));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            await SingleSignOnTests.ProblemAsync(refused, "forbidden");
        }

        async Task<JsonNode> JsonAsync(HttpMethod method, string url, string role = "admin", JsonNode? body = null, int status = 200)
        {
            var response = await SendAsync(app, method, url, Token(role), body);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True((int)response.StatusCode == status, $"{method} {url}: {(int)response.StatusCode} {text}");
            Assert.True(response.Headers.CacheControl!.NoStore);
            return JsonNode.Parse(text)!;
        }

        Assert.Equal("""{"present":false,"items":0}""", (await JsonAsync(HttpMethod.Get, SuiteData.DemoPath, "employee"))["demo"]!.ToJsonString());
        Assert.True((int)(await JsonAsync(HttpMethod.Post, SuiteData.DemoPath + "?tz=Europe/Helsinki"))["demo"]!["items"]! > 20);
        await JsonAsync(HttpMethod.Post, SuiteData.DemoPath + "?tz=Nowhere", status: 400);
        var status = await JsonAsync(HttpMethod.Get, SuiteData.ImportPath);
        Assert.Equal("""{"contract":1,"app":"timesheet","empty":true,"blocking":{},"demo":true,"accepts":[{"format":"timesheet-suite-export","formatVersions":[1]}],"importedFrom":null}""", status.ToJsonString());

        await using var old = await TestApp.CreateAsync();
        await Organisation.FillAsync(old);
        var body = new JsonObject
        {
            ["contract"] = 1,
            ["exportId"] = "3f0c6b9e",
            ["document"] = await Organisation.ExportAsync(old),
            ["urlRewrites"] = new JsonArray(new JsonObject { ["from"] = "https://contracts.old.example", ["to"] = "https://contracts.new.example" },
                new JsonObject { ["from"] = "https://projects.old.example", ["to"] = "https://projects.new.example" }),
        };
        body["document"]!["formatVersion"] = 2;
        Assert.Equal("unsupported_format", (string?)(await JsonAsync(HttpMethod.Post, SuiteData.ImportPath, body: body, status: 400))["error"]);
        body["document"]!["formatVersion"] = 1;
        body["contract"] = 2;
        Assert.Equal("invalid_document", (string?)(await JsonAsync(HttpMethod.Post, SuiteData.ImportPath, body: body, status: 400))["error"]);
        body["contract"] = 1;
        body["document"]!["data"]!["entries"]![0]!["user"] = "nobody";
        var invalid = await JsonAsync(HttpMethod.Post, SuiteData.ImportPath, body: body, status: 400);
        Assert.Contains("unknown", (string?)invalid["detail"], StringComparison.Ordinal);
        Assert.True((int)(await JsonAsync(HttpMethod.Get, SuiteData.DemoPath))["demo"]!["items"]! > 20);

        body["document"] = await Organisation.ExportAsync(old);
        var imported = await JsonAsync(HttpMethod.Post, SuiteData.ImportPath, body: body);
        Assert.Equal("""{"teams":1,"customers":1,"projects":2,"entries":4,"weeks":2}""", imported["imported"]!.ToJsonString());
        Assert.Equal("""{"matched":0,"created":4}""", imported["users"]!.ToJsonString());
        status = await JsonAsync(HttpMethod.Get, SuiteData.ImportPath);
        Assert.Equal((false, false, "3f0c6b9e"), ((bool)status["empty"]!, (bool)status["demo"]!, (string?)status["importedFrom"]));
        Assert.Equal(4, (int)(await JsonAsync(HttpMethod.Post, SuiteData.ImportPath, body: body, status: 409))["blocking"]!["entries"]!);

        var export = await JsonAsync(HttpMethod.Get, SuiteData.ExportPath);
        Assert.Equal("https://contracts.new.example/partners/3", (string?)export["data"]!["customers"]![0]!["sourceUrl"]);
        var website = export["data"]!["projects"]![0]!;
        Assert.Equal(("project-management", "project:5", "Website renewal", "https://projects.new.example/projects/5"),
            ((string?)website["sourceApp"], (string?)website["sourceId"], (string?)website["sourceTitle"], (string?)website["sourceUrl"]));
        await using var db = await app.DbAsync();
        Assert.Equal(["suite.demo_added", "suite.imported", "suite.exported"], await db.AuditEntries.Where(a => a.Action.StartsWith("suite.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync());
        // The sign-ins here come after the imported trail and are kept.
        Assert.Equal(3, await db.AuditEntries.CountAsync(a => a.Action == "user.sso"));
    }

    [Theory]
    [InlineData(60, HttpStatusCode.BadRequest, "invalid_document")]
    [InlineData(65, HttpStatusCode.RequestEntityTooLarge, "too_large")]
    public async Task An_import_may_be_larger_than_other_requests_but_not_without_limit(int megabytes, HttpStatusCode status, string error)
    {
        using var provider = new FakeOidcProvider();
        await using var app = await WebApp.StartAsync(provider, FakeOidcProvider.Settings(localLogin: false));
        // The in-memory server has no limits, so this needs the real one.
        app.UseKestrel(0);
        app.StartServer();
        // By default the client waits only a second for the server's permission and then sends the body anyway.
        using var client = new HttpClient(new SocketsHttpHandler { Expect100ContinueTimeout = TimeSpan.FromMinutes(1) });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(app.ClientOptions.BaseAddress, SuiteData.ImportPath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provider.Sign(FakeOidcProvider.Person("sub-admin", "admin@example.com", "admin")));
        request.Headers.ExpectContinue = true;
        var body = new byte[megabytes * 1024 * 1024];
        Array.Fill(body, (byte)' ');
        (body[^2], body[^1]) = ((byte)'{', (byte)'}');
        request.Content = new ByteArrayContent(body);
        var response = await client.SendAsync(request);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(error, (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]);
    }

    [Fact]
    public async Task Customers_are_looked_up_with_the_persons_own_token_and_untrusted_entries_left_out()
    {
        const string Answer = """
            {"contract": 1, "app": "contract-reminder", "name": "Contracts", "items": [
              {"id": "partner:3", "name": "Northwind Oy", "businessId": "1234567-8", "url": "https://contracts.example.com/partners/3"},
              {"id": "partner:4", "name": "", "url": "https://contracts.example.com/partners/4"},
              {"id": "partner:5", "name": "Bad link Oy", "businessId": 7, "url": "javascript:alert(1)"}, null]}
            """;
        using var provider = new FakeOidcProvider();
        using var directory = new FakeDashboard();
        var settings = FakeOidcProvider.Settings(localLogin: true);
        settings["SUITE_DIRECTORY_URL"] = "http://contracts.example.test";
        await using var app = await WebApp.StartAsync(provider, settings, services => services.AddHttpClient(SuiteDirectory.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new ForwardingHandler(directory)));
        var ada = await app.UserAsync("Ada", UserRole.Admin);
        var principal = Auth.AccountService.Principal(ada);
        var client = app.Services.GetRequiredService<SuiteDirectory>();
        Assert.Equal("directory.sign_in", (await client.SearchAsync(principal, "north", "en")).Problem);
        Assert.Empty(directory.Requests);

        var now = app.Time.GetUtcNow();
        var session = app.Services.GetRequiredService<SuiteTokenStore>().Add(ada.Id, new()
        {
            AccessToken = "token-of-ada",
            AccessTokenExpiresAt = now.AddMinutes(5),
            RefreshToken = provider.IssueRefreshToken(),
            RefreshTokenExpiresAt = now.AddMinutes(30),
        });
        ((System.Security.Claims.ClaimsIdentity)principal.Identity!).AddClaim(new(SuiteTokenStore.SessionClaim, session));
        directory.Answer(HttpStatusCode.OK, Answer);
        var found = await client.SearchAsync(principal, " north & co ", "fi");
        Assert.Null(found.Problem);
        Assert.Equal([new("Northwind Oy", "1234567-8", "contract-reminder", "Contracts", "https://contracts.example.com/partners/3", "partner:3"), new("Bad link Oy", "", "contract-reminder", "Contracts", null, "partner:5")], found.Apps.Single().Customers);
        var request = Assert.Single(directory.Requests);
        Assert.Equal(("http://contracts.example.test/api/suite/directory?q=north%20%26%20co&limit=20", "Bearer token-of-ada", "fi"), (request.Url.AbsoluteUri, request.Authorization, request.Language));

        foreach (var (status, answer, problem) in new[]
        {
            (HttpStatusCode.Unauthorized, "", "directory.sign_in"), (HttpStatusCode.Forbidden, "", "directory.no_access"), (HttpStatusCode.NotFound, "", "directory.unavailable"),
            (HttpStatusCode.OK, "<html>", "directory.unavailable"), (HttpStatusCode.OK, """{"contract": 2}""", "directory.unavailable"),
        })
        {
            directory.Answer(status, answer);
            Assert.Equal(problem, (await client.SearchAsync(principal, "north", "en")).Problem);
        }
        directory.Down();
        Assert.Equal("directory.unavailable", (await client.SearchAsync(principal, "north", "en")).Problem);

        // The customer keeps where it came from; the search is on the page only with the setting.
        var admin = app.Services.GetRequiredService<AdminService>();
        await admin.SaveProjectAsync(Actor.For(ada), null, new() { Name = "Website", CustomerName = "Northwind Oy", CustomerSource = found.Apps[0].Customers[0] });
        await admin.SaveProjectAsync(Actor.For(ada), null, new() { Name = "Other", CustomerName = "Typed Oy", CustomerSource = found.Apps[0].Customers[0] });
        var page = await (await app.SignInAsync(ada)).GetStringAsync("/admin/projects");
        Assert.Contains("href=\"https://contracts.example.com/partners/3\">Contract Reminder</a>", page, StringComparison.Ordinal);
        Assert.Contains("p-find", page, StringComparison.Ordinal);
        await using var db = await app.DbAsync();
        Assert.Equal([("Northwind Oy", "1234567-8"), ("Typed Oy", null)], (await db.Customers.OrderBy(c => c.Name).ToListAsync()).Select(c => (c.Name, c.BusinessId)));
        await using var plain = await WebApp.StartAsync();
        Assert.DoesNotContain("p-find", await (await plain.SignInAsync(await plain.UserAsync("Ada", UserRole.Admin))).GetStringAsync("/admin/projects"), StringComparison.Ordinal);
    }
}
