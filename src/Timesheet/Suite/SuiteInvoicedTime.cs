using System.Security.Claims;
using System.Text.Json;
using Timesheet.Core;
using Timesheet.Work;

namespace Timesheet.Suite;

public enum InvoicedState
{
    /// <summary>Invoicing did not tell. Never the same as not invoiced.</summary>
    Unknown,

    NotInvoiced,

    /// <summary>On a draft in Invoicing.</summary>
    Draft,

    /// <summary>On an invoice that has been issued.</summary>
    Issued,
}

/// <summary>An entry that is on a draft or on an invoice, as Invoicing told, with its version when it was taken there.</summary>
public sealed record InvoicedEntry(int Version, InvoicedState State, string? Title, string? Url);

/// <summary>What Invoicing answered: the entries by their ids. More tells that it has others that are not here.</summary>
public sealed record InvoicedAnswer(bool More, IReadOnlyDictionary<string, InvoicedEntry> Entries);

/// <summary>An approved billable entry and what is known of its invoicing. Changed when it was corrected after it was taken to Invoicing.</summary>
public sealed record InvoicedRow(BillableEntry Entry, InvoicedState State, bool Changed = false, string? Title = null, string? Url = null);

/// <summary>The sums of one project in minutes.</summary>
public sealed record InvoicedProject(BillableProject? Project, BillableCustomer? Customer, int Total, int NotInvoiced, int Draft, int Issued);

/// <summary>
/// The approved billable entries of a period. With a problem, the key of the message that tells it, every state is
/// unknown. More tells that the period has entries that are not here.
/// </summary>
public sealed record InvoicedReport(IReadOnlyList<InvoicedRow> Rows, bool More, string? Problem)
{
    public int Changed => Rows.Count(r => r.Changed);

    /// <summary>The rows of a choice on the page. When the states are not known, there is nothing to choose by, and all are given.</summary>
    public IEnumerable<InvoicedRow> Visible(string show) =>
        Problem is not null ? Rows : show switch
        {
            InvoicedShow.All => Rows,
            InvoicedShow.Draft => Rows.Where(r => r.State == InvoicedState.Draft),
            InvoicedShow.Issued => Rows.Where(r => r.State == InvoicedState.Issued),
            InvoicedShow.Changed => Rows.Where(r => r.Changed),
            _ => Rows.Where(r => r.State == InvoicedState.NotInvoiced),
        };

    /// <summary>The sums of the whole period, whatever is chosen to be shown.</summary>
    public IReadOnlyList<InvoicedProject> Projects =>
        [.. Rows.GroupBy(r => r.Entry.Project?.Id).Select(g => new InvoicedProject(g.First().Entry.Project, g.First().Entry.Customer, g.Sum(r => r.Entry.Minutes),
            Sum(g, InvoicedState.NotInvoiced), Sum(g, InvoicedState.Draft), Sum(g, InvoicedState.Issued)))
            .OrderBy(p => p.Customer?.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Project?.Name, StringComparer.CurrentCultureIgnoreCase)];

    private static int Sum(IEnumerable<InvoicedRow> rows, InvoicedState state) => rows.Where(r => r.State == state).Sum(r => r.Entry.Minutes);
}

/// <summary>The choices of the page, as they are in its address.</summary>
public static class InvoicedShow
{
    public const string NotInvoiced = "not-invoiced";
    public const string Draft = "draft";
    public const string Issued = "issued";
    public const string Changed = "changed";
    public const string All = "all";

    /// <summary>The choices with the keys of their names, in the order they are offered.</summary>
    public static readonly IReadOnlyList<(string Value, string Key)> Choices =
    [
        (NotInvoiced, "invoiced.not_invoiced"), (Draft, "invoiced.draft"), (Issued, "invoiced.issued"), (Changed, "invoiced.changed"), (All, "invoiced.all"),
    ];

    /// <summary>The choice, or the first one for anything else.</summary>
    public static string Normalize(string? show) => Choices.Select(c => c.Value).FirstOrDefault(v => v == show) ?? NotInvoiced;

    public static string Key(InvoicedState state) => state switch
    {
        InvoicedState.NotInvoiced => "invoiced.not_invoiced",
        InvoicedState.Draft => "invoiced.draft",
        InvoicedState.Issued => "invoiced.issued",
        _ => "invoiced.unknown",
    };
}

