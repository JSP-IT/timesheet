using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Npgsql;
using Timesheet.Data;
using Timesheet.Suite;

namespace Timesheet.Hosting;

/// <summary>
/// The settings of one organization when ORGANIZATIONS_PATH is set: a file &lt;name&gt;.json with the same keys as the settings of an installation
/// for one organization. Nothing that belongs to an organization is ever read from the settings of the process, where it would concern everybody.
/// </summary>
public sealed partial class OrganizationSettings
{
    public const string FolderKey = "ORGANIZATIONS_PATH";
    public const string DataKey = "ORGANIZATIONS_DATA_PATH";

    /// <summary>More addresses of the organization, without the scheme: those that other apps use inside the network.</summary>
    public const string HostsKey = "HOSTS";

    private const string Isolated = "ISOLATED_MODE";

    /// <summary>The settings of the process that concern every organization. An organization can have some of them in its own file too.</summary>
    private static readonly string[] Shared = ["Logging", "AllowedHosts", "App", "Security", "Database:Provider", Isolated];

    /// <summary>The settings that belong to an organization.</summary>
    private static readonly string[] Own =
        ["PUBLIC_URL", HostsKey, "AUTH_LOCAL_LOGIN", Isolated, "ConnectionStrings:Default", "Seed:SampleData", "App:DefaultLanguage", "Database:Provider",
            "Security:SessionMinutes", "Security:SecureCookies", .. SuiteSettings.Outbound];

    /// <summary>Those that would give one organization's sign-in or connections to all of them, if they were set for the process.</summary>
    private static readonly string[] NeverShared = [.. SuiteSettings.Outbound, "PUBLIC_URL", HostsKey, "AUTH_LOCAL_LOGIN", "Seed:SampleData"];

    public required string Name { get; init; }

    public required IReadOnlyList<string> Hosts { get; init; }

    public required IReadOnlyDictionary<string, string?> Values { get; init; }

    /// <summary>What tells the database from those of the others.</summary>
    public required string Database { get; init; }

    /// <summary>The folder with the files of the organizations, or null in an installation for one organization.</summary>
    public static string? Folder(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration[FolderKey]?.Trim() is { Length: > 0 } folder ? folder : null;
    }

    /// <summary>Throws when the process has settings that belong to an organization.</summary>
    public static void CheckProcess(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var wrong = NeverShared.Where(key => configuration[key]?.Trim() is { Length: > 0 }).ToList();
        if (wrong.Count > 0)
        {
            throw new InvalidOperationException($"Invalid configuration: with {FolderKey}, {string.Join(", ", wrong)} must be in the file of each organization.");
        }
    }

    /// <summary>The name of the organization whose file this is, or null when the file is not a file of an organization.</summary>
    public static string? NameOf(string file) =>
        Path.GetExtension(file) == ".json" && NamePattern().IsMatch(Path.GetFileNameWithoutExtension(file)) ? Path.GetFileNameWithoutExtension(file) : null;

    /// <summary>Reads and checks the file of an organization. Throws with the reason when it cannot be used.</summary>
    public static OrganizationSettings Load(string name, Stream file, IConfiguration process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!NamePattern().IsMatch(name))
        {
            throw new InvalidOperationException("The name of the file must have only the letters a-z, numbers and hyphens.");
        }
        var given = new ConfigurationBuilder().AddJsonStream(file).Build().AsEnumerable().Where(pair => pair.Value is not null).ToList();
        // A setting with a typing error would be off without anybody knowing, for example the one that turns passwords off.
        var unknown = given.Select(pair => pair.Key).Where(key => !Own.Contains(key, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException($"Unknown settings: {string.Join(", ", unknown)}.");
        }

        if (process[Isolated]?.Trim() is { Length: > 0 } && given.Any(pair => pair.Key.Equals(Isolated, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"{Isolated} has been set for every organization, so it cannot be in the file of one.");
        }

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in process.AsEnumerable().Where(pair => pair.Value is not null && Shared.Any(s => IsIn(pair.Key, s))).Concat(given))
        {
            values[key] = value;
        }

        if (!Uri.TryCreate(values.GetValueOrDefault("PUBLIC_URL"), UriKind.Absolute, out var address))
        {
            throw new InvalidOperationException("PUBLIC_URL is required: it is the address that leads to this organization.");
        }
        var hosts = (values.GetValueOrDefault(HostsKey) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Prepend(address.Host).Select(HostName).Distinct(StringComparer.Ordinal).ToList();
        if (hosts.Any(host => Uri.CheckHostName(host) == UriHostNameType.Unknown))
        {
            throw new InvalidOperationException($"{HostsKey} must have names of hosts, separated by commas.");
        }

        // A folder of its own, whose name comes from the name of the file and never from what is in it.
        var data = Path.GetFullPath(Path.Combine(process[DataKey] is { Length: > 0 } path ? path : "/data", name));
        values["DataProtection:KeysPath"] = Path.Combine(data, "keys");
        string database;
        if ((values.GetValueOrDefault("Database:Provider") ?? "sqlite").Trim().Equals("sqlite", StringComparison.OrdinalIgnoreCase))
        {
            if (values.ContainsKey("ConnectionStrings:Default"))
            {
                throw new InvalidOperationException("ConnectionStrings:Default is only for PostgreSQL: with SQLite each organization has a file of its own.");
            }
            database = Path.Combine(data, "timesheet.db");
            values["ConnectionStrings:Default"] = new SqliteConnectionStringBuilder { DataSource = database }.ToString();
        }
        else
        {
            if (values.GetValueOrDefault("ConnectionStrings:Default") is not { Length: > 0 } connection)
            {
                throw new InvalidOperationException("ConnectionStrings:Default is required for PostgreSQL.");
            }
            var parts = new NpgsqlConnectionStringBuilder(connection);
            database = $"{parts.Host}:{parts.Port}/{parts.Database ?? parts.Username}".ToLowerInvariant();
        }
        return new() { Name = name, Hosts = hosts, Values = values, Database = database };
    }

    /// <summary>Closes the connections that the process keeps to the database. Only for an organization whose application has stopped.</summary>
    internal void CloseConnections() => DatabaseProvider.CloseConnections(Values.GetValueOrDefault("Database:Provider"), Values["ConnectionStrings:Default"]!);

    /// <summary>The name of a host as it is compared: without the port and the dot at the end, in small letters.</summary>
    public static string HostName(string host)
    {
        var name = new HostString(host ?? "").Host.ToLowerInvariant();
        return name.EndsWith('.') ? name[..^1] : name;
    }

    private static bool IsIn(string key, string section) =>
        key.Equals(section, StringComparison.OrdinalIgnoreCase) || key.StartsWith(section + ":", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex NamePattern();
}
