using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Timesheet.Localization;

/// <summary>
/// User interface texts in Finnish and English, from Localization/fi.json and Localization/en.json. Placeholders
/// use string.Format syntax ({0}). The language of a request is the user's own choice (see Program.cs).
/// </summary>
public sealed class Text
{
    public static readonly IReadOnlyList<string> Languages = ["fi", "en"];

    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> Strings = Load();

    /// <summary>The language of the current request or circuit: "fi" or "en".</summary>
    public static string CurrentLanguage => Normalize(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);

    public string this[string key] => Get(CurrentLanguage, key);

    public string this[string key, params object?[] args] => Format(CurrentLanguage, key, args);

    public static string Get(string language, string key) =>
        Strings[Normalize(language)].TryGetValue(key, out var value) ? value
        : Strings["en"].TryGetValue(key, out var fallback) ? fallback
        : key;

    public static string Format(string language, string key, params object?[] args) =>
        string.Format(Culture(language), Get(language, key), args);

    public static IReadOnlyDictionary<string, string> All(string language) => Strings[Normalize(language)];

    public static string Normalize(string? language) => language?.StartsWith("fi", StringComparison.OrdinalIgnoreCase) == true ? "fi" : "en";

    /// <summary>The culture used for dates and numbers: Finnish, or British English (day before month, 24-hour clock).</summary>
    public static CultureInfo Culture(string language) =>
        CultureInfo.GetCultureInfo(Normalize(language) == "fi" ? "fi-FI" : "en-GB");

    private static Dictionary<string, IReadOnlyDictionary<string, string>> Load()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>();
        foreach (var language in Languages)
        {
            using var stream = assembly.GetManifestResourceStream($"Timesheet.Localization.{language}.json")
                ?? throw new InvalidOperationException($"Missing translations for {language}.");
            result[language] = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
                ?? throw new InvalidOperationException($"Invalid translations for {language}.");
        }
        return result;
    }
}
