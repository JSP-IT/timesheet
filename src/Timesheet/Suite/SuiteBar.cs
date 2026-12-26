using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Diagnostics;
using Timesheet.Auth;
using Timesheet.Localization;

namespace Timesheet.Suite;

/// <summary>An administrators' message of the suite dashboard, checked: shown as a banner under the top bar.</summary>
/// <param name="Id">The message's id at the dashboard, a positive number.</param>
/// <param name="Severity"><c>info</c> or <c>warning</c>.</param>
/// <param name="Text">Plain text on one line, 1–500 characters; always shown escaped.</param>
/// <param name="Link">An http or https address for "Read more", or null.</param>
public sealed record SuiteBarMessage(long Id, string Severity, string Text, string? Link);

/// <summary>What the suite bar shows: the bell's count and link, and the messages. Checked and cleaned.</summary>
public sealed record SuiteBarAnswer(int Unread, string UnreadText, bool Complete, string PanelUrl, IReadOnlyList<SuiteBarMessage> Messages)
{
    /// <summary>The language the person has chosen in the suite, <c>fi</c> or <c>en</c>; null and left out when not known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Language { get; init; }

    /// <summary>The number on the badge: <c>99+</c> above 99.</summary>
    [JsonIgnore]
    public string Badge => Unread > 99 ? "99+" : Unread.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The suite bar of JSP-IT Business Suite (integration contract 1): the person's number of unread notifications and the
/// administrators' messages, from the dashboard's <c>GET /api/suite-bar</c>, called from the server with the person's
/// own access token, which never leaves the server. The bar exists only with SUITE_URL and single sign-on, and only for
/// a session with stored tokens; on any failure (no token, a refused refresh, the dashboard down, slow or answering
/// something unexpected) there is simply no bar. Answers are kept for a minute per session, so a busy page does not
/// call the dashboard again and again.
/// </summary>
public sealed partial class SuiteBarClient(SuiteSettings suite, SuiteTokenStore tokens, IHttpClientFactory httpClients, TimeProvider clock,
    ILogger<SuiteBarClient> logger)
{
    /// <summary>The named HTTP client for calls to the dashboard.</summary>
    public const string HttpClientName = "suite-bar";

    /// <summary>The app's own endpoint for the page; the dismissal is under it.</summary>
    public const string Path = "/suite-bar";

    /// <summary>The dashboard's endpoint.</summary>
    public const string DashboardPath = "/api/suite-bar";

    public const int MaxMessages = 10;
    public const int MaxText = 500;
    public const int MaxUnreadText = 40;
    public const int MaxUrl = 2000;

    /// <summary>The time limit of one call to the dashboard, the access token included.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>How long an answer is kept per session and language.</summary>
    public static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(60);

    /// <summary>How long a session keeps its own language after the dashboard could not be told about it: a working day.</summary>
    private static readonly TimeSpan OwnLanguageTime = TimeSpan.FromHours(12);

    private const int MaxResponseBytes = 256 * 1024;

    private readonly ConcurrentDictionary<string, (DateTimeOffset Until, SuiteBarAnswer? Bar)> cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Forgotten> forgotten = new(StringComparer.Ordinal);
    private long forgets;
    private DateTimeOffset nextSweep;

    /// <summary>SUITE_URL is set and single sign-on is on.</summary>
    public bool Enabled => suite.SuiteBarEnabled;

    /// <summary>The bell's link before the dashboard has answered: the notification panel.</summary>
    public string DefaultPanelUrl => suite.SuiteUrl + "/notifications";

    /// <summary>
    /// The bar of the signed-in person in the language, or null when there is none: the bar is off, the session has no
    /// stored tokens or they cannot be refreshed, or the dashboard refused, did not answer within
    /// <see cref="Timeout"/> or answered something that does not fit the contract.
    /// </summary>
    public async Task<SuiteBarAnswer?> GetAsync(ClaimsPrincipal user, string language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!Enabled || user.FindFirstValue(SuiteTokenStore.SessionClaim) is not { } session)
        {
            return null;
        }

        var key = CacheKey(session, language);
        var now = clock.GetUtcNow();
        if (cache.TryGetValue(key, out var cached) && cached.Until > now)
        {
            return cached.Bar;
        }

        var started = Interlocked.Read(ref forgets);
        var bar = await FetchAsync(user, language, ct);
        if (!ct.IsCancellationRequested)
        {
            Sweep(now);
            if (forgotten.TryGetValue(session, out var last) && (last.Untold || last.Order > started) && bar is not null)
            {
                // The dashboard does not know the person's latest choice, or this was asked before it.
                bar = bar with { Language = null };
            }
            cache[key] = (now + CacheTime, bar);
            if (forgotten.TryGetValue(session, out last) && last.Order > started)
            {
                cache.TryRemove(key, out _);
            }
        }
        return bar;
    }

