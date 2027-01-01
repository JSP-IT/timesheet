using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;

namespace Timesheet.Suite;

/// <summary>Why another app gave no answer.</summary>
public enum SuiteCallProblem
{
    /// <summary>The person must sign in again through single sign-on.</summary>
    SignIn,

    /// <summary>The person has no role in the other app.</summary>
    NoAccess,

    /// <summary>The app does not answer, does not offer this yet, or answered something else.</summary>
    Unavailable,
}

/// <summary>What another app answered, or the reason why it did not.</summary>
public sealed record SuiteAnswer<T>(T? Value, SuiteCallProblem? Problem = null)
    where T : class;

/// <summary>
/// Reads from the other apps of the suite, from the server and with the person's own token (integration contract 1).
/// An answer is untrusted: the caller's reader takes only what fits.
/// </summary>
public sealed partial class SuiteCalls(SuiteTokenStore tokens, IHttpClientFactory httpClients, ILogger<SuiteCalls> logger)
{
    private const int MaxResponseBytes = 256 * 1024;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>Asks one address. <paramref name="read"/> gives null for an answer that does not follow the contract.</summary>
    public Task<SuiteAnswer<T>> GetAsync<T>(ClaimsPrincipal user, string clientName, string url, string language, Func<JsonElement, T?> read, CancellationToken ct)
        where T : class => GetAsync(user, clientName, url, language, read, MaxResponseBytes, ct);

    /// <inheritdoc cref="GetAsync{T}(ClaimsPrincipal, string, string, string, Func{JsonElement, T}, CancellationToken)"/>
    /// <remarks>For an answer that may be longer than usual: one of more than <paramref name="maxBytes"/> is not read.</remarks>
    public async Task<SuiteAnswer<T>> GetAsync<T>(ClaimsPrincipal user, string clientName, string url, string language, Func<JsonElement, T?> read, int maxBytes, CancellationToken ct)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(read);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            if (await tokens.AccessTokenAsync(user, timeout.Token) is not { } token)
            {
                return new(null, SuiteCallProblem.SignIn);
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(language));
            using var response = await httpClients.CreateClient(clientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    await response.Content.LoadIntoBufferAsync(maxBytes, timeout.Token);
                    using (var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token)))
                    {
                        return read(body.RootElement) is { } answer ? new(answer) : Unavailable<T>(clientName, "unexpected answer");
                    }
                case HttpStatusCode.Unauthorized:
                    return new(null, SuiteCallProblem.SignIn);
                case HttpStatusCode.Forbidden:
                    return new(null, SuiteCallProblem.NoAccess);
                default:
                    return Unavailable<T>(clientName, ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }
        }
        // InvalidOperationException: a text in the answer that is not valid Unicode.
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Unavailable<T>(clientName, e.GetType().Name);
        }
    }

    /// <summary>The app and the items of an answer of contract 1, or null for something else.</summary>
    internal static (string App, string Name, List<JsonElement> Items)? Items(JsonElement root, int max) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("contract", out var contract) && contract.ValueKind == JsonValueKind.Number && contract.GetDouble() == 1
        && Line(root, "app", 40) is { } app && SuiteIds.IsApp(app) && Line(root, "name", 200) is { Length: > 0 } name
        && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            ? (app, name, [.. items.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object).Take(max)])
            : null;

    /// <summary>A text of one line, or null when it is missing, too long or something else.</summary>
    internal static string? Line(JsonElement of, string name, int max) =>
        of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && SuiteBarClient.Clean(value.GetString()!) is { } text && text.Length <= max ? text : null;

    /// <summary>An http or https address, or null.</summary>
    internal static string? Url(JsonElement of) => Line(of, "url", 500) is { } url && SuiteExportData.IsHttpUrl(url) ? url : null;

    private SuiteAnswer<T> Unavailable<T>(string clientName, string reason)
        where T : class
    {
        LogUnavailable(logger, clientName, reason);
        return new(null, SuiteCallProblem.Unavailable);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Another app did not answer {Client}: {Reason}")]
    private static partial void LogUnavailable(ILogger logger, string client, string reason);
}
