namespace Timesheet.Suite;

/// <summary>
/// Single sign-on and Business Suite settings (integration contract 1). They are plain configuration keys, so
/// the environment variables have the same names as in every other app of the suite. ISOLATED_MODE=true wins over every
/// setting that would open an outbound connection: those settings are then read as empty.
/// </summary>
public sealed class SuiteSettings
{
    /// <summary>The app's name in the suite and its client id when OIDC_CLIENT_ID is not set: the repository name.</summary>
    public const string App = "timesheet";

    /// <summary>The settings that isolated mode ignores, for the note in the log.</summary>
    internal static readonly string[] Outbound =
        ["OIDC_ISSUER", "OIDC_CLIENT_ID", "OIDC_CLIENT_SECRET", "OIDC_CLIENT_SECRET_FILE", "OIDC_PROVIDER_NAME", "SUITE_URL", "SUITE_INTERNAL_URL", "SUITE_DIRECTORY_URL",
            "SUITE_PROJECTS_URL", "SUITE_INVOICED_TIME_URL", "SUITE_ABSENCES_URL"];

    /// <summary>ISOLATED_MODE: the app opens no outbound connections at all and works with its own accounts.</summary>
    public bool Isolated { get; init; }

    /// <summary>The names of the settings that were given but are ignored in isolated mode.</summary>
    public IReadOnlyList<string> Ignored { get; init; } = [];

    /// <summary>The issuer URL without a trailing slash, or empty when single sign-on is off.</summary>
    public string Issuer { get; init; } = "";

    public string ClientId { get; init; } = App;

    public string ClientSecret { get; init; } = "";

    /// <summary>Name on the single sign-on button, or empty for a generic text.</summary>
    public string ProviderName { get; init; } = "";

    /// <summary>The AUTH_LOCAL_LOGIN setting as given. Use <see cref="LocalLogin"/> to decide.</summary>
    public bool AllowLocalLogin { get; init; } = true;

    /// <summary>The suite dashboard, linked from the header, or empty.</summary>
    public string SuiteUrl { get; init; } = "";

    /// <summary>The dashboard's address for calls from the server, or empty to call <see cref="SuiteUrl"/>.</summary>
    public string SuiteInternalUrl { get; init; } = "";

    /// <summary>The internal addresses of the apps whose customers can be looked up (SUITE_DIRECTORY_URL, separated by commas), in the order they are shown.</summary>
    public IReadOnlyList<string> DirectoryUrls { get; init; } = [];

    /// <summary>The internal address of Project Management, whose projects can be linked (SUITE_PROJECTS_URL), or empty.</summary>
    public string ProjectsUrl { get; init; } = "";

    /// <summary>The internal address of Invoicing, which tells what has been invoiced (SUITE_INVOICED_TIME_URL), or empty.</summary>
    public string InvoicedTimeUrl { get; init; } = "";

    /// <summary>The internal address of Staff Manager, which tells the days that people are away (SUITE_ABSENCES_URL), or empty.</summary>
    public string AbsencesUrl { get; init; } = "";

    /// <summary>The public base URL of the app without a trailing slash, or empty.</summary>
    public string PublicUrl { get; init; } = "";

    /// <summary>Single sign-on is on.</summary>
    public bool Enabled => Issuer.Length > 0;

    /// <summary>The bell and the administrators' messages are shown: SUITE_URL is set and single sign-on is on.</summary>
    public bool SuiteBarEnabled => Enabled && SuiteUrl.Length > 0;

    /// <summary>Customers can be looked up in other apps: SUITE_DIRECTORY_URL is set and single sign-on is on.</summary>
    public bool DirectoryEnabled => Enabled && DirectoryUrls.Count > 0;

    /// <summary>Projects can be looked up in Project Management: SUITE_PROJECTS_URL is set and single sign-on is on.</summary>
    public bool ProjectsEnabled => Enabled && ProjectsUrl.Length > 0;

    /// <summary>What has been invoiced can be asked from Invoicing: SUITE_INVOICED_TIME_URL is set and single sign-on is on.</summary>
    public bool InvoicedTimeEnabled => Enabled && InvoicedTimeUrl.Length > 0;

    /// <summary>The days that a person is away can be asked from Staff Manager: SUITE_ABSENCES_URL is set and single sign-on is on.</summary>
    public bool AbsencesEnabled => Enabled && AbsencesUrl.Length > 0;

