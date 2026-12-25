using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;

namespace Timesheet.Suite;

/// <summary>A customer that another app of the suite knows.</summary>
public sealed record DirectoryCustomer(string Name, string BusinessId, string SourceApp, string SourceName, string? Url);

/// <summary>The customers found, or the key of the message that tells why there is no answer.</summary>
public sealed record DirectoryResult(IReadOnlyList<DirectoryCustomer> Customers, string? Problem = null);

/// <summary>
/// Looks customers up in the app at SUITE_DIRECTORY_URL (Quotation Calculator or Contract Reminder; integration
/// contract 1), so that a customer is not typed twice. The call is made from the server with the person's own token,
/// and the answer is untrusted: entries that do not fit are left out.
/// </summary>
public sealed partial class SuiteDirectory(SuiteSettings suite, SuiteTokenStore tokens, IHttpClientFactory httpClients, ILogger<SuiteDirectory> logger)
{
    public const string HttpClientName = "suite-directory";
    public const int MaxQuery = 100;

    private const int MaxResults = 20;
    private const int MaxResponseBytes = 256 * 1024;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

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
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            if (await tokens.AccessTokenAsync(user, timeout.Token) is not { } token)
            {
                return new([], "directory.sign_in");
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{suite.DirectoryUrl}/api/suite/directory?q={Uri.EscapeDataString(query)}&limit={MaxResults}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(language));
            using var response = await httpClients.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
                    using (var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token)))
                    {
                        return Parse(body.RootElement) is { } customers ? new(customers) : Unavailable("unexpected answer");
                    }
                case HttpStatusCode.Unauthorized:
                    return new([], "directory.sign_in");
                case HttpStatusCode.Forbidden:
                    return new([], "directory.no_access");
                default:
                    return Unavailable(((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Unavailable(e.GetType().Name);
        }
    }

    /// <summary>The entries that fit the contract and this app's own form, or null when the answer is something else.</summary>
    internal static List<DirectoryCustomer>? Parse(JsonElement root)
    {
        static string? Line(JsonElement of, string name, int max) =>
            of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && SuiteBarClient.Clean(value.GetString()!) is { } text && text.Length <= max ? text : null;

        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("contract", out var contract) || contract.ValueKind != JsonValueKind.Number || contract.GetDouble() != 1
            || Line(root, "app", 40) is not { Length: > 0 } app || Line(root, "name", 200) is not { Length: > 0 } source
            || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var found = new List<DirectoryCustomer>();
        foreach (var item in items.EnumerateArray().Take(MaxResults))
        {
            if (item.ValueKind == JsonValueKind.Object && Line(item, "name", 200) is { Length: > 0 } name)
            {
                var url = Line(item, "url", 500);
                found.Add(new(name, Line(item, "businessId", 50) ?? "", app, source, SuiteExportData.IsHttpUrl(url) ? url : null));
            }
        }
        return found;
    }

    private DirectoryResult Unavailable(string reason)
    {
        LogUnavailable(logger, reason);
        return new([], "directory.unavailable");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Customers could not be looked up in the other app: {Reason}")]
    private static partial void LogUnavailable(ILogger logger, string reason);
}
