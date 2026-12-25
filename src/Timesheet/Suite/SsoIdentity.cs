using System.Security.Claims;
using System.Text.Json;
using Timesheet.Domain;

namespace Timesheet.Suite;

/// <summary>A person as a verified token of the single sign-on provider describes them.</summary>
public sealed record SsoIdentity(string Subject, string Email, bool EmailVerified, string Name, IReadOnlyList<string> Roles)
{
    /// <summary>The app's role names at the provider, least privileged first.</summary>
    private static readonly (string Name, UserRole Role)[] RoleNames = [("employee", UserRole.Employee), ("supervisor", UserRole.Supervisor), ("admin", UserRole.Admin)];

    /// <summary>The person's role in the app, or null when the token gives them none.</summary>
    public UserRole? Role => RoleFor(Roles);

    /// <summary>
    /// Maps the provider's roles for the app to the app's role: the most privileged known role wins, matching is
    /// case-insensitive and unknown roles are ignored.
    /// </summary>
    public static UserRole? RoleFor(IEnumerable<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        var best = -1;
        foreach (var role in roles)
        {
            var index = Array.FindIndex(RoleNames, r => string.Equals(r.Name, role?.Trim(), StringComparison.OrdinalIgnoreCase));
            best = Math.Max(best, index);
        }
        return best < 0 ? null : RoleNames[best].Role;
    }

    /// <summary>
    /// Reads the claims of a validated ID or access token (inbound claims not mapped). The roles come from
    /// <c>resource_access.&lt;client id&gt;.roles</c>. Returns null when the token has no subject.
    /// </summary>
    public static SsoIdentity? FromClaims(ClaimsPrincipal principal, string clientId)
    {
        ArgumentNullException.ThrowIfNull(principal);
        string Value(string type) => principal.FindFirst(type)?.Value?.Trim() ?? "";
        var subject = Value("sub");
        if (subject.Length == 0)
        {
            return null;
        }

        var name = Value("name");
        if (name.Length == 0)
        {
            name = Value("preferred_username");
        }

        // Some providers send email_verified as a string.
        var verified = bool.TryParse(Value("email_verified"), out var v) && v;
        return new SsoIdentity(subject, Value("email"), verified, name, ClientRoles(Value("resource_access"), clientId));
    }

    private static List<string> ClientRoles(string resourceAccess, string clientId)
    {
        var roles = new List<string>();
        if (resourceAccess.Length == 0)
        {
            return roles;
        }

        try
        {
            using var json = JsonDocument.Parse(resourceAccess);
            if (json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty(clientId, out var client) && client.ValueKind == JsonValueKind.Object
                && client.TryGetProperty("roles", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                roles.AddRange(list.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!));
            }
        }
        catch (JsonException)
        {
            // A malformed claim gives no roles.
        }
        return roles;
    }
}
