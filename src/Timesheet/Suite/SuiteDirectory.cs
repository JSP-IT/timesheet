using System.Security.Claims;
using System.Text.Json;

namespace Timesheet.Suite;

/// <summary>
/// A customer that another app of the suite knows. Without <paramref name="SourceApp"/> only the details are known, not
/// the record they are from.
/// </summary>
public sealed record DirectoryCustomer(string Name, string BusinessId, string? SourceApp, string? SourceName, string? Url, string? Id = null);

/// <summary>The customers that one app gave, with the app's name in the language of the search.</summary>
public sealed record DirectoryApp(string App, string Name, IReadOnlyList<DirectoryCustomer> Customers);

/// <summary>The customers found, by app, and the key of the message that tells what is missing.</summary>
public sealed record DirectoryResult(IReadOnlyList<DirectoryApp> Apps, string? Problem = null);

/// <summary>
/// Looks customers up in the apps at SUITE_DIRECTORY_URL (Customer Management, Quotation Calculator, Contract Reminder;
/// integration contract 1), so that a customer is not typed twice. The apps are asked at the same time, and one that
/// does not answer never hides the others.
/// </summary>
public sealed class SuiteDirectory(SuiteSettings suite, SuiteCalls calls)
{
    public const string HttpClientName = "suite-directory";
    public const int MaxQuery = 100;

    private const int MaxResults = 20;

    public bool Enabled => suite.DirectoryEnabled;

    public async Task<DirectoryResult> SearchAsync(ClaimsPrincipal user, string query, string language, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(query);
        query = query.Trim();
        if (!Enabled || query.Length is 0 or > MaxQuery)
        {
            return new([]);
        }
        var answers = await Task.WhenAll(suite.DirectoryUrls.Select(url =>
            calls.GetAsync(user, HttpClientName, $"{url}/api/suite/directory?q={Uri.EscapeDataString(query)}&limit={MaxResults}", language, Parse, ct)));
        var found = answers.Select(a => a.Value).OfType<DirectoryApp>().ToList();
        // An app where the person has no role is left out without a word, when another one answers.
        var problems = answers.Select(a => a.Problem).OfType<SuiteCallProblem>().Where(p => found.Count == 0 || p != SuiteCallProblem.NoAccess).ToList();
        return new(found, problems.Count == 0 ? null
            : found.Count > 0 ? "directory.partial"
            : problems.Contains(SuiteCallProblem.SignIn) ? "directory.sign_in"
            : problems.Contains(SuiteCallProblem.Unavailable) ? "directory.unavailable" : "directory.no_access");
    }

    /// <summary>The entries that fit the contract and this app's own form, or null when the answer is something else.</summary>
    internal static DirectoryApp? Parse(JsonElement root) =>
        SuiteCalls.Items(root, MaxResults) is not var (app, source, items) ? null
        : new(app, source, [.. from item in items
                               let id = SuiteCalls.Line(item, "id", 80)
                               let name = SuiteCalls.Line(item, "name", 200)
                               where SuiteIds.IsId(id) && name is { Length: > 0 }
                               select new DirectoryCustomer(name, SuiteCalls.Line(item, "businessId", 50) ?? "", app, source, SuiteCalls.Url(item), id)]);
}