    /// <summary>A single sign-on session keeps its tokens on the server, for the calls above.</summary>
    public bool KeepsTokens => SuiteBarEnabled || DirectoryEnabled || ProjectsEnabled || InvoicedTimeEnabled || AbsencesEnabled;

    public string SuiteApiUrl => SuiteInternalUrl.Length > 0 ? SuiteInternalUrl : SuiteUrl;

    /// <summary>Password sign-in, the first-run setup page and password management are available.</summary>
    public bool LocalLogin => !Enabled || AllowLocalLogin;

    public string RedirectUri => PublicUrl + SingleSignOn.CallbackPath;

    public string PostLogoutRedirectUri => PublicUrl + "/";

    /// <summary>Scheme and host of the issuer, for the Content Security Policy, or empty.</summary>
    public string IssuerOrigin => Enabled ? new Uri(Issuer).GetLeftPart(UriPartial.Authority) : "";

    /// <summary>Reads and checks the settings. Throws with every problem at once when they are inconsistent.</summary>
    public static SuiteSettings Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        string Get(string key) => configuration[key]?.Trim() ?? "";
        var errors = new List<string>();
        var isolated = Flag("ISOLATED_MODE", false);
        var publicUrl = Get("PUBLIC_URL").TrimEnd('/');
        if (isolated && errors.Count == 0)
        {
            var ignored = Outbound.Where(k => Get(k).Length > 0).ToList();
            if (Get("AUTH_LOCAL_LOGIN").Length > 0 && !Flag("AUTH_LOCAL_LOGIN", true))
            {
                ignored.Add("AUTH_LOCAL_LOGIN");
            }
            return new() { Isolated = true, Ignored = ignored, PublicUrl = publicUrl };
        }

        var secret = Get("OIDC_CLIENT_SECRET");
        var secretFile = Get("OIDC_CLIENT_SECRET_FILE");
        if (secret.Length == 0 && secretFile.Length > 0)
        {
            try
            {
                secret = File.ReadAllText(secretFile).Trim();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add($"OIDC_CLIENT_SECRET_FILE cannot be read: {e.Message}");
            }
        }

        var clientId = Get("OIDC_CLIENT_ID");
        var settings = new SuiteSettings
        {
            Issuer = Url("OIDC_ISSUER"),
            ClientId = clientId.Length > 0 ? clientId : App,
            ClientSecret = secret,
            ProviderName = Get("OIDC_PROVIDER_NAME"),
            AllowLocalLogin = Flag("AUTH_LOCAL_LOGIN", true),
            SuiteUrl = Url("SUITE_URL"),
            SuiteInternalUrl = Url("SUITE_INTERNAL_URL"),
            DirectoryUrls = [.. Get("SUITE_DIRECTORY_URL").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(url => Checked("SUITE_DIRECTORY_URL", url)).Distinct(StringComparer.Ordinal)],
            ProjectsUrl = Url("SUITE_PROJECTS_URL"),
            InvoicedTimeUrl = Url("SUITE_INVOICED_TIME_URL"),
            AbsencesUrl = Url("SUITE_ABSENCES_URL"),
            PublicUrl = Url("PUBLIC_URL"),
        };
        if (settings.Enabled && settings.PublicUrl.Length == 0)
        {
            errors.Add("PUBLIC_URL is required with OIDC_ISSUER: the sign-in redirect address is built from it");
        }
        if (settings.Enabled && settings.ClientSecret.Length == 0)
        {
            errors.Add("OIDC_CLIENT_SECRET (or OIDC_CLIENT_SECRET_FILE) is required with OIDC_ISSUER");
        }
        if (!settings.Enabled && !settings.AllowLocalLogin)
        {
            errors.Add("AUTH_LOCAL_LOGIN=false needs single sign-on: set OIDC_ISSUER");
        }
        return errors.Count == 0 ? settings : throw new InvalidOperationException("Invalid configuration: " + string.Join("; ", errors) + ".");

        // A typing error must stop the start: it may never leave an installation connecting out, or a password form open.
        bool Flag(string key, bool fallback)
        {
            switch (Get(key).ToLowerInvariant())
            {
                case "":
                    return fallback;
                case "true" or "yes" or "1":
                    return true;
                case "false" or "no" or "0":
                    return false;
                default:
                    errors.Add($"{key} must be true or false");
                    return fallback;
            }
        }

        string Url(string key) => Checked(key, Get(key));

        string Checked(string key, string value)
        {
            value = value.TrimEnd('/');
            if (value.Length > 0 && !(Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
            {
                errors.Add($"{key} must start with https:// or http://");
            }
            return value;
        }
    }
}
