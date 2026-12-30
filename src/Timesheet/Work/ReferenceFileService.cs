using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Suite;

namespace Timesheet.Work;

/// <summary>
/// The project reference file of the suite (business-suite/project-references, version 1): the customers and projects that an
/// administrator chooses, for Mileage Tracker, which has no server. Only names, codes and ids.
/// </summary>
public sealed class ReferenceFileService(IDbContextFactory<TimesheetDbContext> dbFactory, ClockService clocks)
{
    public const string Format = "business-suite/project-references";
    public const int Version = 1;
    public const int MaxRecords = 5000;
    public const int MaxBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        // Finnish letters stay readable. The file is downloaded, never shown inside a page.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The customers and projects in use, to choose from. Example data stays here.</summary>
    public async Task<(List<Customer> Customers, List<Project> Projects)> ChoicesAsync(Actor actor, CancellationToken ct = default)
    {
        RequireAdmin(actor);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return (await Customers(db).OrderBy(c => c.Name).ToListAsync(ct), await Projects(db).OrderBy(p => p.Customer!.Name).ThenBy(p => p.Name).ToListAsync(ct));
    }

    /// <summary>The file of the chosen ones. The customer of a chosen project comes with it.</summary>
    public async Task<byte[]> ExportAsync(Actor actor, IReadOnlyCollection<int> customerIds, IReadOnlyCollection<int> projectIds, CancellationToken ct = default)
    {
        RequireAdmin(actor);
        ArgumentNullException.ThrowIfNull(customerIds);
        ArgumentNullException.ThrowIfNull(projectIds);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var projects = await Projects(db).Where(p => projectIds.Contains(p.Id)).OrderBy(p => p.Id).ToListAsync(ct);
        // A customer that is closed or an example is not given with its project either.
        var wanted = customerIds.Concat(projects.Select(p => p.CustomerId).OfType<int>()).ToHashSet();
        var chosen = await Customers(db).Where(c => wanted.Contains(c.Id)).OrderBy(c => c.Id).ToListAsync(ct);
        // Two customers here may be linked to the same one in the other app.
        var customers = chosen.Select(c => (Ref: SuiteIds.Of(c), c.Name)).DistinctBy(c => c.Ref).ToList();
        if (customers.Count + projects.Count == 0)
        {
            throw new WorkException("references_none");
        }
        var given = chosen.Select(c => c.Id).ToHashSet();
        var file = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Format,
            Version,
            App = SuiteSettings.App,
            ExportedAt = clocks.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            Customers = customers.Select(c => new { c.Ref.App, c.Ref.Id, c.Name }),
            Projects = projects.Select(p => new
            {
                SuiteIds.Of(p).App,
                SuiteIds.Of(p).Id,
                Code = p.Code ?? "",
                p.Name,
                Customer = p.Customer is { } customer && given.Contains(customer.Id) ? SuiteIds.Of(customer) : null,
            }),
        }, Json);
        if (customers.Count > MaxRecords || projects.Count > MaxRecords || file.Length > MaxBytes)
        {
            throw new WorkException("references_too_many");
        }
        Audit.Add(db, actor, clocks.UtcNow, "references.exported", null, "references", $"customers:{customers.Count} projects:{projects.Count}");
        await db.SaveChangesAsync(ct);
        return file;
    }

    private static IQueryable<Customer> Customers(TimesheetDbContext db) => db.Customers.AsNoTracking().Where(c => c.IsActive && !c.IsDemo);

    private static IQueryable<Project> Projects(TimesheetDbContext db) => db.Projects.AsNoTracking().Include(p => p.Customer).Where(p => p.IsActive && !p.IsDemo);

    private static void RequireAdmin(Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!actor.IsAdmin)
        {
            throw new WorkException("forbidden");
        }
    }
}
