namespace Timesheet.Domain;

public sealed class Team
{
    public int Id { get; set; }

    public Guid Uid { get; set; } = Guid.NewGuid();

    public required string Name { get; set; }

    public bool IsActive { get; set; } = true;

    public bool IsDemo { get; set; }

    public List<TeamMember> Members { get; set; } = [];
}

public sealed class TeamMember
{
    public int TeamId { get; set; }

    public Team Team { get; set; } = null!;

    public int UserId { get; set; }

    public User User { get; set; } = null!;

    /// <summary>Approves the weeks of the team's members. Counts only while the person's role is at least supervisor.</summary>
    public bool IsLead { get; set; }
}

public sealed class Customer
{
    public int Id { get; set; }

    public Guid Uid { get; set; } = Guid.NewGuid();

    public required string Name { get; set; }

    public string? BusinessId { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>The suite app the customer was copied from, its name there and its address, or null.</summary>
    public string? SourceApp { get; set; }

    public string? SourceName { get; set; }

    public string? SourceUrl { get; set; }

    /// <summary>The customer's id in that app and its name there at that moment. Null for one copied by version 0.2.0 or earlier.</summary>
    public string? SourceId { get; set; }

    public string? SourceTitle { get; set; }

    public bool IsDemo { get; set; }
}

public sealed class Project
{
    public int Id { get; set; }

    public Guid Uid { get; set; } = Guid.NewGuid();

    public required string Name { get; set; }

    /// <summary>A short code for reports, unique when given.</summary>
    public string? Code { get; set; }

    /// <summary>The customer, or null for the organisation's own work.</summary>
    public int? CustomerId { get; set; }

    public Customer? Customer { get; set; }

    /// <summary>What a new entry of the project starts with; the person may change it per entry.</summary>
    public bool BillableByDefault { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>
    /// The project of another suite app that this one is linked to, or null: the app, the id there, its name at that moment
    /// and its page. One project there is linked to at most one here.
    /// </summary>
    public string? SourceApp { get; set; }

    public string? SourceId { get; set; }

    public string? SourceTitle { get; set; }

    public string? SourceUrl { get; set; }

    public bool IsDemo { get; set; }
}

/// <summary>Organisation-wide settings, stored as a single row.</summary>
public sealed class Settings
{
    public int Id { get; set; } = 1;

    public string OrganizationName { get; set; } = "";

    public string TimeZoneId { get; set; } = "Europe/Helsinki";

    public const int ImportIdMaxLength = 100;

    /// <summary>The id of the suite export that was last imported here, or null.</summary>
    public string? LastImportId { get; set; }
}

/// <summary>One entry of the audit trail. The database refuses changes to entries.</summary>
public sealed class AuditEntry
{
    public const int DetailMaxLength = 2000;

    public long Id { get; set; }

    public DateTime Utc { get; set; }

    public int? ActorId { get; set; }

    /// <summary>The person's name at the time, or "System".</summary>
    public required string ActorName { get; set; }

    public required string Action { get; set; }

    /// <summary>The person whose time it is about, or null.</summary>
    public int? SubjectId { get; set; }

    /// <summary>What it is about, such as "entry:12" or "week:2027-W12".</summary>
    public string? Target { get; set; }

    public string? Detail { get; set; }

    public bool IsDemo { get; set; }
}
