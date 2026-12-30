using System.Security.Claims;
using System.Text.Json;

namespace Timesheet.Suite;

/// <summary>A project of Project Management, with what this app needs of it. Prices are left there.</summary>
public sealed record SuiteProject(string Id, string Name, string? Code, bool Billable, string? Url, DirectoryCustomer? Customer);

/// <summary>The projects found, or the key of the message that tells why there is no answer.</summary>
public sealed record ProjectsResult(IReadOnlyList<SuiteProject> Projects, string? Problem = null);

/// <summary>
/// Looks projects up in Project Management at SUITE_PROJECTS_URL (integration contract 1), so that an administrator can
/// link a project of this app to one there or take a new one from there.
/// </summary>
public sealed class SuiteProjects(SuiteSettings suite, SuiteCalls calls)
{
    /// <summary>The app that owns the projects. Only its ids are accepted.</summary>
    public const string App = "project-management";

    public const string HttpClientName = "suite-projects";
    public const int MaxQuery = 100;

    private const int MaxResults = 20;

    public bool Enabled => suite.ProjectsEnabled;

    public async Task<ProjectsResult> SearchAsync(ClaimsPrincipal user, string query, string language, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(query);
        query = query.Trim();
        if (!Enabled || query.Length > MaxQuery)
        {
            return new([]);
        }
        var url = $"{suite.ProjectsUrl}/api/suite/projects?q={Uri.EscapeDataString(query)}&limit={MaxResults}";
        var answer = await calls.GetAsync(user, HttpClientName, url, language, root => Parse(root, language), ct);
        return new(answer.Value ?? [], answer.Problem switch
        {
            null => null,
            SuiteCallProblem.SignIn => "directory.sign_in",
            SuiteCallProblem.NoAccess => "projects.no_access",
            _ => "projects.unavailable",
        });
    }

    /// <summary>The projects that fit the contract, or null when the answer is something else.</summary>
    internal static List<SuiteProject>? Parse(JsonElement root, string language)
    {
        if (SuiteCalls.Items(root, MaxResults) is not (App, _, var items))
        {
            return null;
        }
        return [.. from item in items
                   let id = SuiteCalls.Line(item, "id", 80)
                   let name = SuiteCalls.Line(item, "name", 200)
                   where SuiteIds.IsId(id) && name is { Length: > 0 }
                   select new SuiteProject(id, name, SuiteCalls.Line(item, "code", 30) is { Length: > 0 } code ? code : null,
                       item.TryGetProperty("billable", out var billable) && billable.ValueKind == JsonValueKind.True, SuiteCalls.Url(item), Customer(item, language))];
    }

    private static DirectoryCustomer? Customer(JsonElement project, string language)
    {
        if (!project.TryGetProperty("customer", out var customer) || customer.ValueKind != JsonValueKind.Object || SuiteCalls.Line(customer, "name", 200) is not { Length: > 0 } name)
        {
            return null;
        }
        var businessId = SuiteCalls.Line(customer, "businessId", 50) ?? "";
        // A customer that was typed in Project Management has no record of its own anywhere.
        return SuiteCalls.Line(customer, "app", 40) is { } app && SuiteIds.IsApp(app) && SuiteCalls.Line(customer, "id", 80) is { } id && SuiteIds.IsId(id)
            ? new(name, businessId, app, SuiteApps.Name(app, language), null, id)
            : new(name, businessId, null, null, null);
    }
}
