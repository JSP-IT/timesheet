using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Suite;
using Timesheet.Work;
using static Timesheet.Tests.TestApp;

namespace Timesheet.Tests;

/// <summary>The other apps of the suite: each host answers what the test gave it, and an unknown host is down.</summary>
public sealed class FakeApps : HttpMessageHandler
{
    public const string ProjectsUrl = "http://projects.example.test";
    public const string CustomersUrl = "http://customers.example.test";
    public const string PartnersUrl = "http://contracts.example.test";
    public const string InvoicingUrl = "http://invoicing.example.test";
    public const string StaffUrl = "http://staff.example.test";

    public const string Projects = """
        {"contract": 1, "app": "project-management", "name": "Project Management", "items": [
          {"id": "project:5", "code": "P-2027-005", "name": "Club room renovation", "status": "active", "billable": true, "hourlyRate": "62.00", "currency": "EUR",
           "customer": {"app": "customer-management", "id": "customer:12", "name": "Asunto Oy Koivurinne", "businessId": "1234567-8"},
           "url": "https://projects.example.com/projects/5"},
          {"id": "project:6", "code": "P-2027-006", "name": "Own office", "status": "planned", "billable": false, "customer": null, "url": "javascript:alert(1)"},
          {"id": "project 7", "code": "P-2027-007", "name": "Bad id"}, {"id": "project:8", "name": ""}, null]}
        """;

    public const string Customers = """
        {"contract": 1, "app": "customer-management", "name": "Customer Management", "items": [
          {"id": "customer:12", "kind": "organization", "name": "Asunto Oy Koivurinne", "businessId": "1234567-8", "customerNumber": "1012", "paymentTermDays": 14,
           "url": "https://customers.example.com/customers/12"}]}
        """;

    public const string Partners = """
        {"contract": 1, "app": "contract-reminder", "name": "Contracts", "items": [
          {"id": "partner:3", "name": "Koivurinne Oy", "businessId": "", "url": "https://contracts.example.com/partners/3"}]}
        """;

    public Dictionary<string, (HttpStatusCode Status, string Body)> Answers { get; } = new()
    {
        [ProjectsUrl] = (HttpStatusCode.OK, Projects),
        [CustomersUrl] = (HttpStatusCode.OK, Customers),
        [PartnersUrl] = (HttpStatusCode.OK, Partners),
    };

    public System.Collections.Concurrent.ConcurrentQueue<(string Url, string? Authorization)> Requests { get; } = new();

    public static Dictionary<string, string> Settings(bool localLogin)
    {
        var settings = FakeOidcProvider.Settings(localLogin);
        settings["SUITE_DIRECTORY_URL"] = $"{CustomersUrl}/, {PartnersUrl}";
        settings["SUITE_PROJECTS_URL"] = ProjectsUrl;
        settings["SUITE_INVOICED_TIME_URL"] = InvoicingUrl;
        settings["SUITE_ABSENCES_URL"] = StaffUrl;
        return settings;
    }

    public void AddTo(IServiceCollection services)
    {
        foreach (var name in new[] { SuiteDirectory.HttpClientName, SuiteProjects.HttpClientName, SuiteInvoicedTime.HttpClientName, SuiteAbsences.HttpClientName })
        {
            services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new ForwardingHandler(this));
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString()));
        return Answers.TryGetValue(request.RequestUri.GetLeftPart(UriPartial.Authority), out var answer)
            ? Task.FromResult(new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, "application/json") })
            : throw new HttpRequestException("Connection refused (test).");
    }
}

/// <summary>Linking to projects and customers of the other apps, on Wednesday 10 February 2027.</summary>
public sealed class LinkTests : IAsyncLifetime
{
    private static readonly DirectoryCustomer Koivurinne = new("Asunto Oy Koivurinne", "1234567-8", "customer-management", "Customer Management", "https://customers.example.com/customers/12", "customer:12");
    private static readonly SuiteProject ClubRoom = new("project:5", "Club room renovation", "P-2027-005", true, "https://projects.example.com/projects/5", Koivurinne with { Url = null });

    private TestApp app = null!;
    private Actor ada = null!;

