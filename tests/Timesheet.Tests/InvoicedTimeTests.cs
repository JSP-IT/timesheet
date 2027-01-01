using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Timesheet.Components.Shared;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Localization;
using Timesheet.Suite;
using Timesheet.Work;
using static Timesheet.Tests.TestApp;

namespace Timesheet.Tests;

/// <summary>Approved billable entries of last week, and what Invoicing tells about them.</summary>
public static class InvoicedData
{
    public const string From = "2027-02-02";
    public const string To = "2027-02-05";

    /// <summary>Of Eero, in the order of the days: not in the answer; on an issued invoice; on a draft, and corrected after that.</summary>
    public static readonly Guid[] Entries = [.. Enumerable.Range(1, 3).Select(n => new Guid(n, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]))];

    /// <summary>Of Olli, whom Sanna does not lead. Not in the answer.</summary>
    public static readonly Guid Other = new(4, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]);

    public static string Answer { get; } = $$$"""
        {"contract": 1, "app": "invoicing", "name": "Invoicing", "more": false, "items": [
          {"entry": "entry:{{{Entries[1]}}}", "version": 3, "status": "issued",
           "invoice": {"id": "invoice:31", "title": "2027-0031 Asunto Oy Koivurinne", "url": "https://invoices.example.com/invoices/31"}},
          {"entry": "entry:{{{Entries[2]}}}", "version": 1, "status": "draft",
           "invoice": {"id": "invoice:32", "title": "Draft for Koivurinne", "url": "https://invoices.example.com/invoices/32"}},
          {"entry": "entry:{{{Guid.Empty}}}", "version": 1, "status": "issued", "invoice": {"id": "invoice:33", "title": "Of somebody else", "url": "https://invoices.example.com/invoices/33"}}]}
        """;

    public static async Task AddAsync(TimesheetDbContext db, User lead)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(lead);
        var (eero, olli) = (new User { Name = "Eero Employee", Email = "eero@example.com" }, new User { Name = "Olli Other", Email = "olli@example.com" });
        var koivurinne = new Customer { Name = "Asunto Oy Koivurinne" };
        var (site, yard) = (new Project { Name = "Club room", Code = "CLUB", Customer = koivurinne }, new Project { Name = "Yard", Customer = koivurinne });
        db.Teams.Add(new Team { Name = "North", Members = [new() { User = eero }, new() { UserId = lead.Id, IsLead = true }] });
        void Add(Guid uid, User person, int day, int minutes, int version, Project project, string text, bool billable = true) => db.TimeEntries.Add(new TimeEntry
        {
            Uid = uid,
            User = person,
            WorkDate = new(2027, 2, day),
            Minutes = minutes,
            TimeZoneId = "Europe/Helsinki",
            Project = project,
            Description = text,
            IsBillable = billable,
            CreatedUtc = StartTime.UtcDateTime,
            UpdatedUtc = StartTime.UtcDateTime,
            Version = version,
        });
        Add(Entries[0], eero, 2, 60, 1, site, "Painting");
        Add(Entries[1], eero, 3, 90, 3, site, "Second coat");
        Add(Entries[2], eero, 4, 30, 2, yard, "Measuring");
        Add(Guid.NewGuid(), eero, 4, 15, 1, yard, "Not billable", billable: false);
        Add(Other, olli, 5, 45, 1, site, "=Cleaning");
        await db.SaveChangesAsync();
        db.WeekSheets.AddRange(new[] { eero, olli }.Select(p => new WeekSheet { User = p, Monday = new(2027, 2, 1), Status = WeekStatus.Approved, SubmittedUtc = StartTime.UtcDateTime }));
        await db.SaveChangesAsync();
    }
}

public sealed class InvoicedTimeTests : IAsyncLifetime
{
    private static readonly (DateOnly From, DateOnly To) Period = (new(2027, 2, 2), new(2027, 2, 5));

