namespace Timesheet.Domain;

public enum WeekStatus
{
    /// <summary>The person records time.</summary>
    Open = 0,

    /// <summary>Waits for a supervisor. The entries are locked.</summary>
    Submitted = 1,

    /// <summary>Approved. The entries are locked.</summary>
    Approved = 2,

    /// <summary>Sent back with a reason. The person corrects the entries and submits again.</summary>
    Returned = 3,
}

/// <summary>A person's week and its approval. A week without a sheet is open.</summary>
public sealed class WeekSheet
{
    public const int NoteMaxLength = 1000;

    public int Id { get; set; }

    public Guid Uid { get; set; } = Guid.NewGuid();

    public int UserId { get; set; }

    public User User { get; set; } = null!;

    public DateOnly Monday { get; set; }

    public WeekStatus Status { get; set; }

    public DateTime? SubmittedUtc { get; set; }

    public int Version { get; set; } = 1;

    public bool IsDemo { get; set; }

    public List<WeekEvent> Events { get; set; } = [];

    public bool IsLocked => Status is WeekStatus.Submitted or WeekStatus.Approved;
}

public enum WeekEventKind
{
    Submitted = 0,
    Withdrawn = 1,
    Approved = 2,
    Returned = 3,
    Reopened = 4,
}

/// <summary>One step of a week's approval, with the totals it was about. The database refuses changes to it.</summary>
public sealed class WeekEvent
{
    public int Id { get; set; }

    public int WeekSheetId { get; set; }

    public DateTime Utc { get; set; }

    public int? ActorId { get; set; }

    /// <summary>The person's name at the time.</summary>
    public required string ActorName { get; set; }

    public WeekEventKind Kind { get; set; }

    public string? Note { get; set; }

    public int Minutes { get; set; }

    public int BillableMinutes { get; set; }
}
