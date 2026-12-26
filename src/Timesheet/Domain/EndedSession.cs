namespace Timesheet.Domain;

/// <summary>
/// A session at the single sign-on provider that has ended. The app's own session is only a signed cookie, so the app
/// remembers here which cookies to refuse, until the last of them has expired.
/// </summary>
public sealed class EndedSession
{
    public int Id { get; set; }

    /// <summary>The provider's id of the session (<c>sid</c>), or null when all the sessions of <see cref="Subject"/> ended.</summary>
    public string? SessionId { get; set; }

    /// <summary>The person at the provider (<c>sub</c>) whose sessions all ended; null when only one session did.</summary>
    public string? Subject { get; set; }

    /// <summary>When they ended by the provider's clock, in Unix seconds. A session that started later is not one of them.</summary>
    public long IssuedAt { get; set; }

    /// <summary>When the row is no longer needed, in Unix seconds.</summary>
    public long ExpiresAt { get; set; }
}
