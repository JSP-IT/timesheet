using System.Globalization;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Timesheet.Components.Shared;
using Timesheet.Core;
using Timesheet.Domain;
using Timesheet.Localization;
using Timesheet.Suite;

namespace Timesheet.Tests;

/// <summary>The days that a person is away, as Staff Manager tells them for the week of Monday 8 February 2027.</summary>
public sealed class WeekAbsencesTests : IAsyncLifetime
{
    public const string Answer = """
        {"contract": 1, "app": "staff-manager", "name": "Staff Manager", "from": "2027-02-08", "to": "2027-02-14", "person": "employee:7", "items": [
          {"id": "absence:12", "from": "2027-02-11", "to": "2027-02-14", "url": "https://people.example.com/absences", "type": "Sick leave", "note": "Secret"},
          {"id": "absence:9", "from": "2027-02-08", "to": "2027-02-08", "url": "javascript:alert(1)"}]}
        """;

    public const string Nobody = """{"contract": 1, "app": "staff-manager", "name": "Staff Manager", "from": "2027-02-08", "to": "2027-02-14", "person": null, "items": []}""";

    private static readonly IsoWeek Week = IsoWeek.Of(new(2027, 2, 10));

    private readonly FakeOidcProvider provider = new();
    private readonly FakeApps apps = new();
    private WebApp app = null!;
    private User eero = null!;

    public async ValueTask InitializeAsync()
    {
        app = await WebApp.StartAsync(provider, FakeApps.Settings(localLogin: true), apps.AddTo);
        eero = await app.UserAsync("Eero");
        Tell(Answer);
    }

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        apps.Dispose();
        provider.Dispose();
    }

    private void Tell(string body, HttpStatusCode status = HttpStatusCode.OK) => apps.Answers[FakeApps.StaffUrl] = (status, body);

    private Task<WeekAbsences> GetAsync(string? email = null, ClaimsPrincipal? by = null) =>
        app.Services.GetRequiredService<SuiteAbsences>().GetAsync(by ?? ConnectedAppsEndpointTests.WithTokens(app, eero), email, Week, "en");

    private static async Task<string> ViewAsync(WeekAbsences? absences, params DateOnly[] recorded)
    {
        await using var services = new ServiceCollection().AddSingleton<Text>().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = Text.Culture("en");
        return WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<WeekAbsencesView>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(WeekAbsencesView.Absences)] = absences,
                [nameof(WeekAbsencesView.Recorded)] = recorded,
            }))).ToHtmlString()));
    }

    [Fact]
    public async Task The_days_are_shown_without_anything_else_and_hours_on_them_are_told()
    {
        var absences = await GetAsync();
        Assert.Null(absences.Problem);
        Assert.Equal([new DaysAway(new(2027, 2, 8), new(2027, 2, 8), null), new DaysAway(new(2027, 2, 11), new(2027, 2, 14), "https://people.example.com/absences")], absences.Days);
        Assert.Equal([true, false, false, true, true, true, true], Week.Days.Select(absences.IsAway));
        Assert.Equal(("http://staff.example.test/api/suite/absences?from=2027-02-08&to=2027-02-14", "Bearer token-of-ada"), Assert.Single(apps.Requests));

        var page = await ViewAsync(absences, new(2027, 2, 9), new(2027, 2, 11), new(2027, 2, 11));
        Assert.Contains("Mon 8 Feb", page, StringComparison.Ordinal);
        Assert.Contains("href=\"https://people.example.com/absences\">Thu 11 Feb – Sun 14 Feb<", page, StringComparison.Ordinal);
        Assert.Contains("Hours have also been recorded on a day of absence: Thu 11 Feb.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Sick", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", page, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript", page, StringComparison.Ordinal);
        Assert.DoesNotContain("recorded on a day", await ViewAsync(absences, new DateOnly(2027, 2, 9)), StringComparison.Ordinal);
        Assert.Contains("Looking up absences", await ViewAsync(null), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_person_is_asked_by_email_and_a_hidden_one_is_told()
    {
        await GetAsync("maija+work@example.com");
        Assert.EndsWith("&email=maija%2Bwork%40example.com", Assert.Single(apps.Requests).Url, StringComparison.Ordinal);
        Tell(Nobody);
        Assert.Equal("absences.hidden", (await GetAsync("maija@example.com")).Problem);
        Assert.Equal("absences.not_listed", (await GetAsync()).Problem);
        // No absences is another thing than not known.
        Tell(Nobody.Replace("null", "\"employee:7\"", StringComparison.Ordinal));
        var none = await GetAsync();
        Assert.Null(none.Problem);
        Assert.Empty(none.Days);
        Assert.Contains("No approved absences this week.", await ViewAsync(none), StringComparison.Ordinal);
    }

    /// <summary>The rule that matters most: a person is never shown as being at work when it is not known.</summary>
    [Fact]
    public async Task Without_a_whole_answer_the_absences_are_not_known()
    {
        static string With(string from, string to)
        {
            Assert.Contains(from, Answer, StringComparison.Ordinal);
            return Answer.Replace(from, to, StringComparison.Ordinal);
        }
        async Task UnknownAsync(string problem, string because, ClaimsPrincipal? by = null)
        {
            var absences = await GetAsync(by: by);
            Assert.True(problem == absences.Problem, $"{because}: {absences.Problem}");
            Assert.Empty(absences.Days);
            var page = await ViewAsync(absences);
            Assert.Contains("Absences are not known", page, StringComparison.Ordinal);
            Assert.Contains("Staff Manager", page, StringComparison.Ordinal);
            Assert.DoesNotContain("No approved absences", page, StringComparison.Ordinal);
        }

        foreach (var (status, problem) in new[]
        {
            (HttpStatusCode.Unauthorized, "absences.sign_in"), (HttpStatusCode.Forbidden, "absences.no_access"), (HttpStatusCode.NotFound, "absences.unavailable"),
            (HttpStatusCode.InternalServerError, "absences.unavailable"), (HttpStatusCode.NoContent, "absences.unavailable"),
        })
        {
            Tell(Answer, status);
            await UnknownAsync(problem, status.ToString());
        }
        foreach (var body in new[]
        {
            "", "[]", "<html>", With("\"contract\": 1", "\"contract\": 2"), With("staff-manager", "timesheet"), With("\"from\": \"2027-02-08\", \"to\": \"2027-02-14\"", "\"from\": \"2027-02-01\", \"to\": \"2027-02-07\""),
            With("\"person\": \"employee:7\", ", ""), With("\"employee:7\"", "null"), With("\"employee:7\"", "7"), With("\"items\": [", "\"items\": [null, "), With("\"items\":", "\"days\":"),
            With("2027-02-11", "2027-02-31"), With("2027-02-11", "2027-02-15"), With("\"from\": \"2027-02-11\", ", ""), With("2027-02-11", "2027-02-07"),
        })
        {
            Tell(body);
            await UnknownAsync("absences.unavailable", body);
        }
        apps.Answers.Remove(FakeApps.StaffUrl);
        await UnknownAsync("absences.unavailable", "down");
        // A session without tokens, such as after a password.
        await UnknownAsync("absences.sign_in", "password", new ClaimsPrincipal(new ClaimsIdentity("password")));
    }
}