/// <summary>
/// Asks Invoicing at SUITE_INVOICED_TIME_URL which entries are on an invoice (integration contract 1), and puts the
/// answer beside the approved billable entries here. Nothing of it is stored and no entry changes. An entry is told to
/// be not invoiced only when Invoicing gave a whole answer without it; otherwise it is not known.
/// </summary>
public sealed class SuiteInvoicedTime(SuiteSettings suite, SuiteCalls calls, SuiteTime time)
{
    /// <summary>The app that owns the invoices.</summary>
    public const string App = "invoicing";

    public const string HttpClientName = "suite-invoiced-time";

    /// <summary>The longest period, both days included. With whole weeks it stays within the 366 days of the contract.</summary>
    public const int MaxDays = 184;

    /// <summary>The most entries that Invoicing gives in one answer.</summary>
    public const int MaxEntries = 5000;

    private const int MaxResponseBytes = 4 * 1024 * 1024;

    public bool Enabled => suite.InvoicedTimeEnabled;

    public async Task<InvoicedReport> GetAsync(ClaimsPrincipal user, Actor actor, DateOnly from, DateOnly to, string language, CancellationToken ct = default)
    {
        if (!Enabled)
        {
            throw new WorkException("not_found");
        }
        if (to < from || to.DayNumber - from.DayNumber >= MaxDays || to.Year == DateOnly.MaxValue.Year)
        {
            throw new WorkException("period");
        }
        // The entries first: one that is taken to an invoice in between is then told to be there.
        var (entries, more) = await time.BillableAsync(actor, new(from, to), ct);
        if (entries.Count == 0)
        {
            return new([], more, null);
        }
        // An entry that was corrected may have been on another day of its week when it was invoiced, and Invoicing knows it
        // by that day. So whole weeks are asked for.
        var url = $"{suite.InvoicedTimeUrl}/api/suite/invoiced-time?from={SuiteApi.Day(IsoWeek.Of(from).Monday)}&to={SuiteApi.Day(IsoWeek.Of(to).Sunday)}";
        var answer = await calls.GetAsync(user, HttpClientName, url, language, Parse, MaxResponseBytes, ct);
        var problem = answer.Problem switch
        {
            SuiteCallProblem.SignIn => "invoiced.sign_in",
            SuiteCallProblem.NoAccess => "invoiced.no_access",
            SuiteCallProblem.Unavailable => "invoiced.unavailable",
            _ => answer.Value!.More ? "invoiced.too_many" : null,
        };
        return new([.. entries.Select(e => problem is null ? Row(e, answer.Value!.Entries.GetValueOrDefault(e.Id)) : new(e, InvoicedState.Unknown))], more, problem);
    }

    /// <summary>
    /// The whole answer, or null when any part of it that tells what has been invoiced does not follow the contract: leaving
    /// out one entry would show it as not invoiced. Only the title and the link of an invoice may be missing.
    /// </summary>
    internal static InvoicedAnswer? Parse(JsonElement root)
    {
        if (SuiteCalls.Items(root, int.MaxValue) is not (App, _, var items) || !root.TryGetProperty("more", out var more)
            || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return null;
        }
        if (more.ValueKind == JsonValueKind.True)
        {
            return new(true, new Dictionary<string, InvoicedEntry>());
        }
        if (items.Count > MaxEntries || items.Count != root.GetProperty("items").GetArrayLength())
        {
            return null;
        }
        var entries = new Dictionary<string, InvoicedEntry>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            InvoicedState? state = SuiteCalls.Line(item, "status", 20) switch { "draft" => InvoicedState.Draft, "issued" => InvoicedState.Issued, _ => null };
            if (state is null || SuiteCalls.Line(item, "entry", 80) is not { } id || SuiteIds.EntryUid(id) is null
                || !item.TryGetProperty("version", out var number) || number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out var version) || version < 1)
            {
                return null;
            }
            var (title, url) = item.TryGetProperty("invoice", out var invoice) && invoice.ValueKind == JsonValueKind.Object
                ? (SuiteCalls.Line(invoice, "title", 200), SuiteCalls.Url(invoice)) : (null, null);
            // One entry is on one invoice at a time. If it were told twice, an issued invoice counts more than a draft.
            if (!entries.TryGetValue(id, out var other) || other.State < state)
            {
                entries[id] = new(version, state.Value, title is { Length: > 0 } ? title : null, url);
            }
        }
        return new(false, entries);
    }

    private static InvoicedRow Row(BillableEntry entry, InvoicedEntry? invoiced) =>
        invoiced is null ? new(entry, InvoicedState.NotInvoiced) : new(entry, invoiced.State, entry.Version > invoiced.Version, invoiced.Title, invoiced.Url);
}
