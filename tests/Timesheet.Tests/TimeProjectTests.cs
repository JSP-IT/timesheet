using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Timesheet.Domain;
using Timesheet.Suite;
using Timesheet.Work;
using static Timesheet.Tests.TestApp;

namespace Timesheet.Tests;

/// <summary>Opening a project that another app has just made in Project Management.</summary>
public sealed class TimeProjectTests : IAsyncLifetime
{
    private const string Example = """
        {
          "project": { "app": "project-management", "id": "project:5", "code": "P-2027-005", "name": "Club room renovation", "url": "https://projects.example.test/projects/5" },
          "customer": { "app": "customer-management", "id": "customer:12", "name": "Asunto Oy Koivurinne", "businessId": "1234567-8", "url": "https://customers.example.test/customers/12" },
          "billable": true
        }
        """;

    private readonly FakeOidcProvider provider = new();
    private WebApp app = null!;
    private HttpClient client = null!;

    public async ValueTask InitializeAsync()
    {
        app = await WebApp.StartAsync(provider, FakeOidcProvider.Settings(localLogin: false));
        client = app.Client();
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await app.DisposeAsync();
        provider.Dispose();
    }

    private async Task<HttpResponseMessage> PostAsync(string body, string? role = "admin", string language = "en")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(SuiteTimeProjects.Path, UriKind.Relative)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = role is null ? null : new AuthenticationHeaderValue("Bearer", provider.Sign(FakeOidcProvider.Person("sub-" + role, role + "@example.com", role)));
        request.Headers.TryAddWithoutValidation("Accept-Language", language);
        return await client.SendAsync(request);
    }

    private static string Body(int project, string? code = null, object? customer = null, bool? billable = null) => JsonSerializer.Serialize(new
    {
        project = new { app = "project-management", id = $"project:{project}", code, name = $"Project {project}" },
        customer,
        billable,
    });

    private static object Customer(int id, string name, string? businessId = null, string app = "customer-management") => new { app, id = $"customer:{id}", name, businessId };

    /// <summary>The project that was opened, with its customer.</summary>
    private async Task<Project> OpenAsync(string body, HttpStatusCode expected = HttpStatusCode.Created)
    {
        var answer = await PostAsync(body);
        Assert.True(answer.StatusCode == expected, await answer.Content.ReadAsStringAsync());
        var id = (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("project").GetProperty("id").GetString()!;
        await using var db = await app.DbAsync();
        return await db.Projects.AsNoTracking().Include(p => p.Customer).SingleAsync(p => p.Id == SuiteIds.ProjectNumber(id));
    }

    private async Task<Customer> AddAsync(Customer customer)
    {
        await using var db = await app.DbAsync();
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        return customer;
    }

    private async Task<string> RecordsAsync()
    {
        await using var db = await app.DbAsync();
        return JsonSerializer.Serialize(new
        {
            Projects = await db.Projects.AsNoTracking().OrderBy(p => p.Id).ToListAsync(),
            Customers = await db.Customers.AsNoTracking().OrderBy(c => c.Id).ToListAsync(),
            Audit = await db.AuditEntries.AsNoTracking().Where(a => a.Action != "user.sso").CountAsync(),
        });
    }

    [Fact]
    public async Task The_project_is_opened_once_and_given_again_after_that()
    {
        var answer = await PostAsync(Example);
        Assert.Equal(HttpStatusCode.Created, answer.StatusCode);
        Assert.True(answer.Headers.CacheControl!.NoStore);
        const string Expected = """{"contract":1,"app":"timesheet","name":"Timesheet","project":{"id":"timesheet-project:1","title":"Club room renovation","url":"http://timesheet.example.test/admin/projects?edit=1"}}""";
        Assert.Equal(Expected, (await answer.Content.ReadFromJsonAsync<JsonNode>())!.ToJsonString());

        var project = await OpenAsync(Example, HttpStatusCode.OK);
        Assert.Equal(("Club room renovation", "P-2027-005", true, true, "project-management", "project:5", "Club room renovation"),
            (project.Name, project.Code, project.BillableByDefault, project.IsActive, project.SourceApp, project.SourceId, project.SourceTitle));
        Assert.Equal(("Asunto Oy Koivurinne", "1234567-8", "customer-management", "Customer Management", "customer:12", "Asunto Oy Koivurinne"),
            (project.Customer!.Name, project.Customer.BusinessId, project.Customer.SourceApp, project.Customer.SourceName, project.Customer.SourceId, project.Customer.SourceTitle));
        Assert.Equal(("https://projects.example.test/projects/5", "https://customers.example.test/customers/12"), (project.SourceUrl, project.Customer.SourceUrl));
        await using (var db = await app.DbAsync())
        {
            var step = await db.AuditEntries.SingleAsync(a => a.Action == "project.saved");
            Assert.Equal(("project:1", "active:yes from:project-management/project:5", "Test sub-admin"), (step.Target, step.Detail, step.ActorName));
            // What the organisation has changed since stays, and so does a closed project closed.
            await db.Projects.ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, "Club house").SetProperty(p => p.IsActive, false).SetProperty(p => p.BillableByDefault, false));
        }
        var before = await RecordsAsync();
        answer = await PostAsync(Example.Replace("1234567-8", "7654321-0", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal(Expected.Replace("Club room renovation", "Club house", StringComparison.Ordinal), (await answer.Content.ReadFromJsonAsync<JsonNode>())!.ToJsonString());
        Assert.Equal(before, await RecordsAsync());
    }

    [Fact]
    public async Task The_customer_is_the_linked_one_or_the_only_one_with_the_business_id_but_never_by_name()
    {
        // The linked one, whatever its name and business ID are here.
        var linked = await AddAsync(new() { Name = "Koivurinne", BusinessId = "1111111-1", SourceApp = "customer-management", SourceId = "customer:12" });
        var same = await AddAsync(new() { Name = "With the business ID", BusinessId = "1234567-8" });
        Assert.Equal(linked.Id, (await OpenAsync(Body(1, customer: Customer(12, "Asunto Oy Koivurinne", "1234567-8")))).CustomerId);
        // The same number in another app is another customer. This one goes by its business ID, and only the link is added.
        var opened = await OpenAsync(Body(2, customer: Customer(12, "Asunto Oy Koivurinne", "1234567-8", "quotation-calculator")));
        Assert.Equal((same.Id, "With the business ID", "1234567-8", "quotation-calculator", "customer:12", "Asunto Oy Koivurinne"),
            (opened.CustomerId, opened.Customer!.Name, opened.Customer.BusinessId, opened.Customer.SourceApp, opened.Customer.SourceId, opened.Customer.SourceTitle));
        await using (var db = await app.DbAsync())
        {
            Assert.Equal(($"customer:{same.Id}", "- → quotation-calculator/customer:12"), (await db.AuditEntries.Where(a => a.Action == "customer.linked").ToListAsync()).Select(a => (a.Target!, a.Detail!)).Single());
        }
        // Now it is linked to another record, so a third one with its business ID is a new customer.
        var third = (await OpenAsync(Body(3, customer: Customer(13, "Asunto Oy Koivurinne", "1234567-8")))).Customer!;
        Assert.Equal(("Asunto Oy Koivurinne", "1234567-8", "customer:13"), (third.Name, third.BusinessId, third.SourceId));

        // Two with the same business ID: nobody can tell which, so neither.
        var (one, two) = (await AddAsync(new() { Name = "North", BusinessId = "2222222-2" }), await AddAsync(new() { Name = "South", BusinessId = "2222222-2" }));
        Assert.DoesNotContain((await OpenAsync(Body(4, customer: Customer(14, "North and South", "2222222-2")))).CustomerId!.Value, new[] { one.Id, two.Id });

        // The same name only: another customer, told apart by a number. An empty business ID is not the same as an empty one.
        var named = await AddAsync(new() { Name = "Pikkukuppi Oy" });
        await AddAsync(new() { Name = "No business ID", BusinessId = "" });
        var other = (await OpenAsync(Body(5, customer: Customer(15, "Pikkukuppi Oy")))).Customer!;
        Assert.NotEqual(named.Id, other.Id);
        Assert.Equal(("Pikkukuppi Oy (2)", null, "customer:15", "Pikkukuppi Oy"), (other.Name, other.BusinessId, other.SourceId, other.SourceTitle));
        Assert.Equal("Pikkukuppi Oy (3)", (await OpenAsync(Body(6, customer: Customer(16, "Pikkukuppi Oy", "")))).Customer!.Name);
        var longName = new string('n', 200);
        await AddAsync(new() { Name = longName });
        Assert.Equal(longName[..196] + " (2)", (await OpenAsync(Body(7, customer: Customer(17, longName)))).Customer!.Name);
        // And now it is the linked one.
        Assert.Equal(other.Id, (await OpenAsync(Body(8, customer: Customer(15, "Renamed Oy")))).CustomerId);

        // Copied by version 0.2.0, which did not keep the ids. Example data is never used.
        var old = await AddAsync(new() { Name = "Old", BusinessId = "3333333-3", SourceApp = "customer-management", SourceUrl = "https://customers.example.com/customers/18" });
        opened = await OpenAsync(Body(9, customer: Customer(18, "Old Oy", "3333333-3")));
        Assert.Equal((old.Id, "customer:18", "https://customers.example.com/customers/18"), (opened.CustomerId, opened.Customer!.SourceId, opened.Customer.SourceUrl));
        var example = await AddAsync(new() { Name = "Example", BusinessId = "4444444-4", IsDemo = true });
        Assert.NotEqual(example.Id, (await OpenAsync(Body(10, customer: Customer(19, "Real", "4444444-4")))).CustomerId);

        Assert.Null((await OpenAsync(Body(11))).CustomerId);
    }

    [Fact]
    public async Task A_missing_or_taken_code_is_replaced_with_a_free_one()
    {
        var longCode = new string('C', 30);
        var codes = new List<string?>();
        foreach (var (code, i) in new[] { null, "", "WEB", "WEB", "WEB", "WEB-2", longCode, longCode, "TS-3", null }.Select((c, i) => (c, i + 1)))
        {
            codes.Add((await OpenAsync(Body(i, code))).Code);
        }
        Assert.Equal(["TS-1", "TS-2", "WEB", "WEB-2", "WEB-3", "WEB-2-2", longCode, longCode[..28] + "-2", "TS-3", "TS-4"], codes);
        // Billable only when it was told so.
        await using var db = await app.DbAsync();
        Assert.False(await db.Projects.AnyAsync(p => p.BillableByDefault));
    }

    [Fact]
    public async Task Requests_at_the_same_moment_make_one_project_and_one_customer()
    {
        // The person's account exists already, as with any caller who has used the app.
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("{}")).StatusCode);
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PostAsync(Example)));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Created], answers.Select(a => a.StatusCode).Distinct().Order());
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Created);
        var bodies = await Task.WhenAll(answers.Select(a => a.Content.ReadAsStringAsync()));
        Assert.Single(bodies.Distinct());

        // Other projects for a customer that is new to all of them, with the same code.
        answers = await Task.WhenAll(Enumerable.Range(20, 6).Select(i => PostAsync(Body(i, "SAME", Customer(99, "New Oy", "9999999-9")))));
        Assert.All(answers, a => Assert.Equal(HttpStatusCode.Created, a.StatusCode));

        // An administrator takes the same project on the page at the same moment: whoever is first, there is one.
        var admin = app.Services.GetRequiredService<AdminService>();
        Actor actor;
        await using (var db = await app.DbAsync())
        {
            actor = Actor.For(await db.Users.SingleAsync());
        }
        var page = Task.Run(async () =>
        {
            try
            {
                await admin.SaveProjectAsync(actor, null, new() { Name = "Project 40", Code = "P40", CustomerName = "Page Oy", Source = new("project:40", "Project 40", null, false, null, null) });
            }
            catch (WorkException e)
            {
                Assert.True(e.Key is "project_linked" or "conflict" or "code_taken", e.Key);
            }
        });
        var answer = await PostAsync(Body(40, "P40", Customer(40, "Page Oy")));
        Assert.True(answer.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created, answer.StatusCode.ToString());
        await page;

        await using var after = await app.DbAsync();
        Assert.Equal((8, 1), (await after.Projects.CountAsync(), await after.Projects.CountAsync(p => p.SourceId == "project:40")));
        Assert.Equal((1, 1), (await after.Customers.CountAsync(c => c.SourceId == "customer:12"), await after.Customers.CountAsync(c => c.SourceId == "customer:99")));
        Assert.Equal(["SAME", "SAME-2", "SAME-3", "SAME-4", "SAME-5", "SAME-6"], await after.Projects.Where(p => p.Code!.StartsWith("SAME")).Select(p => p.Code!).OrderBy(c => c).ToListAsync());
    }

    [Fact]
    public async Task Only_administrators_open_projects()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(Example, role: null)).StatusCode);
        foreach (var role in new[] { "employee", "supervisor", "viewer" })
        {
            var refused = await PostAsync(Example, role);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            await SingleSignOnTests.ProblemAsync(refused, "forbidden");
        }
        Assert.Contains("Vain ylläpitäjä voi avata", (await (await PostAsync(Example, "employee", "fi")).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString(), StringComparison.Ordinal);
        await using var db = await app.DbAsync();
        Assert.Equal((0, 0), (await db.Projects.CountAsync(), await db.Customers.CountAsync()));
        var eero = Actor.For(await db.Users.SingleAsync(u => u.Role == UserRole.Supervisor));
        await RefusedAsync("forbidden", () => app.Services.GetRequiredService<AdminService>().OpenProjectAsync(eero, new("project:5", "Club room", null, true, null, null)));

        // Without single sign-on the endpoint is not there.
        await using var alone = await WebApp.StartAsync();
        using var content = new StringContent(Example, Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.NotFound, (await alone.Client().PostAsync(SuiteTimeProjects.Path, content)).StatusCode);
    }

    [Fact]
    public async Task A_request_that_does_not_follow_the_contract_changes_nothing()
    {
        static string With(string from, string to)
        {
            Assert.Contains(from, Example, StringComparison.Ordinal);
            return Example.Replace(from, to, StringComparison.Ordinal);
        }
        foreach (var body in new[]
        {
            "", "{", "[]", "null", "{}", """{"project": null}""", """{"project": "project:5"}""", With("\"project-management\"", "\"quotation-calculator\""), With("\"project-management\"", "5"),
            With("\"app\": \"project-management\", ", ""), With("\"project:5\"", "5"), With("\"project:5\"", "\"project 5\""), With("\"id\": \"project:5\", ", ""), With("project:5", new string('5', 81)),
            With("Club room renovation", " "), With("Club room renovation", new string('n', 201)), With("\"Club room renovation\"", "null"), With("\"Club room renovation\"", "\"\\ud800\""),
            With("P-2027-005", new string('5', 31)), With("\"P-2027-005\"", "5"), With("\"billable\": true", "\"billable\": \"yes\""),
            With("\"customer\": {", "\"customer\": 5, \"other\": {"), With("\"customer-management\"", "\"Customer Management\""), With("\"app\": \"customer-management\", ", ""), With("\"customer:12\"", "null"),
            With("Asunto Oy Koivurinne", ""), With("Asunto Oy Koivurinne", new string('n', 201)), With("1234567-8", new string('1', 51)), With("\"1234567-8\"", "{}"),
        })
        {
            var refused = await PostAsync(body);
            Assert.True(refused.StatusCode == HttpStatusCode.BadRequest, body);
            await SingleSignOnTests.ProblemAsync(refused, "validation");
        }
        await using (var db = await app.DbAsync())
        {
            Assert.Equal((0, 0), (await db.Projects.CountAsync(), await db.Customers.CountAsync()));
        }

        // Optional fields may be null, and others are not looked at. A name is kept on one line.
        var project = await OpenAsync("""
            {"project": {"app": "project-management", "id": "project:5", "code": null, "name": " Club\n room ", "url": 5}, "customer": null, "billable": null, "source": []}
            """);
        // An address that a browser would run or that is not one is left out, and the rest is opened.
        foreach (var (number, url) in new[] { (6, "javascript:alert(1)"), (7, "/projects/7"), (8, "https://" + new string('a', 500)) })
        {
            Assert.Null((await OpenAsync(Body(number).Replace("\"project-management\"", $"\"project-management\",\"url\":\"{url}\"", StringComparison.Ordinal))).SourceUrl);
        }
        Assert.Equal(("Club room", "TS-1", null, false), (project.Name, project.Code, project.CustomerId, project.BillableByDefault));
    }

    [Fact]
    public async Task A_request_that_is_too_large_is_refused()
    {
        await using var server = await WebApp.StartAsync(provider, FakeOidcProvider.Settings(localLogin: false));
        // The limit is the web server's, which the other tests do without.
        server.UseKestrel(0);
        server.StartServer();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(SuiteTimeProjects.Path, UriKind.Relative));
        request.Content = new StringContent(Example + new string(' ', (int)SuiteTimeProjects.MaxRequestBytes), Encoding.UTF8, "application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provider.Sign(FakeOidcProvider.Person("sub-admin", "admin@example.com", "admin")));
        using var browser = new HttpClient { BaseAddress = server.ClientOptions.BaseAddress };
        var refused = await browser.SendAsync(request);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        await SingleSignOnTests.ProblemAsync(refused, "too_large");
    }
}