    public async ValueTask InitializeAsync()
    {
        app = await CreateAsync();
        ada = await app.PersonAsync("Ada", UserRole.Admin);
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    [Fact]
    public async Task Linking_and_unlinking_a_project_changes_nothing_but_the_link()
    {
        var eero = await app.PersonAsync("Eero");
        var site = await app.ProjectAsync("Site");
        var entry = await app.Entries.CreateAsync(eero, For(60, Today.AddDays(-7)) with { ProjectId = site.Id, IsBillable = true, Description = "Painting" });
        await app.Weeks.SubmitAsync(eero, Week.AddWeeks(-1), 0);
        await app.Weeks.ApproveAsync(ada, eero.UserId, Week.AddWeeks(-1), 1);

        async Task<string> TimeAsync()
        {
            await using var db = await app.DbAsync();
            return JsonSerializer.Serialize(new { Entries = await db.TimeEntries.AsNoTracking().ToListAsync(), Weeks = await db.WeekSheets.AsNoTracking().Include(s => s.Events).ToListAsync() });
        }
        async Task<Project> SiteAsync() => (await app.Admin.ProjectsAsync(openOnly: false)).Single(p => p.Id == site.Id);
        var before = await TimeAsync();

        await app.Admin.LinkProjectAsync(ada, site.Id, ClubRoom);
        var linked = await SiteAsync();
        Assert.Equal(("project-management", "project:5", "Club room renovation", "https://projects.example.com/projects/5"), (linked.SourceApp, linked.SourceId, linked.SourceTitle, linked.SourceUrl));
        Assert.Equal(("Site", null, "Site customer", null, false), (linked.Name, linked.Code, linked.Customer!.Name, linked.Customer.SourceApp, linked.BillableByDefault));
        // Editing the project keeps the link.
        await app.Admin.SaveProjectAsync(ada, site.Id, new() { Name = "Site 2", CustomerName = "Site customer" });
        Assert.Equal("project:5", (await SiteAsync()).SourceId);

        await app.Admin.UnlinkProjectAsync(ada, site.Id);
        linked = await SiteAsync();
        Assert.Equal((null, null, null, null, "Site 2"), (linked.SourceApp, linked.SourceId, linked.SourceTitle, linked.SourceUrl, linked.Name));
        Assert.Equal(before, await TimeAsync());
        Assert.Equal(1, entry.Version);
        Assert.Equal([("project.unlinked", "project-management/project:5"), ("project.saved", "active:yes"), ("project.linked", "- → project-management/project:5")],
            (await app.Admin.AuditAsync(ada, null, 3)).Select(a => (a.Action, a.Detail!)));
    }

    [Fact]
    public async Task One_project_there_is_linked_to_at_most_one_here()
    {
        await app.Admin.SaveProjectAsync(ada, null, new() { Name = "Club room renovation", Code = "P-2027-005", BillableByDefault = true, CustomerName = "Asunto Oy Koivurinne", CustomerSource = ClubRoom.Customer, Source = ClubRoom });
        var taken = (await app.Admin.ProjectsAsync(openOnly: true)).Single();
        Assert.Equal(("project:5", "customer:12", "1234567-8"), (taken.SourceId, taken.Customer!.SourceId, taken.Customer.BusinessId));

        var other = await app.ProjectAsync("Other");
        await RefusedAsync("project_linked", () => app.Admin.LinkProjectAsync(ada, other.Id, ClubRoom));
        await RefusedAsync("project_linked", () => app.Admin.SaveProjectAsync(ada, null, new() { Name = "Again", Source = ClubRoom }));
        // Linking the same one again only refreshes the link.
        await app.Admin.LinkProjectAsync(ada, taken.Id, ClubRoom with { Name = "Club rooms" });
        // The database refuses it too.
        await using (var db = await app.DbAsync())
        {
            var row = await db.Projects.SingleAsync(p => p.Id == other.Id);
            (row.SourceApp, row.SourceId) = ("project-management", "project:5");
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        // Once it is free, another project may take it.
        await app.Admin.UnlinkProjectAsync(ada, taken.Id);
        await app.Admin.LinkProjectAsync(ada, other.Id, ClubRoom);
        Assert.Equal(2, (await app.Admin.ProjectsAsync(openOnly: true)).Count);
    }

    [Fact]
    public async Task Linking_a_customer_keeps_its_name_and_business_id()
    {
        await app.Admin.SaveProjectAsync(ada, null, new() { Name = "Website", CustomerName = "Koivurinne", CustomerSource = new("Koivurinne", "7654321-0", "quotation-calculator", "Quotes", "https://quotes.example.com/customers/12", "customer:12") });
        var id = (await app.Admin.CustomersAsync(ada)).Single().Id;
        await app.Admin.LinkCustomerAsync(ada, id, Koivurinne);
        var customer = (await app.Admin.CustomersAsync(ada)).Single();
        Assert.Equal(("Koivurinne", "7654321-0", "customer-management", "customer:12", "Asunto Oy Koivurinne", Koivurinne.Url),
            (customer.Name, customer.BusinessId, customer.SourceApp, customer.SourceId, customer.SourceTitle, customer.SourceUrl));
        Assert.Equal("quotation-calculator/customer:12 → customer-management/customer:12", (await app.Admin.AuditAsync(ada, null, 1))[0].Detail);

        // The same customer found again under its name there is not added a second time.
        await app.Admin.SaveProjectAsync(ada, null, new() { Name = "Yard", CustomerName = Koivurinne.Name, CustomerSource = Koivurinne });
        Assert.Equal(["Koivurinne", "Koivurinne"], (await app.Admin.ProjectsAsync(openOnly: true)).Select(p => p.Customer!.Name));

        await app.Admin.UnlinkCustomerAsync(ada, id);
        customer = (await app.Admin.CustomersAsync(ada)).Single();
        Assert.Equal(("Koivurinne", "7654321-0", null, null, null), (customer.Name, customer.BusinessId, customer.SourceApp, customer.SourceId, customer.SourceUrl));
    }

    [Theory]
    [InlineData(UserRole.Employee)]
    [InlineData(UserRole.Supervisor)]
    public async Task Only_administrators_link_and_make_the_file(UserRole role)
    {
        var person = await app.PersonAsync("Eero", role);
        var project = await app.ProjectAsync("Site");
        await RefusedAsync("forbidden", () => app.Admin.LinkProjectAsync(person, project.Id, ClubRoom));
        await RefusedAsync("forbidden", () => app.Admin.UnlinkProjectAsync(person, project.Id));
        await RefusedAsync("forbidden", () => app.Admin.CustomersAsync(person));
        await RefusedAsync("forbidden", () => app.Admin.LinkCustomerAsync(person, project.CustomerId!.Value, Koivurinne));
        await RefusedAsync("forbidden", () => app.Admin.UnlinkCustomerAsync(person, project.CustomerId!.Value));
        var files = app.Services.GetRequiredService<ReferenceFileService>();
        await RefusedAsync("forbidden", () => files.ChoicesAsync(person));
        await RefusedAsync("forbidden", () => files.ExportAsync(person, [], [project.Id]));
    }

    [Fact]
    public async Task The_example_data_leaves_the_links_as_they_are()
    {
        var site = await app.ProjectAsync("Site");
        await app.Admin.LinkProjectAsync(ada, site.Id, ClubRoom);
        await app.Admin.LinkCustomerAsync(ada, site.CustomerId!.Value, Koivurinne);
        var before = (await Organisation.ExportAsync(app))["data"]!["projects"]!.ToJsonString();
        await Organisation.AddDemoAsync(app);
        await Organisation.AddDemoAsync(app, "en");
        await using (var db = await app.DbAsync())
        {
            await DemoData.RemoveAsync(db, default);
        }
        var after = (await Organisation.ExportAsync(app))["data"]!;
        Assert.Equal(before, after["projects"]!.ToJsonString());
        Assert.Equal("customer:12", (string?)after["customers"]![0]!["sourceId"]);
    }

    [Fact]
    public async Task The_reference_file_has_only_the_names_codes_and_ids_of_the_chosen_ones()
    {
        var files = app.Services.GetRequiredService<ReferenceFileService>();
        await app.Admin.SaveProjectAsync(ada, null, new() { Name = "Club room", Code = "CLUB", CustomerName = "Koivurinne", CustomerSource = Koivurinne with { Name = "Koivurinne" }, Source = ClubRoom });
        await app.Admin.SaveProjectAsync(ada, null, new() { Name = "Sisäinen työ" });
        await app.Admin.SaveProjectAsync(ada, null, new() { Name = "Not chosen", CustomerName = "Secret Oy" });
        await app.Admin.SaveProjectAsync(ada, null, new() { Name = "Closed", CustomerName = "Lone Oy", IsActive = false });
        await Organisation.AddDemoAsync(app);
        var (customers, projects) = await files.ChoicesAsync(ada);
        Assert.Equal(["Koivurinne", "Lone Oy", "Secret Oy"], customers.Select(c => c.Name));
        Assert.Equal(["Club room", "Not chosen", "Sisäinen työ"], projects.Select(p => p.Name).Order());
        int Project(string name) => projects.Single(p => p.Name == name).Id;
        var lone = customers.Single(c => c.Name == "Lone Oy").Id;

        await using (var db = await app.DbAsync())
        {
            var example = await db.Projects.FirstAsync(p => p.IsDemo);
            await RefusedAsync("references_none", () => files.ExportAsync(ada, [], []));
            await RefusedAsync("references_none", () => files.ExportAsync(ada, [], [example.Id, 9999]));
        }
        var own = Project("Sisäinen työ");
        var bytes = await files.ExportAsync(ada, [lone], [Project("Club room"), Project("Sisäinen työ")]);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.Equal(JsonNode.Parse($$$"""
            {
              "format": "business-suite/project-references", "version": 1, "app": "timesheet", "exportedAt": "2027-02-10T10:00:00Z",
              "customers": [
                {"app": "customer-management", "id": "customer:12", "name": "Koivurinne"},
                {"app": "timesheet", "id": "timesheet-customer:{{{lone}}}", "name": "Lone Oy"}
              ],
              "projects": [
                {"app": "project-management", "id": "project:5", "code": "CLUB", "name": "Club room", "customer": {"app": "customer-management", "id": "customer:12"}},
                {"app": "timesheet", "id": "timesheet-project:{{{own}}}", "code": "", "name": "Sisäinen työ", "customer": null}
              ]
            }
            """)!.ToJsonString(), JsonNode.Parse(bytes)!.ToJsonString());
        Assert.Contains("Sisäinen työ", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.Equal(("references.exported", "customers:2 projects:2"), (await app.Admin.AuditAsync(ada, null, 1)).Select(a => (a.Action, a.Detail)).Single());
    }

    [Fact]
    public async Task A_file_with_too_many_records_is_refused()
    {
        await using (var db = await app.DbAsync())
        {
            db.Customers.AddRange(Enumerable.Range(1, ReferenceFileService.MaxRecords + 1).Select(i => new Customer { Name = $"Customer {i}" }));
            await db.SaveChangesAsync();
        }
        var files = app.Services.GetRequiredService<ReferenceFileService>();
        var ids = (await files.ChoicesAsync(ada)).Customers.Select(c => c.Id).ToList();
        await RefusedAsync("references_too_many", () => files.ExportAsync(ada, ids, []));
        Assert.True((await files.ExportAsync(ada, ids[1..], [])).Length < ReferenceFileService.MaxBytes);
    }

    [Fact]
    public async Task A_database_of_version_0_2_0_keeps_its_records_and_gets_the_links()
    {
        await using var old = await CreateAtAsync("EndedSessions");
        var (uid, monday, now) = (Guid.NewGuid(), Week.AddWeeks(-1).Monday, StartTime.UtcDateTime);
        await using (var db = await old.DbAsync())
        {
            Assert.NotEmpty(await db.Database.GetPendingMigrationsAsync());
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "Users" ("Id", "Name", "Email", "PasswordHash", "Role", "Locale", "IsActive", "SecurityStamp", "FailedLogins", "CreatedUtc", "IsDemo")
                VALUES (101, 'Ada', 'ada@example.com', '', 2, 'en', {true}, 's', 0, {now}, {false}), (102, 'Eero', 'eero@example.com', '', 0, 'en', {true}, 's', 0, {now}, {false})
                """);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "Customers" ("Id", "Uid", "Name", "BusinessId", "IsActive", "SourceApp", "SourceName", "SourceUrl", "IsDemo")
                VALUES (101, {Guid.NewGuid()}, 'Koivurinne', '1234567-8', {true}, 'contract-reminder', 'Contracts', 'https://contracts.example.com/partners/3', {false})
                """);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "Projects" ("Id", "Uid", "Name", "Code", "CustomerId", "BillableByDefault", "IsActive", "IsDemo")
                VALUES (101, {Guid.NewGuid()}, 'Website', 'WEB', 101, {true}, {true}, {false}), (102, {Guid.NewGuid()}, 'Office', NULL, NULL, {false}, {true}, {false})
                """);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "TimeEntries" ("Id", "Uid", "UserId", "WorkDate", "Minutes", "TimeZoneId", "ProjectId", "Description", "IsBillable", "CreatedUtc", "UpdatedUtc", "Version", "IsDemo")
                VALUES (101, {uid}, 102, {monday}, 90, 'Europe/Helsinki', 101, 'Painting', {true}, {now}, {now}, 4, {false})
                """);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "WeekSheets" ("Id", "Uid", "UserId", "Monday", "Status", "SubmittedUtc", "Version", "IsDemo") VALUES (101, {Guid.NewGuid()}, 102, {monday}, 2, {now}, 2, {false})
                """);

            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }

        await using (var db = await old.DbAsync())
        {
            var entry = await db.TimeEntries.Include(e => e.Project!.Customer).SingleAsync();
            Assert.Equal((uid, 90, 4, now, "Website", "Koivurinne"), (entry.Uid, entry.Minutes, entry.Version, entry.UpdatedUtc, entry.Project!.Name, entry.Project.Customer!.Name));
            Assert.Equal((null, "contract-reminder", "https://contracts.example.com/partners/3", null), (entry.Project.SourceApp, entry.Project.Customer.SourceApp, entry.Project.Customer.SourceUrl, entry.Project.Customer.SourceId));
        }
        var (admin, eero) = (new Actor(101, UserRole.Admin, "Ada"), new Actor(102, UserRole.Employee, "Eero"));
        // The rules of the database still hold: the approved week is locked.
        await RefusedAsync("week_locked", () => old.Entries.DeleteAsync(eero, 101, 4));
        await using (var db = await old.DbAsync())
        {
            await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlAsync($"""UPDATE "TimeEntries" SET "Minutes" = 1"""));
        }
        var time = new SuiteTime(old.Services.GetRequiredService<IDbContextFactory<TimesheetDbContext>>());
        async Task<BillableEntry> EntryAsync() => (await time.BillableAsync(admin, new(monday, monday))).Items.Single();
        Assert.Equal(("timesheet-project:101", "timesheet-customer:101"), ((await EntryAsync()).Project!.Id, (await EntryAsync()).Customer!.Id));

        // Finding the same customer again fills in the id that 0.2.0 did not keep.
        await old.Admin.SaveProjectAsync(admin, null, new() { Name = "Yard", CustomerName = "Koivurinne", CustomerSource = new("Koivurinne", "", "contract-reminder", "Contracts", "https://contracts.example.com/partners/3", "partner:3") });
        await old.Admin.LinkProjectAsync(admin, 101, ClubRoom);
        Assert.Equal(("project:5", "partner:3", 4), ((await EntryAsync()).Project!.Id, (await EntryAsync()).Customer!.Id, (await EntryAsync()).Version));
    }
}

/// <summary>Recorded time for Project Management and Invoicing.</summary>
public sealed class SuiteTimeTests : IAsyncLifetime
{
    private static readonly IsoWeek Last = Week.AddWeeks(-1);

    private TestApp app = null!;
    private SuiteTime time = null!;
    private Actor ada = null!;
    private Actor sanna = null!;
    private Actor sami = null!;
    private Actor eero = null!;
    private Actor olli = null!;
    private Project site = null!;
    private Project office = null!;

    /// <summary>Sanna leads Eero and Sami leads Olli. Both have an approved week on the linked project, and Eero also open time on it.</summary>
    public async ValueTask InitializeAsync()
    {
        app = await CreateAsync();
        time = new(app.Services.GetRequiredService<IDbContextFactory<TimesheetDbContext>>());
        ada = await app.PersonAsync("Ada", UserRole.Admin);
        sanna = await app.PersonAsync("Sanna", UserRole.Supervisor);
        sami = await app.PersonAsync("Sami", UserRole.Supervisor);
        eero = await app.PersonAsync("Eero");
        olli = await app.PersonAsync("Olli");
        await app.TeamAsync("North", sanna, eero);
        await app.TeamAsync("South", sami, olli);
        (site, office) = (await app.ProjectAsync("Site"), await app.ProjectAsync("Office"));
        await app.Admin.LinkProjectAsync(ada, site.Id, new("project:5", "Club room renovation", null, true, null, null));
        await app.Admin.LinkCustomerAsync(ada, site.CustomerId!.Value, new("Asunto Oy Koivurinne", "", "customer-management", "Customers", null, "customer:12"));
        await RecordAsync(eero, 60, -7, billable: true);
        await RecordAsync(eero, 30, -7, billable: false);
        await RecordAsync(eero, 20, 0, billable: true);
        await RecordAsync(olli, 45, -6, billable: true);
        await ApproveAsync(eero, sanna, 0);
        await ApproveAsync(olli, sami, 0);
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    private Task<TimeEntry> RecordAsync(Actor person, int minutes, int days, bool billable, Project? project = null) =>
        app.Entries.CreateAsync(person, For(minutes, Today.AddDays(days)) with { ProjectId = (project ?? site).Id, IsBillable = billable, Description = $"{person.Name} {minutes}" });

    private async Task ApproveAsync(Actor person, Actor lead, int version)
    {
        await app.Weeks.SubmitAsync(person, Last, version);
        await app.Weeks.ApproveAsync(lead, person.UserId, Last, version + 1);
    }

    private async Task<List<BillableEntry>> BillableAsync(Actor actor, string? project = null, string? customer = null, params string[] ids) =>
        (await time.BillableAsync(actor, ids.Length > 0 ? new(default, default, Ids: ids) : new(Last.Monday, Today, project, customer))).Items;

    [Fact]
    public async Task The_hours_are_of_everybody_of_the_led_teams_or_of_the_person()
    {
        async Task<(string, ProjectHours)> HoursAsync(Actor actor)
        {
            var answer = await time.ProjectHoursAsync(actor, ["project:5"]);
            return (answer.Scope, answer.Items.Single());
        }
        Assert.Equal(("all", new("project:5", 155, 135, 125, "2027-02-10")), await HoursAsync(ada));
        Assert.Equal(("team", new("project:5", 110, 90, 80, "2027-02-10")), await HoursAsync(sanna));
        Assert.Equal(("team", new("project:5", 45, 45, 45, "2027-02-04")), await HoursAsync(sami));
        Assert.Equal(("own", new("project:5", 110, 90, 80, "2027-02-10")), await HoursAsync(eero));
        // Leading a team without the role gives only the person's own, and so does the role without a team.
        Assert.Equal(("own", new("project:5", 45, 45, 45, "2027-02-04")), await HoursAsync(olli with { Role = UserRole.Supervisor }));
        await app.TeamAsync("West", olli, eero);
        Assert.Equal(("own", new("project:5", 45, 45, 45, "2027-02-04")), await HoursAsync(olli));
        Assert.Equal(("own", new("project:5", 0, 0, 0, null)), await HoursAsync(await app.PersonAsync("Vera", UserRole.Supervisor)));
    }

    [Fact]
    public async Task Only_linked_projects_have_hours_and_a_running_timer_is_not_counted()
    {
        await app.Admin.LinkProjectAsync(ada, office.Id, new("project:6", "Office", null, false, null, null));
        await app.Entries.StartTimerAsync(eero, office.Id, "", false);
        Assert.Equal([new("project:6", 0, 0, 0, null), new("project:5", 155, 135, 125, "2027-02-10")],
            (await time.ProjectHoursAsync(ada, ["project:6", "project:404", $"timesheet-project:{site.Id}", "project:5"])).Items);
        await app.Admin.UnlinkProjectAsync(ada, site.Id);
        Assert.Empty((await time.ProjectHoursAsync(ada, ["project:5"])).Items);
    }

    [Fact]
    public async Task Billable_time_is_for_administrators_and_for_supervisors_of_their_own_teams()
    {
        Assert.Equal(["Eero 60", "Olli 45"], (await BillableAsync(ada)).Select(e => e.Description));
        Assert.Equal(["Eero 60"], (await BillableAsync(sanna)).Select(e => e.Description));
        Assert.Equal(["Olli 45"], (await BillableAsync(sami)).Select(e => e.Description));
        Assert.Empty(await BillableAsync(await app.PersonAsync("Vera", UserRole.Supervisor)));
        await RefusedAsync("forbidden", () => BillableAsync(eero));
        // Asking by id gives no more than asking by days.
        var others = (await BillableAsync(sami))[0].Id;
        Assert.Empty(await BillableAsync(sanna, ids: others));
        Assert.Equal([others], (await BillableAsync(sami, ids: others)).Select(e => e.Id));
        // A closed team gives nothing any more.
        await using var db = await app.DbAsync();
        await db.Teams.Where(t => t.Name == "South").ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false));
        Assert.Empty(await BillableAsync(sami));
    }

    [Fact]
    public async Task A_week_that_is_reopened_disappears_and_a_corrected_entry_comes_back_with_a_greater_version()
    {
        var before = (await BillableAsync(ada)).Single(e => e.Person == "Eero");
        Assert.Equal(1, before.Version);
        await app.Weeks.ReopenAsync(sanna, eero.UserId, Last, 2, "Friday is missing.");
        Assert.Equal(["Olli"], (await BillableAsync(ada)).Select(e => e.Person));
        Assert.Empty(await BillableAsync(ada, ids: before.Id));
        Assert.Equal((155, 45), (await time.ProjectHoursAsync(ada, ["project:5"])).Items.Select(i => (i.Minutes, i.ApprovedMinutes)).Single());

        var entry = (await app.Entries.WeekAsync(eero, eero.UserId, Last)).Single(e => e.IsBillable);
        await app.Entries.UpdateAsync(eero, entry.Id, 1, For(75, entry.WorkDate) with { ProjectId = site.Id, IsBillable = true });
        await app.Weeks.SubmitAsync(eero, Last, 3);
        Assert.Empty(await BillableAsync(ada, ids: before.Id));
        await app.Weeks.ApproveAsync(sanna, eero.UserId, Last, 4);
        var after = Assert.Single(await BillableAsync(ada, ids: before.Id));
        Assert.Equal((before.Id, 2, 75), (after.Id, after.Version, after.Minutes));
    }

    [Fact]
    public async Task Entries_have_the_ids_of_the_linked_records_or_this_apps_own()
    {
        await app.Weeks.ReopenAsync(sami, olli.UserId, Last, 2, "More.");
        await RecordAsync(olli, 15, -6, billable: true, office);
        await ApproveAsync(olli, sami, 3);
        var items = await BillableAsync(ada);
        Assert.Equal([("project:5", "project-management", "customer:12", "customer-management"), ("project:5", "project-management", "customer:12", "customer-management"),
            ($"timesheet-project:{office.Id}", "timesheet", $"timesheet-customer:{office.CustomerId}", "timesheet")],
            items.Select(i => (i.Project!.Id, i.Project.App, i.Customer!.Id, i.Customer.App)));

        foreach (var (project, customer, count) in new[]
        {
            ("project:5", null, 2), ($"timesheet-project:{site.Id}", null, 2), ($"timesheet-project:{office.Id}", null, 1), ("project:6", null, 0), ("timesheet-project:99999", null, 0),
            (null, "customer:12", 2), (null, $"timesheet-customer:{site.CustomerId}", 2), (null, $"timesheet-customer:{office.CustomerId}", 1), (null, "customer:13", 0),
            ("project:5", $"timesheet-customer:{office.CustomerId}", 0),
        })
        {
            Assert.Equal(count, (await BillableAsync(ada, project, customer)).Count);
        }

        // Both apps number their customers alike. The hours of one must never be given as those of the other.
        await app.Admin.LinkCustomerAsync(ada, office.CustomerId!.Value, new("Pikkukuppi", "", "quotation-calculator", "Quotes", null, "customer:12"));
        Assert.All(await BillableAsync(ada, customer: "customer:12"), i => Assert.Equal("customer-management", i.Customer!.App));
        Assert.Equal(2, (await BillableAsync(ada, customer: "customer:12")).Count);
        Assert.Equal(("customer:12", "quotation-calculator"), (await BillableAsync(ada, project: $"timesheet-project:{office.Id}")).Select(i => (i.Customer!.Id, i.Customer.App)).Single());
    }

    [Fact]
    public async Task Unknown_ids_are_left_out_and_there_are_at_most_a_thousand_entries()
    {
        var known = (await BillableAsync(sami))[0].Id;
        Assert.Equal([known], (await BillableAsync(ada, ids: [known, "entry:" + Guid.NewGuid(), "entry:1", known.ToUpperInvariant(), "invoice:3"])).Select(e => e.Id));

        await using (var db = await app.DbAsync())
        {
            var monday = Week.AddWeeks(-3).Monday;
            db.TimeEntries.AddRange(Enumerable.Range(0, SuiteTime.MaxEntries - 1).Select(i => new TimeEntry
            {
                UserId = eero.UserId,
                WorkDate = monday.AddDays(6 - (i % 7)),
                Minutes = 1,
                TimeZoneId = "Europe/Helsinki",
                ProjectId = site.Id,
                IsBillable = true,
                CreatedUtc = StartTime.UtcDateTime,
                UpdatedUtc = StartTime.UtcDateTime,
            }));
            await db.SaveChangesAsync();
            db.WeekSheets.Add(new WeekSheet { UserId = eero.UserId, Monday = monday, Status = WeekStatus.Approved, SubmittedUtc = StartTime.UtcDateTime });
            await db.SaveChangesAsync();
        }
        var (items, more) = await time.BillableAsync(ada, new(Today.AddDays(-60), Today));
        Assert.Equal((SuiteTime.MaxEntries, true), (items.Count, more));
        Assert.Equal(items.Select(i => i.Date).Order(StringComparer.Ordinal), items.Select(i => i.Date));
        (items, more) = await time.BillableAsync(ada, new(Today.AddDays(-60), Last.Monday.AddDays(2)));
        Assert.Equal((SuiteTime.MaxEntries, false), (items.Count, more));
    }
}

public sealed class ConnectedAppsEndpointTests
{
    private static async Task<HttpResponseMessage> GetAsync(WebApp app, string url, string? token, string language = "en")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
        request.Headers.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("Accept-Language", language);
        return await app.Client().SendAsync(request);
    }

    /// <summary>A signed-in person whose session has tokens for the other apps.</summary>
    internal static ClaimsPrincipal WithTokens(WebApp app, User user)
    {
        var principal = Auth.AccountService.Principal(user);
        var session = app.Services.GetRequiredService<SuiteTokenStore>().Add(user.Id, new() { AccessToken = "token-of-ada", AccessTokenExpiresAt = app.Time.GetUtcNow().AddMinutes(5) });
        ((ClaimsIdentity)principal.Identity!).AddClaim(new(SuiteTokenStore.SessionClaim, session));
        return principal;
    }

    [Fact]
    public async Task The_endpoints_check_the_token_the_role_and_the_parameters()
    {
        using var provider = new FakeOidcProvider();
        await using var app = await WebApp.StartAsync(provider, FakeOidcProvider.Settings(localLogin: false));
        string Token(string role) => provider.Sign(FakeOidcProvider.Person("sub-" + role, role + "@example.com", role));
        const string Hours = "/api/suite/project-hours?ids=project:5,project:6";
        const string Billable = "/api/suite/billable-time?from=2027-01-01&to=2027-01-31";
        foreach (var url in new[] { Hours, Billable })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(app, url, null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(app, url, Token("viewer"))).StatusCode);
            var answer = await GetAsync(app, url, Token("admin"));
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.True(answer.Headers.CacheControl!.NoStore);
        }
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, Hours, Token("employee"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, Billable, Token("supervisor"))).StatusCode);
        foreach (var url in new[] { Billable, "/api/suite/billable-time?ids=entry:1", "/api/suite/billable-time" })
        {
            var refused = await GetAsync(app, url, Token("employee"));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            await SingleSignOnTests.ProblemAsync(refused, "forbidden");
        }

        var tooMany = string.Join(',', Enumerable.Range(1, 51).Select(i => $"project:{i}"));
        foreach (var bad in new[]
        {
            "/api/suite/project-hours", "/api/suite/project-hours?ids=", "/api/suite/project-hours?ids=a%20b", "/api/suite/project-hours?ids=project:5,", "/api/suite/project-hours?ids=" + tooMany,
            "/api/suite/billable-time", "/api/suite/billable-time?from=2027-01-01", "/api/suite/billable-time?from=2027-01-02&to=2027-01-01", "/api/suite/billable-time?from=1.1.2027&to=2027-01-31",
            "/api/suite/billable-time?from=2026-01-01&to=2027-01-02", Billable + "&project=%3Cb%3E", Billable + "&customer=" + new string('a', 81), "/api/suite/billable-time?ids=" + tooMany,
        })
        {
            var refused = await GetAsync(app, bad, Token("admin"));
            Assert.True(refused.StatusCode == HttpStatusCode.BadRequest, bad);
            await SingleSignOnTests.ProblemAsync(refused, "validation");
        }
        // Both days are included, so this is 366 days.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, "/api/suite/billable-time?from=2026-01-01&to=2027-01-01", Token("admin"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, "/api/suite/project-hours?ids=" + tooMany[..tooMany.LastIndexOf(',')], Token("admin"))).StatusCode);
    }

    [Fact]
    public async Task The_answers_have_exactly_the_fields_of_the_contract()
    {
        using var provider = new FakeOidcProvider();
        await using var app = await WebApp.StartAsync(provider, FakeOidcProvider.Settings(localLogin: false));
        string Token(string role) => provider.Sign(FakeOidcProvider.Person("sub-" + role, role + "@example.com", role));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(app, "/api/suite/summary", Token("admin"))).StatusCode);
        var uid = Guid.Parse("9b0c1b1e-3d55-4a57-9a35-2f6a6a4f1f10");
        await using (var db = await app.DbAsync())
        {
            var aino = new User { Name = "Aino Example", Email = "aino@example.com" };
            var customer = new Customer { Name = "Asunto Oy Koivurinne", BusinessId = "1234567-8", SourceApp = "customer-management", SourceId = "customer:12" };
            var project = new Project { Name = "Club room renovation", Code = "P-2027-005", Customer = customer, SourceApp = "project-management", SourceId = "project:5" };
            db.TimeEntries.Add(new TimeEntry
            {
                Uid = uid,
                User = aino,
                WorkDate = new(2027, 1, 11),
                StartUtc = new(2027, 1, 11, 6, 0, 0, DateTimeKind.Utc),
                EndUtc = new(2027, 1, 11, 13, 30, 0, DateTimeKind.Utc),
                Minutes = 450,
                TimeZoneId = "Europe/Helsinki",
                Project = project,
                Description = "Painting",
                IsBillable = true,
                CreatedUtc = TestApp.StartTime.UtcDateTime,
                UpdatedUtc = TestApp.StartTime.UtcDateTime,
                Version = 3,
            });
            await db.SaveChangesAsync();
            db.WeekSheets.Add(new WeekSheet { User = aino, Monday = new(2027, 1, 11), Status = WeekStatus.Approved, SubmittedUtc = TestApp.StartTime.UtcDateTime });
            await db.SaveChangesAsync();
        }
        const string Expected = """
            {"contract":1,"app":"timesheet","name":"Tuntikirjaus","more":false,"items":[{"id":"entry:9b0c1b1e-3d55-4a57-9a35-2f6a6a4f1f10","version":3,"date":"2027-01-11","minutes":450,"person":"Aino Example","description":"Painting","project":{"id":"project:5","app":"project-management","code":"P-2027-005","name":"Club room renovation"},"customer":{"id":"customer:12","app":"customer-management","name":"Asunto Oy Koivurinne","businessId":"1234567-8"}}]}
            """;
        foreach (var url in new[] { "from=2027-01-01&to=2027-01-31&project=project:5&customer=customer:12", "from=2027-01-11&to=2027-01-11", $"ids=entry:{uid},entry:{Guid.NewGuid()}" })
        {
            Assert.Equal(Expected, (await (await GetAsync(app, "/api/suite/billable-time?" + url, Token("admin"), "fi")).Content.ReadFromJsonAsync<JsonNode>())!.ToJsonString());
        }
        Assert.Equal("""{"contract":1,"app":"timesheet","scope":"all","items":[{"project":"project:5","minutes":450,"approvedMinutes":450,"billableMinutes":450,"lastDate":"2027-01-11"}]}""",
            await (await GetAsync(app, "/api/suite/project-hours?ids=project:5", Token("admin"))).Content.ReadAsStringAsync());
        Assert.Equal("""{"contract":1,"app":"timesheet","scope":"own","items":[{"project":"project:5","minutes":0,"approvedMinutes":0,"billableMinutes":0,"lastDate":null}]}""",
            await (await GetAsync(app, "/api/suite/project-hours?ids=project:5", Token("employee"))).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Several_apps_are_searched_at_once_and_one_that_fails_hides_no_other()
    {
        using var provider = new FakeOidcProvider();
        using var apps = new FakeApps();
        await using var app = await WebApp.StartAsync(provider, FakeApps.Settings(localLogin: true), apps.AddTo);
        var person = WithTokens(app, await app.UserAsync("Ada", UserRole.Admin));
        var directory = app.Services.GetRequiredService<SuiteDirectory>();
        async Task<(string Apps, string? Problem)> SearchAsync()
        {
            var found = await directory.SearchAsync(person, "koivu", "en");
            return (string.Join(' ', found.Apps.Select(a => $"{a.App}:{a.Customers.Count}")), found.Problem);
        }

        // In the order of the setting, whichever answers first.
        Assert.Equal(("customer-management:1 contract-reminder:1", null), await SearchAsync());
        Assert.Equal(["http://contracts.example.test/api/suite/directory?q=koivu&limit=20", "http://customers.example.test/api/suite/directory?q=koivu&limit=20"], apps.Requests.Select(r => r.Url).Order());
        Assert.All(apps.Requests, r => Assert.Equal("Bearer token-of-ada", r.Authorization));

        foreach (var (first, second, expected, problem) in new[]
        {
            (HttpStatusCode.NotFound, HttpStatusCode.OK, "contract-reminder:1", "directory.partial"),
            (HttpStatusCode.OK, HttpStatusCode.InternalServerError, "customer-management:1", "directory.partial"),
            // Without a role there the app is simply left out.
            (HttpStatusCode.Forbidden, HttpStatusCode.OK, "contract-reminder:1", null),
            (HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, "", "directory.no_access"),
            (HttpStatusCode.Forbidden, HttpStatusCode.NotFound, "", "directory.unavailable"),
            (HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, "", "directory.sign_in"),
        })
        {
            apps.Answers[FakeApps.CustomersUrl] = (first, FakeApps.Customers);
            apps.Answers[FakeApps.PartnersUrl] = (second, FakeApps.Partners);
            Assert.Equal((expected, problem), await SearchAsync());
        }
        apps.Answers.Remove(FakeApps.CustomersUrl);
        apps.Answers[FakeApps.PartnersUrl] = (HttpStatusCode.OK, FakeApps.Partners);
        Assert.Equal(("contract-reminder:1", "directory.partial"), await SearchAsync());
    }

    [Fact]
    public async Task Projects_are_searched_with_the_persons_own_token_and_untrusted_ones_left_out()
    {
        using var provider = new FakeOidcProvider();
        using var apps = new FakeApps();
        await using var app = await WebApp.StartAsync(provider, FakeApps.Settings(localLogin: true), apps.AddTo);
        var ada = await app.UserAsync("Ada", UserRole.Admin);
        var projects = app.Services.GetRequiredService<SuiteProjects>();
        Assert.Equal("directory.sign_in", (await projects.SearchAsync(Auth.AccountService.Principal(ada), "club", "en")).Problem);
        Assert.Empty(apps.Requests);

        var person = WithTokens(app, ada);
        var found = await projects.SearchAsync(person, " club & co ", "fi");
        Assert.Null(found.Problem);
        Assert.Equal([
            new("project:5", "Club room renovation", "P-2027-005", true, "https://projects.example.com/projects/5", new("Asunto Oy Koivurinne", "1234567-8", "customer-management", "Asiakkuudenhallinta", null, "customer:12")),
            new("project:6", "Own office", "P-2027-006", false, null, null)], found.Projects);
        Assert.Equal(("http://projects.example.test/api/suite/projects?q=club%20%26%20co&limit=20", "Bearer token-of-ada"), Assert.Single(apps.Requests));

        foreach (var (status, body, problem) in new[]
        {
            (HttpStatusCode.Unauthorized, "", "directory.sign_in"), (HttpStatusCode.Forbidden, "", "projects.no_access"), (HttpStatusCode.NotFound, "", "projects.unavailable"),
            (HttpStatusCode.OK, "[]", "projects.unavailable"), (HttpStatusCode.OK, FakeApps.Projects.Replace("\"contract\": 1", "\"contract\": 2", StringComparison.Ordinal), "projects.unavailable"),
            // The ids are those of Project Management, so nobody else's are taken.
            (HttpStatusCode.OK, FakeApps.Projects.Replace("\"app\": \"project-management\"", "\"app\": \"some-other\"", StringComparison.Ordinal), "projects.unavailable"),
        })
        {
            apps.Answers[FakeApps.ProjectsUrl] = (status, body);
            Assert.Equal(problem, (await projects.SearchAsync(person, "", "en")).Problem);
        }
    }

    [Fact]
    public async Task The_reference_file_is_downloaded_from_its_page()
    {
        using var provider = new FakeOidcProvider();
        await using var app = await WebApp.StartAsync(provider, FakeOidcProvider.Settings(localLogin: true));
        await using (var db = await app.DbAsync())
        {
            db.Projects.Add(new Project { Name = "Website", Customer = new Customer { Name = "Northwind" } });
            await db.SaveChangesAsync();
        }
        var client = await app.SignInAsync(await app.UserAsync("Ada", UserRole.Admin));
        var token = await WebApp.TokenAsync(client, "/admin/references");
        async Task<HttpResponseMessage> PostAsync(HttpClient by, string? verification, params (string, string)[] chosen)
        {
            using var form = new FormUrlEncodedContent(chosen.Append(("__RequestVerificationToken", verification ?? "")).Select(c => KeyValuePair.Create(c.Item1, c.Item2)));
            return await by.PostAsync("/admin/references.json", form);
        }

        var answer = await PostAsync(client, token, ("project", "1"));
        Assert.Equal(("application/json", "project-references.json"), (answer.Content.Headers.ContentType!.MediaType, answer.Content.Headers.ContentDisposition!.FileName));
        var file = await answer.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(("timesheet-project:1", "timesheet-customer:1"), (file.GetProperty("projects")[0].GetProperty("id").GetString(), file.GetProperty("customers")[0].GetProperty("id").GetString()));
        // Every box may be ticked, which is more than a form usually has.
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, token, [.. Enumerable.Range(1, 3000).Select(i => ("customer", i.ToString(System.Globalization.CultureInfo.InvariantCulture)))])).StatusCode);

        var nothing = await PostAsync(client, token, ("project", "x"));
        Assert.Equal("/admin/references?refused=references_none", nothing.Headers.Location!.OriginalString);
        Assert.Contains("Choose at least one", await client.GetStringAsync(nothing.Headers.Location), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, null, ("project", "1"))).StatusCode);

        var sanna = await app.SignInAsync(await app.UserAsync("Sanna", UserRole.Supervisor));
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(sanna, await WebApp.TokenAsync(sanna, "/"), ("project", "1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(app.Client(), null, ("project", "1"))).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await sanna.GetAsync("/admin/references")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await sanna.GetAsync("/admin/customers")).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alone_and_isolated_the_app_has_none_of_it(bool isolated)
    {
        using var provider = new FakeOidcProvider();
        using var apps = new FakeApps();
        var settings = isolated ? FakeApps.Settings(localLogin: true) : [];
        if (isolated)
        {
            settings["ISOLATED_MODE"] = "true";
        }
        await using var app = await WebApp.StartAsync(provider, settings, apps.AddTo);
        var ada = await app.UserAsync("Ada", UserRole.Admin);
        await using (var db = await app.DbAsync())
        {
            // Linked before the mode was turned on.
            db.Projects.Add(new Project { Name = "Website", SourceApp = "project-management", SourceId = "project:5", SourceTitle = "Club room", SourceUrl = "https://projects.example.com/projects/5" });
            await db.SaveChangesAsync();
        }
        foreach (var url in new[] { "/api/suite/project-hours?ids=project:5", "/api/suite/billable-time?from=2027-01-01&to=2027-01-31" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(app, url, provider.Sign(FakeOidcProvider.Person("sub-ada", ada.Email, "admin")))).StatusCode);
        }

        var client = await app.SignInAsync(ada);
        var page = await client.GetStringAsync("/admin/projects");
        Assert.Contains("Website", page, StringComparison.Ordinal);
        string[] hidden = ["p-find", "m-find", "projects.example.com", "/admin/customers", "/admin/references", "/invoiced-time"];
        Assert.All(hidden, part => Assert.DoesNotContain(part, page, StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/admin/customers")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/admin/references")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/invoiced-time")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/reports/invoiced-time.csv?from=2027-01-01&to=2027-01-31")).StatusCode);
        Assert.DoesNotContain("/invoiced-time", await client.GetStringAsync("/approvals"), StringComparison.Ordinal);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = await WebApp.TokenAsync(client, "/"), ["project"] = "1" });
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/admin/references.json", form)).StatusCode);

        var principal = Auth.AccountService.Principal(ada);
        Assert.Empty((await app.Services.GetRequiredService<SuiteDirectory>().SearchAsync(principal, "koivu", "en")).Apps);
        Assert.Empty((await app.Services.GetRequiredService<SuiteProjects>().SearchAsync(principal, "club", "en")).Projects);
        Assert.Empty(apps.Requests);
        // The link is kept for the day the suite is back, also when the project is edited meanwhile.
        await app.Services.GetRequiredService<AdminService>().SaveProjectAsync(Actor.For(ada), 1, new() { Name = "Website 2" });
        await using var after = await app.DbAsync();
        Assert.Equal(("Website 2", "project:5"), (await after.Projects.Select(p => new { p.Name, p.SourceId }).ToListAsync()).Select(p => (p.Name, p.SourceId)).Single());
    }

    [Fact]
    public void An_address_that_is_not_one_stops_the_start()
    {
        var settings = FakeApps.Settings(localLogin: true);
        SuiteSettings Load() => SuiteSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(settings!).Build());
        Assert.Equal([FakeApps.CustomersUrl, FakeApps.PartnersUrl], Load().DirectoryUrls);
        // Projects alone need the person's tokens too.
        settings.Remove("SUITE_DIRECTORY_URL");
        settings.Remove("SUITE_URL");
        Assert.Equal((false, true, true), (Load().DirectoryEnabled, Load().ProjectsEnabled, Load().KeepsTokens));
        settings["SUITE_DIRECTORY_URL"] = FakeApps.CustomersUrl + ",contracts";
        Assert.Contains("SUITE_DIRECTORY_URL must start with", Assert.Throws<InvalidOperationException>(Load).Message, StringComparison.Ordinal);
    }
}
