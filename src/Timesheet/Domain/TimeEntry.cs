using Timesheet.Core;

namespace Timesheet.Domain;

/// <summary>
/// Working time of one person: from one instant to another, or only a duration on a date. An entry over midnight belongs
/// to the date it starts on.
/// </summary>
public sealed class TimeEntry
{
    public const int DescriptionMaxLength = 500;

    public int Id { get; set; }

    public Guid Uid { get; set; } = Guid.NewGuid();

    public int UserId { get; set; }

    public User User { get; set; } = null!;

    public DateOnly WorkDate { get; set; }

    /// <summary>The start, or null for an entry with a duration only.</summary>
    public DateTime? StartUtc { get; set; }

    /// <summary>The end; null also while the timer runs.</summary>
    public DateTime? EndUtc { get; set; }

    /// <summary>The duration in whole minutes; 0 while the timer runs.</summary>
    public int Minutes { get; set; }

    /// <summary>The zone the times were entered in, so that they are shown the same after the person moves.</summary>
    public required string TimeZoneId { get; set; }

    public int? ProjectId { get; set; }

    public Project? Project { get; set; }

    public string Description { get; set; } = "";

    public bool IsBillable { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }

    /// <summary>Grows with every change; a save made on an older version is refused.</summary>
    public int Version { get; set; } = 1;

    public bool IsDemo { get; set; }

    public bool IsRunning => StartUtc is not null && EndUtc is null;

    public WorkInterval? Interval => StartUtc is { } start ? new WorkInterval(start, EndUtc) : null;
}
