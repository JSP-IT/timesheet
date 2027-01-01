using System.Globalization;
using System.Text.RegularExpressions;
using Timesheet.Domain;

namespace Timesheet.Suite;

/// <summary>A record of one of the suite's apps: the app and the id there.</summary>
public sealed record SuiteRef(string App, string Id);

/// <summary>
/// The ids that the suite's apps use for each other's records (integration contract 1). A linked project or customer is
/// known by its id in the other app, any other by this app's own.
/// </summary>
public static partial class SuiteIds
{
    /// <summary>The most ids in one request.</summary>
    public const int MaxIds = 50;

    private const string OwnProject = "timesheet-project:";
    private const string OwnCustomer = "timesheet-customer:";
    private const string OwnEntry = "entry:";

    public static bool IsId(string? id) => id is not null && IdPattern().IsMatch(id);

    public static bool IsApp(string? app) => app is not null && AppPattern().IsMatch(app);

    public static SuiteRef Of(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return Of(project.SourceApp, project.SourceId, OwnProject, project.Id);
    }

    public static SuiteRef Of(Customer customer)
    {
        ArgumentNullException.ThrowIfNull(customer);
        return Of(customer.SourceApp, customer.SourceId, OwnCustomer, customer.Id);
    }

    /// <summary>This app's own id of a project, also of a linked one.</summary>
    public static string Own(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return OwnProject + project.Id.ToString(CultureInfo.InvariantCulture);
    }

    public static string Of(TimeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return OwnEntry + entry.Uid.ToString("D");
    }

    /// <summary>The number of this app's own project, or null for the id of another app.</summary>
    public static int? ProjectNumber(string id) => Number(id, OwnProject);

    public static int? CustomerNumber(string id) => Number(id, OwnCustomer);

    public static Guid? EntryUid(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        // The same id is always written the same way.
        return id.StartsWith(OwnEntry, StringComparison.Ordinal) && Guid.TryParseExact(id[OwnEntry.Length..], "D", out var uid) && id == OwnEntry + uid.ToString("D") ? uid : null;
    }

    /// <summary>Reads a list of 1 to 50 ids separated by commas.</summary>
    public static bool TryGetList(string? text, out List<string> ids)
    {
        ids = [.. (text ?? "").Split(',').Distinct(StringComparer.Ordinal)];
        return ids.Count <= MaxIds && ids.TrueForAll(IsId);
    }

    /// <summary>A customer copied before the ids were kept has only the app, so it goes by this app's own id.</summary>
    private static SuiteRef Of(string? app, string? id, string own, int number) =>
        app is not null && id is not null ? new(app, id) : new(SuiteSettings.App, own + number.ToString(CultureInfo.InvariantCulture));

    private static int? Number(string id, string own)
    {
        ArgumentNullException.ThrowIfNull(id);
        return id.StartsWith(own, StringComparison.Ordinal) && int.TryParse(id[own.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.:-]{1,80}\z")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[a-z0-9-]{1,40}\z")]
    private static partial Regex AppPattern();
}
