using System.Security.Claims;
using System.Text.Json;
using Timesheet.Core;

namespace Timesheet.Suite;

/// <summary>Days in a row that a person is away, as Staff Manager told. Never the type or the reason: it does not tell them.</summary>
public sealed record DaysAway(DateOnly From, DateOnly To, string? Url)
{
    public bool Has(DateOnly day) => day >= From && day <= To;
}

/// <summary>The approved absences of a week. With a problem, the key of the message that tells it, they are not known.</summary>
public sealed record WeekAbsences(IReadOnlyList<DaysAway> Days, string? Problem = null)
{
    public bool IsAway(DateOnly day) => Days.Any(d => d.Has(day));
}

/// <summary>
/// Asks Staff Manager at SUITE_ABSENCES_URL which days of a week a person is away (integration contract 1), with the
/// token of the one who looks at the week. They are shown and never counted: an absence is not hours. Nothing is stored.
/// </summary>
public sealed class SuiteAbsences(SuiteSettings suite, SuiteCalls calls)
{
    /// <summary>The app that owns the absences.</summary>
    public const string App = "staff-manager";

    public const string HttpClientName = "suite-absences";

    /// <summary>Staff Manager has no such person, or does not show the person's absences to the one who asks. It does not tell which.</summary>
    private const string Hidden = "absences.hidden";

    public bool Enabled => suite.AbsencesEnabled;

    /// <summary>The absences of the person with the email address, or of the one who asks when it is null.</summary>
    public async Task<WeekAbsences> GetAsync(ClaimsPrincipal user, string? email, IsoWeek week, string language, CancellationToken ct = default)
    {
        if (!Enabled)
        {
            throw new InvalidOperationException("SUITE_ABSENCES_URL is not set.");
        }
        var url = $"{suite.AbsencesUrl}/api/suite/absences?from={SuiteApi.Day(week.Monday)}&to={SuiteApi.Day(week.Sunday)}"
            + (email is null ? "" : $"&email={Uri.EscapeDataString(email)}");
        var answer = await calls.GetAsync(user, HttpClientName, url, language, root => Parse(root, week), ct);
        return answer.Problem switch
        {
            SuiteCallProblem.SignIn => new([], "absences.sign_in"),
            SuiteCallProblem.NoAccess => new([], "absences.no_access"),
            SuiteCallProblem.Unavailable => new([], "absences.unavailable"),
            _ when email is null && answer.Value!.Problem == Hidden => new([], "absences.not_listed"),
            _ => answer.Value!,
        };
    }

    /// <summary>
    /// The days in their order, or null when any part of the answer does not follow the contract: without one of them the
    /// person would seem to be at work. Only the link may be missing.
    /// </summary>
    internal static WeekAbsences? Parse(JsonElement root, IsoWeek week)
    {
        // A day can be in one absence at most, so there are no more of them than days.
        if (SuiteCalls.Items(root, int.MaxValue) is not (App, _, var items) || items.Count > week.Days.Count() || items.Count != root.GetProperty("items").GetArrayLength()
            || SuiteCalls.Line(root, "from", 10) != SuiteApi.Day(week.Monday) || SuiteCalls.Line(root, "to", 10) != SuiteApi.Day(week.Sunday)
            || !root.TryGetProperty("person", out var person))
        {
            return null;
        }
        if (person.ValueKind == JsonValueKind.Null)
        {
            return items.Count == 0 ? new([], Hidden) : null;
        }
        if (!SuiteIds.IsId(SuiteCalls.Line(root, "person", 80)))
        {
            return null;
        }
        var days = new List<DaysAway>();
        foreach (var item in items)
        {
            if (!SuiteApi.TryGetDay(SuiteCalls.Line(item, "from", 10), out var from) || !SuiteApi.TryGetDay(SuiteCalls.Line(item, "to", 10), out var to)
                || to < from || from < week.Monday || to > week.Sunday)
            {
                return null;
            }
            days.Add(new(from, to, SuiteCalls.Url(item)));
        }
        return new([.. days.OrderBy(d => d.From)]);
    }
}
