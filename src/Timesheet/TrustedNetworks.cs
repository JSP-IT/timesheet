using System.Net;

namespace Timesheet;

/// <summary>
/// Address ranges of reverse proxies whose X-Forwarded-For and X-Forwarded-Proto headers are trusted, in addition to
/// the single addresses of Security:TrustedProxies. Security:TrustedNetworks is a comma-separated list of CIDR ranges
/// (Security__TrustedNetworks=172.16.0.0/12) or an array (Security__TrustedNetworks__0=172.16.0.0/12). None by
/// default.
/// </summary>
public static class TrustedNetworks
{
    public const string Key = "Security:TrustedNetworks";

    /// <summary>The configured ranges. Throws when an entry is not a CIDR range, so that a typo does not go unnoticed.</summary>
    public static List<IPNetwork> Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(Key);
        var entries = (section.Value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(section.GetChildren().SelectMany(c => (c.Value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));

        var networks = new List<IPNetwork>();
        var invalid = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.Contains('/', StringComparison.Ordinal) && IPNetwork.TryParse(entry, out var network))
            {
                networks.Add(network);
            }
            else
            {
                invalid.Add(entry);
            }
        }
        return invalid.Count == 0
            ? networks
            : throw new InvalidOperationException($"Invalid configuration: {Key} must list CIDR ranges such as 172.16.0.0/12; not valid: {string.Join(", ", invalid)}.");
    }
}