    private readonly FakeOidcProvider provider = new();
    private readonly FakeApps apps = new();
    private WebApp app = null!;
    private User ada = null!;
    private User sanna = null!;

    public async ValueTask InitializeAsync()
    {
        app = await WebApp.StartAsync(provider, FakeApps.Settings(localLogin: true), apps.AddTo);
        (ada, sanna) = (await app.UserAsync("Ada", UserRole.Admin), await app.UserAsync("Sanna", UserRole.Supervisor));
        await using var db = await app.DbAsync();
        await InvoicedData.AddAsync(db, sanna);
        Answer(InvoicedData.Answer);
    }

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        apps.Dispose();
        provider.Dispose();
    }

    private void Answer(string body, HttpStatusCode status = HttpStatusCode.OK) => apps.Answers[FakeApps.InvoicingUrl] = (status, body);

    private Task<InvoicedReport> GetAsync(User user, ClaimsPrincipal? principal = null, DateOnly? from = null, DateOnly? to = null) =>
        app.Services.GetRequiredService<SuiteInvoicedTime>().GetAsync(principal ?? ConnectedAppsEndpointTests.WithTokens(app, user), Actor.For(user), from ?? Period.From, to ?? Period.To, "en");

    /// <summary>The page's content as it is sent to the browser.</summary>
    private static async Task<string> ViewAsync(InvoicedReport report, string show = InvoicedShow.NotInvoiced)
    {
        var services = new ServiceCollection().AddSingleton<Text>().AddLogging().BuildServiceProvider();
        await using var _ = services;
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = Text.Culture("en");
        return WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<InvoicedTimeView>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(InvoicedTimeView.Report)] = report,
                [nameof(InvoicedTimeView.Show)] = show,
                [nameof(InvoicedTimeView.FileUrl)] = "/file.csv",
            }))).ToHtmlString()));
    }

    [Fact]
    public async Task Each_entry_is_on_a_draft_on_an_invoice_or_not_invoiced()
    {
        var report = await GetAsync(ada);
        Assert.Equal((null, false, 1), (report.Problem, report.More, report.Changed));
        Assert.Equal([
            ("Painting", InvoicedState.NotInvoiced, false, null, null),
            ("Second coat", InvoicedState.Issued, false, "2027-0031 Asunto Oy Koivurinne", "https://invoices.example.com/invoices/31"),
            ("Measuring", InvoicedState.Draft, true, "Draft for Koivurinne", "https://invoices.example.com/invoices/32"),
            ("=Cleaning", InvoicedState.NotInvoiced, false, null, null)],
            report.Rows.Select(r => (r.Entry.Description, r.State, r.Changed, r.Title, r.Url)));
        Assert.Equal([("Club room", 195, 105, 0, 90), ("Yard", 30, 0, 30, 0)], report.Projects.Select(p => (p.Project!.Name, p.Total, p.NotInvoiced, p.Draft, p.Issued)));
        foreach (var (show, count) in new[] { (InvoicedShow.NotInvoiced, 2), (InvoicedShow.Draft, 1), (InvoicedShow.Issued, 1), (InvoicedShow.Changed, 1), (InvoicedShow.All, 4) })
        {
            Assert.Equal(count, report.Visible(show).Count());
        }
        Assert.Equal(InvoicedShow.NotInvoiced, InvoicedShow.Normalize("<b>"));

        // Whole weeks: an entry that was corrected may have been invoiced by another day of its week.
        Assert.Equal(("http://invoicing.example.test/api/suite/invoiced-time?from=2027-02-01&to=2027-02-07", "Bearer token-of-ada"), Assert.Single(apps.Requests));

        var page = await ViewAsync(report, InvoicedShow.All);
        Assert.Contains("href=\"https://invoices.example.com/invoices/31\">2027-0031 Asunto Oy Koivurinne<", page, StringComparison.Ordinal);
        Assert.Contains("Changed after invoicing", page, StringComparison.Ordinal);
        Assert.DoesNotContain("not known", page, StringComparison.OrdinalIgnoreCase);
        page = await ViewAsync(report);
        Assert.Contains("Painting", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Second coat", page, StringComparison.Ordinal);
    }

    /// <summary>The rule that matters most: hours are told to be not invoiced only when Invoicing gave a whole answer.</summary>
    [Fact]
    public async Task Without_a_whole_answer_nothing_is_told_to_be_not_invoiced()
    {
        static string With(string from, string to)
        {
            Assert.Contains(from, InvoicedData.Answer, StringComparison.Ordinal);
            return InvoicedData.Answer.Replace(from, to, StringComparison.Ordinal);
        }
        var person = ConnectedAppsEndpointTests.WithTokens(app, ada);
        var client = await app.SignInAsync(ada);
        async Task UnknownAsync(string problem, string because, ClaimsPrincipal by)
        {
            var report = await GetAsync(ada, by);
            Assert.True(problem == report.Problem, $"{because}: {report.Problem}");
            Assert.Equal(4, report.Rows.Count);
            Assert.All(report.Rows, r => Assert.Equal((InvoicedState.Unknown, false, null, null), (r.State, r.Changed, r.Title, r.Url)));
            Assert.All(InvoicedShow.Choices, c => Assert.Equal(4, report.Visible(c.Value).Count()));
            Assert.All(report.Projects, p => Assert.Equal((0, 0, 0), (p.NotInvoiced, p.Draft, p.Issued)));
            var page = await ViewAsync(report);
            Assert.Contains("It is not known what has been invoiced.", page, StringComparison.Ordinal);
            Assert.Contains("Painting", page, StringComparison.Ordinal);
            Assert.DoesNotContain("Not invoiced", page, StringComparison.Ordinal);
        }

        foreach (var (status, problem) in new[]
        {
            (HttpStatusCode.Unauthorized, "invoiced.sign_in"), (HttpStatusCode.Forbidden, "invoiced.no_access"), (HttpStatusCode.NotFound, "invoiced.unavailable"),
            (HttpStatusCode.MethodNotAllowed, "invoiced.unavailable"), (HttpStatusCode.InternalServerError, "invoiced.unavailable"), (HttpStatusCode.NoContent, "invoiced.unavailable"),
        })
        {
            Answer(InvoicedData.Answer, status);
            await UnknownAsync(problem, status.ToString(), person);
        }

        // More entries than in the answer, also when it has some of them.
        Answer(With("\"more\": false", "\"more\": true"));
        await UnknownAsync("invoiced.too_many", "more", person);

        var second = $"\"entry:{InvoicedData.Entries[1]}\"";
        foreach (var body in new[]
        {
            "", "[]", "null", "<html>", With("\"contract\": 1", "\"contract\": 2"), With("\"app\": \"invoicing\"", "\"app\": \"quotation-calculator\""),
            With("\"more\": false, ", ""), With("\"more\": false", "\"more\": \"no\""), With("\"more\": false", "\"more\": null"), With("\"items\": [", "\"items\": [null, "),
            With("\"items\": [", "\"items\": [\"entry\", "), With("\"items\":", "\"entries\":"), With("\"status\": \"draft\"", "\"status\": \"paid\""), With("\"status\": \"draft\"", "\"status\": 1"),
            With("\"version\": 3", "\"version\": \"3\""), With("\"version\": 3", "\"version\": 0"), With("\"version\": 3", "\"version\": 1e99"), With("\"version\": 3, ", ""),
            With(second, "\"entry:31\""), With(second, second.ToUpperInvariant()), With(second, "null"), With(second, "\"\\ud800\""), With("\"2027-0031 Asunto Oy Koivurinne\"", "\"\\ud800\""),
        })
        {
            Answer(body);
            await UnknownAsync("invoiced.unavailable", body, person);
        }

        apps.Answers.Remove(FakeApps.InvoicingUrl);
        await UnknownAsync("invoiced.unavailable", "down", person);

        // A session without tokens, such as after a password. The file tells the same.
        var asked = apps.Requests.Count;
        await UnknownAsync("invoiced.sign_in", "no token", Auth.AccountService.Principal(ada));
        var file = await client.GetStringAsync($"/reports/invoiced-time.csv?from={InvoicedData.From}&to={InvoicedData.To}&show=not-invoiced");
        Assert.Equal(4, file.Split("Not known").Length - 1);
        Assert.DoesNotContain("Not invoiced", file, StringComparison.Ordinal);
        Assert.Equal(asked, apps.Requests.Count);
    }

    [Fact]
    public async Task Texts_and_links_of_the_answer_are_not_trusted()
    {
        Answer(InvoicedData.Answer.Replace("2027-0031 Asunto Oy Koivurinne", "<script>alert(1)</script>", StringComparison.Ordinal)
            .Replace("https://invoices.example.com/invoices/31", "javascript:alert(1)", StringComparison.Ordinal)
            .Replace("\"title\": \"Draft for Koivurinne\"", $"\"title\": \"{new string('x', 201)}\"", StringComparison.Ordinal));
        var report = await GetAsync(ada);
        Assert.Equal((InvoicedState.Issued, "<script>alert(1)</script>", null), (report.Rows[1].State, report.Rows[1].Title, report.Rows[1].Url));
        Assert.Equal((InvoicedState.Draft, null, "https://invoices.example.com/invoices/32"), (report.Rows[2].State, report.Rows[2].Title, report.Rows[2].Url));
        Assert.DoesNotContain("javascript:", await ViewAsync(report, InvoicedShow.All), StringComparison.Ordinal);

        // Told twice, the issued invoice counts. An invoice without details is still an invoice.
        var first = $"\"entry:{InvoicedData.Entries[0]}\"";
        Answer($$"""{"contract": 1, "app": "invoicing", "name": "I", "more": false, "items": [{"entry": {{first}}, "version": 1, "status": "issued"}, {"entry": {{first}}, "version": 1, "status": "draft", "invoice": null}]}""");
        Assert.Equal([InvoicedState.Issued, InvoicedState.NotInvoiced, InvoicedState.NotInvoiced, InvoicedState.NotInvoiced], (await GetAsync(ada)).Rows.Select(r => r.State));
    }

    [Fact]
    public async Task The_longest_answer_of_the_contract_fits_and_a_longer_one_is_not_trusted()
    {
        static string Long(int count) => $$"""
            {"contract": 1, "app": "invoicing", "name": "Invoicing", "more": false, "items": [{{string.Join(',', Enumerable.Range(1, count).Select(n =>
                $$$"""{"entry": "entry:{{{(n == count ? InvoicedData.Entries[0] : Guid.NewGuid())}}}", "version": 1, "status": "issued", "invoice": {"id": "invoice:{{{n}}}", "title": "2027-{{{n}}} {{{new string('a', 100)}}}", "url": "https://invoices.example.com/invoices/{{{n}}}"}}"""))}}]}
            """;
        Answer(Long(SuiteInvoicedTime.MaxEntries));
        var report = await GetAsync(ada);
        Assert.Equal((null, InvoicedState.Issued), (report.Problem, report.Rows[0].State));
        Answer(Long(SuiteInvoicedTime.MaxEntries + 1));
        Assert.Equal("invoiced.unavailable", (await GetAsync(ada)).Problem);
    }

    [Fact]
    public async Task Supervisors_see_their_own_teams_and_employees_nothing()
    {
        var eero = await app.UserAsync("Emma");
        var report = await GetAsync(sanna);
        Assert.Equal(["Painting", "Second coat", "Measuring"], report.Rows.Select(r => r.Entry.Description));
        await RefusedAsync("forbidden", () => GetAsync(eero));
        // Without hours there is nothing to ask.
        var asked = apps.Requests.Count;
        var vera = await app.UserAsync("Vera", UserRole.Supervisor);
        report = await GetAsync(vera);
        Assert.Equal((0, null), (report.Rows.Count, report.Problem));
        Assert.Equal(asked, apps.Requests.Count);

        const string File = $"/reports/invoiced-time.csv?from={InvoicedData.From}&to={InvoicedData.To}&show=all";
        var lead = await app.SignInAsync(sanna);
        var page = await lead.GetStringAsync("/approvals");
        Assert.Contains("href=\"/invoiced-time\"", page, StringComparison.Ordinal);
        Assert.Contains("You see the hours of the teams you lead.", await lead.GetStringAsync("/invoiced-time"), StringComparison.Ordinal);
        Assert.DoesNotContain("Olli", await lead.GetStringAsync(File), StringComparison.Ordinal);
        Assert.Contains("Olli", await (await app.SignInAsync(ada)).GetStringAsync(File), StringComparison.Ordinal);

        var employee = await app.SignInAsync(eero);
        Assert.DoesNotContain("/invoiced-time", await employee.GetStringAsync("/"), StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.OK, (await employee.GetAsync("/invoiced-time")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync(File)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await app.Client().GetAsync(File)).StatusCode);
    }

    [Fact]
    public async Task The_file_has_what_is_chosen_to_be_shown()
    {
        var report = await GetAsync(ada);
        static string Csv(IEnumerable<InvoicedRow> rows, string language) => Encoding.UTF8.GetString(Reports.WeekReport.Csv(rows, language)).TrimStart('\uFEFF');
        Assert.Equal("""
            Date,Person,Customer,Project,Code,Description,Duration,Hours,Invoicing,Changed after invoicing,Invoice
            2027-02-03,Eero Employee,Asunto Oy Koivurinne,Club room,CLUB,Second coat,1:30,1.50,Invoiced,No,2027-0031 Asunto Oy Koivurinne

            """.ReplaceLineEndings("\r\n"), Csv(report.Visible(InvoicedShow.Issued), "en"));
        Assert.Equal(["2027-02-02;Eero Employee;Asunto Oy Koivurinne;Club room;CLUB;Painting;1:00;1,00;Laskuttamatta;;", "2027-02-05;Olli Other;Asunto Oy Koivurinne;Club room;CLUB;'=Cleaning;0:45;0,75;Laskuttamatta;;"],
            Csv(report.Visible(InvoicedShow.NotInvoiced), "fi").Split("\r\n")[1..3]);
    }

    [Fact]
    public async Task The_period_is_checked()
    {
        foreach (var (from, to) in new[] { ("2027-02-02", "2027-02-01"), ("2027-01-01", "2027-07-04"), ("9999-12-01", "9999-12-31") })
        {
            await RefusedAsync("period", () => GetAsync(ada, from: DateOnly.Parse(from, CultureInfo.InvariantCulture), to: DateOnly.Parse(to, CultureInfo.InvariantCulture)));
        }
        Assert.Empty(apps.Requests);
        Assert.Equal(4, (await GetAsync(ada, from: new(2027, 1, 1), to: new(2027, 7, 3))).Rows.Count);
        // Whole weeks of the longest period are still within the contract.
        var asked = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(Assert.Single(apps.Requests).Url).Query);
        Assert.True(DateOnly.Parse(asked["to"]!, CultureInfo.InvariantCulture).DayNumber - DateOnly.Parse(asked["from"]!, CultureInfo.InvariantCulture).DayNumber < SuiteTime.MaxDays);

        var client = await app.SignInAsync(ada);
        Assert.Contains("Check the days", await client.GetStringAsync("/invoiced-time?from=x"), StringComparison.Ordinal);
        Assert.Contains("value=\"2027-01-01\"", await client.GetStringAsync("/invoiced-time"), StringComparison.Ordinal);
        Assert.Contains("value=\"2027-02-10\"", await client.GetStringAsync("/invoiced-time"), StringComparison.Ordinal);
        foreach (var bad in new[] { "", "?from=2027-02-01", "?from=x&to=2027-02-01", "?from=2027-02-02&to=2027-02-01" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/reports/invoiced-time.csv" + bad)).StatusCode);
        }
    }

    [Fact]
    public async Task Nothing_of_the_answer_is_stored()
    {
        async Task<string> EverythingAsync()
        {
            await using var db = await app.DbAsync();
            return JsonSerializer.Serialize(new
            {
                Entries = await db.TimeEntries.AsNoTracking().OrderBy(e => e.Id).ToListAsync(),
                Weeks = await db.WeekSheets.AsNoTracking().OrderBy(s => s.Id).ToListAsync(),
                Projects = await db.Projects.AsNoTracking().OrderBy(p => p.Id).ToListAsync(),
                Customers = await db.Customers.AsNoTracking().ToListAsync(),
                Audit = await db.AuditEntries.AsNoTracking().ToListAsync(),
            });
        }
        var before = await EverythingAsync();
        Assert.Equal(1, (await GetAsync(ada)).Changed);
        Assert.Equal(before, await EverythingAsync());
    }

    [Fact]
    public async Task Without_the_setting_there_is_no_page()
    {
        var settings = FakeApps.Settings(localLogin: true);
        settings.Remove("SUITE_INVOICED_TIME_URL");
        await using var without = await WebApp.StartAsync(provider, settings, apps.AddTo);
        var admin = await without.UserAsync("Ada", UserRole.Admin);
        await RefusedAsync("not_found", () => without.Services.GetRequiredService<SuiteInvoicedTime>().GetAsync(Auth.AccountService.Principal(admin), Actor.For(admin), Period.From, Period.To, "en"));
        var client = await without.SignInAsync(admin);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/invoiced-time")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/reports/invoiced-time.csv?from={InvoicedData.From}&to={InvoicedData.To}")).StatusCode);
        Assert.DoesNotContain("/invoiced-time", await client.GetStringAsync("/approvals"), StringComparison.Ordinal);
        Assert.Empty(apps.Requests);

        // The setting alone keeps the person's tokens for the call.
        var alone = SuiteSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(FakeOidcProvider.Settings(localLogin: true).Where(s => s.Key != "SUITE_URL")
            .Append(new("SUITE_INVOICED_TIME_URL", FakeApps.InvoicingUrl + "/")).ToDictionary(s => s.Key, s => (string?)s.Value)).Build());
        Assert.Equal((true, true, FakeApps.InvoicingUrl), (alone.InvoicedTimeEnabled, alone.KeepsTokens, alone.InvoicedTimeUrl));
    }

    [Fact]
    public async Task An_entry_moved_to_another_day_of_its_week_is_still_known_to_be_invoiced()
    {
        // Invoiced by Wednesday, and corrected to Tuesday after that. Asking for Tuesday only must not show it as not invoiced.
        await using (var db = await app.DbAsync())
        {
            await db.WeekSheets.ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, WeekStatus.Returned));
            await db.TimeEntries.Where(e => e.Uid == InvoicedData.Entries[1]).ExecuteUpdateAsync(s => s.SetProperty(e => e.WorkDate, new DateOnly(2027, 2, 2)).SetProperty(e => e.Version, 4));
            await db.WeekSheets.ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, WeekStatus.Approved));
        }
        var tuesday = new DateOnly(2027, 2, 2);
        var report = await GetAsync(ada, from: tuesday, to: tuesday);
        Assert.Equal([("Painting", InvoicedState.NotInvoiced, false), ("Second coat", InvoicedState.Issued, true)], report.Rows.Select(r => (r.Entry.Description, r.State, r.Changed)));
        Assert.Contains(apps.Requests, r => r.Url.EndsWith($"?from={SuiteApi.Day(IsoWeek.Of(tuesday).Monday)}&to=2027-02-07", StringComparison.Ordinal));
    }
}