    /// <summary>
    /// Dismisses a message for the person at the dashboard (<c>POST /api/suite-bar/messages/{id}/dismiss</c>), which
    /// hides it in every app, and forgets the session's kept answer. Failures are ignored: the banner is gone from the
    /// page anyway, and the dashboard shows it again until a dismissal gets through.
    /// </summary>
    public async Task DismissAsync(ClaimsPrincipal user, long id, string language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!Enabled || user.FindFirstValue(SuiteTokenStore.SessionClaim) is not { } session)
        {
            return;
        }
        Forget(session);
        if (id <= 0)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            var token = await tokens.AccessTokenAsync(user, timeout.Token);
            if (token is null)
            {
                return;
            }
            using var request = Request(HttpMethod.Post, $"{DashboardPath}/messages/{id.ToString(CultureInfo.InvariantCulture)}/dismiss", token, language);
            using var response = await httpClients.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.OK or HttpStatusCode.NotFound))
            {
                LogUnexpected(logger, (int)response.StatusCode);
            }
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            LogUnavailable(logger, e.GetType().Name);
        }
    }

    /// <summary>
    /// Tells the dashboard the language the person has chosen in this app (<c>PUT /api/suite-bar/language</c>), so that the
    /// whole suite follows it, and forgets the session's kept answer, which has the old language. Failures are ignored:
    /// the app has changed its language already, and the session then does not follow the dashboard's older one.
    /// </summary>
    public async Task ChooseLanguageAsync(ClaimsPrincipal user, string language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!Enabled || user.FindFirstValue(SuiteTokenStore.SessionClaim) is not { } session)
        {
            return;
        }

        var told = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            var token = await tokens.AccessTokenAsync(user, timeout.Token);
            if (token is null)
            {
                return;
            }

            using var request = Request(HttpMethod.Put, DashboardPath + "/language", token, language);
            request.Content = new StringContent(JsonSerializer.Serialize(new { language }), new MediaTypeHeaderValue("application/json"));
            using var response = await httpClients.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            told = response.IsSuccessStatusCode;
            if (!told)
            {
                LogUnexpected(logger, (int)response.StatusCode);
            }
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            LogUnavailable(logger, e.GetType().Name);
        }
        finally
        {
            Forget(session, untold: !told);
        }
    }

    private async Task<SuiteBarAnswer?> FetchAsync(ClaimsPrincipal user, string language, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            var token = await tokens.AccessTokenAsync(user, timeout.Token);
            if (token is null)
            {
                return null;
            }

            using var request = Request(HttpMethod.Get, DashboardPath, token, language);
            using var response = await httpClients.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                LogUnexpected(logger, (int)response.StatusCode);
                return null;
            }
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
            {
                LogMalformed(logger);
                return null;
            }

            await response.Content.LoadIntoBufferAsync(MaxResponseBytes, timeout.Token);
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            var bar = Parse(document.RootElement, suite.SuiteUrl);
            if (bar is null)
            {
                LogMalformed(logger);
            }
            return bar;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            LogUnavailable(logger, e.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// Checks the dashboard's answer (contract 1) and keeps what fits: null when <c>contract</c>, <c>unread</c> or
    /// <c>unreadText</c> do not fit; messages that do not fit are left out, a link that is not http or https is dropped,
    /// and at most <see cref="MaxMessages"/> are kept. <c>panelUrl</c> is used only under the dashboard's public address.
    /// </summary>
    public static SuiteBarAnswer? Parse(JsonElement root, string suiteUrl)
    {
        ArgumentNullException.ThrowIfNull(suiteUrl);
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("contract", out var contract) || contract.ValueKind != JsonValueKind.Number
            || !contract.TryGetInt32(out var version) || version != 1
            || !root.TryGetProperty("unread", out var unreadValue) || unreadValue.ValueKind != JsonValueKind.Number
            || !unreadValue.TryGetInt32(out var unread) || unread < 0
            || !root.TryGetProperty("unreadText", out var unreadTextValue) || unreadTextValue.ValueKind != JsonValueKind.String
            || Clean(unreadTextValue.GetString()!) is not { Length: > 0 and <= MaxUnreadText } unreadText)
        {
            return null;
        }

        var complete = !root.TryGetProperty("complete", out var completeValue) || completeValue.ValueKind != JsonValueKind.False;
        var panelUrl = suiteUrl + "/notifications";
        if (root.TryGetProperty("panelUrl", out var panel) && panel.ValueKind == JsonValueKind.String
            && panel.GetString() is { } given && IsUnder(given, suiteUrl))
        {
            panelUrl = given;
        }

        var messages = new List<SuiteBarMessage>();
        if (root.TryGetProperty("messages", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in list.EnumerateArray())
            {
                if (messages.Count == MaxMessages)
                {
                    break;
                }
                if (m.ValueKind != JsonValueKind.Object
                    || !m.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.Number || !idValue.TryGetInt64(out var id) || id <= 0
                    || !m.TryGetProperty("text", out var textValue) || textValue.ValueKind != JsonValueKind.String
                    || textValue.GetString() is not { Length: > 0 and <= MaxText } rawText
                    || Clean(rawText) is not { Length: > 0 } text)
                {
                    continue;
                }
                if (messages.Exists(x => x.Id == id))
                {
                    continue;
                }
                var severity = m.TryGetProperty("severity", out var severityValue) && severityValue.ValueKind == JsonValueKind.String
                    && severityValue.GetString() == "warning" ? "warning" : "info";
                var link = m.TryGetProperty("link", out var linkValue) && linkValue.ValueKind == JsonValueKind.String
                    && linkValue.GetString() is { Length: > 0 and <= MaxUrl } url && IsHttpUrl(url) ? url : null;
                messages.Add(new SuiteBarMessage(id, severity, text, link));
            }
        }

        return new SuiteBarAnswer(unread, unreadText, complete, panelUrl, messages)
        {
            Language = root.TryGetProperty("language", out var chosen) && chosen.ValueKind == JsonValueKind.String
                ? Text.Languages.FirstOrDefault(l => l == chosen.GetString()) : null,
        };
    }

    /// <summary>An absolute http or https address that is the dashboard's public address or under it.</summary>
    public static bool IsUnder(string url, string suiteUrl) =>
        url.Length <= MaxUrl && suiteUrl.Length > 0 && IsHttpUrl(url)
        && (string.Equals(url, suiteUrl, StringComparison.Ordinal) || url.StartsWith(suiteUrl + "/", StringComparison.Ordinal));

    /// <summary>One line of plain text: control characters and runs of white space become single spaces.</summary>
    public static string Clean(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = builder.Length > 0;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static string CacheKey(string session, string language) => session + "|" + Text.Normalize(language);

    private HttpRequestMessage Request(HttpMethod method, string path, string token, string language)
    {
        var request = new HttpRequestMessage(method, new Uri(suite.SuiteApiUrl + path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(Text.Normalize(language)));
        return request;
    }

    /// <summary>
    /// Forgets the session's kept answers, also one that is on its way. <paramref name="untold"/> tells whether the
    /// dashboard missed the language that the person chose; without it that stays as it was.
    /// </summary>
    private void Forget(string session, bool? untold = null)
    {
        var missed = untold ?? (forgotten.TryGetValue(session, out var last) && last.Untold);
        forgotten[session] = new Forgotten(Interlocked.Increment(ref forgets), clock.GetUtcNow() + (missed ? OwnLanguageTime : CacheTime), missed);
        foreach (var each in Text.Languages)
        {
            cache.TryRemove(CacheKey(session, each), out _);
        }
    }

    /// <summary>Drops the answers of ended sessions, at most once a minute.</summary>
    private void Sweep(DateTimeOffset now)
    {
        if (now < nextSweep)
        {
            return;
        }
        nextSweep = now + CacheTime;
        foreach (var (key, entry) in cache)
        {
            if (entry.Until <= now)
            {
                cache.TryRemove(key, out _);
            }
        }
        foreach (var (session, entry) in forgotten)
        {
            if (entry.Until <= now)
            {
                forgotten.TryRemove(session, out _);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The suite dashboard answered the suite bar with {Status}")]
    private static partial void LogUnexpected(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The suite dashboard's suite bar answer does not have the expected shape")]
    private static partial void LogMalformed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The suite dashboard is not reachable for the suite bar: {Reason}")]
    private static partial void LogUnavailable(ILogger logger, string reason);

    /// <summary>When a session's answers were last forgotten, as a running number, and whether the dashboard missed the person's language.</summary>
    private sealed record Forgotten(long Order, DateTimeOffset Until, bool Untold);
}

/// <summary>The app's own suite bar endpoints for its pages: same origin and the normal session cookie.</summary>
public static class SuiteBarEndpoints
{
    /// <summary>
    /// <c>GET /suite-bar</c>: the bar as JSON, or 204 when there is none (also when signed out).
    /// <c>POST /suite-bar/messages/{id}/dismiss</c> with the antiforgery token: forwards the dismissal and answers 204,
    /// also when it fails.
    /// <c>POST /suite-bar/language</c> with the antiforgery token: takes the language of the bar into use for the person,
    /// 204, or 409 when the bar has none. None of these is ever cached.
    /// </summary>
    public static void MapSuiteBar(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet(SuiteBarClient.Path, async (HttpContext http, SuiteBarClient bar) =>
        {
            Plain(http);
            if (http.User.Identity?.IsAuthenticated != true)
            {
                return Results.NoContent();
            }
            var answer = await bar.GetAsync(http.User, Text.CurrentLanguage, http.RequestAborted);
            return answer is null ? Results.NoContent() : Results.Json(answer);
        }).AllowAnonymous();

        app.MapPost(SuiteBarClient.Path + "/messages/{id:long}/dismiss", async (long id, HttpContext http, IAntiforgery antiforgery, SuiteBarClient bar) =>
        {
            Plain(http);
            if (!await antiforgery.IsRequestValidAsync(http))
            {
                return Results.BadRequest();
            }
            if (http.User.Identity?.IsAuthenticated == true)
            {
                await bar.DismissAsync(http.User, id, Text.CurrentLanguage, http.RequestAborted);
            }
            return Results.NoContent();
        }).AllowAnonymous();

        app.MapPost(SuiteBarClient.Path + "/language", async (HttpContext http, IAntiforgery antiforgery, SuiteBarClient bar) =>
        {
            Plain(http);
            if (!await antiforgery.IsRequestValidAsync(http))
            {
                return Results.BadRequest();
            }
            // The language comes from the dashboard's answer, not from the page, which may be older than it.
            if (http.User.Identity?.IsAuthenticated != true
                || await bar.GetAsync(http.User, Text.CurrentLanguage, http.RequestAborted) is not { Language: { } language })
            {
                return Results.Conflict();
            }
            await LanguageChoice.SaveAsync(http, language);
            return Results.NoContent();
        }).AllowAnonymous();
    }

    private static void Plain(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.Features.Get<IStatusCodePagesFeature>() is { } pages)
        {
            pages.Enabled = false;
        }
    }
}
