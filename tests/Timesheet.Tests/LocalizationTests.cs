using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Timesheet.Domain;
using Timesheet.Localization;

namespace Timesheet.Tests;

public sealed partial class LocalizationTests
{
    [Fact]
    public void Finnish_and_English_have_the_same_keys_and_placeholders()
    {
        var (en, fi) = (Text.All("en"), Text.All("fi"));
        Assert.Equal(en.Keys.Order(), fi.Keys.Order());
        foreach (var (key, value) in en)
        {
            Assert.False(string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(fi[key]), key);
            Assert.Equal(Placeholder().Matches(value).Select(m => m.Value).Order(), Placeholder().Matches(fi[key]).Select(m => m.Value).Order());
        }
    }

    [Fact]
    public void Every_text_and_refusal_in_the_code_exists_and_every_text_is_used()
    {
        var code = string.Concat(Directory.EnumerateFiles(Source(), "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal)).Select(File.ReadAllText));
        var texts = Text.All("en");
        var refusals = Refusal().Matches(code).Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.Contains("overlap", refusals);
        Assert.Equal([], refusals.Where(k => !texts.ContainsKey("error." + k)));
        Assert.Equal([], Key().Matches(code).Select(m => m.Groups[1].Value).Where(k => !k.EndsWith('.') && !texts.ContainsKey(k)).Distinct());

        string[] built = ["error.", "status.", "step.", "role.", "language.", "action.", "suite.feed.", "suite.kind.", "demo."];
        Assert.Equal([], texts.Keys.Where(k => !built.Any(k.StartsWith) && !code.Contains($"\"{k}\"", StringComparison.Ordinal)));
    }

    [Fact]
    public void Every_value_shown_to_people_has_a_name()
    {
        var texts = Text.All("en");
        Assert.All(Enum.GetNames<WeekStatus>(), n => Assert.Contains("status." + n.ToLowerInvariant(), texts));
        Assert.All(Enum.GetNames<WeekEventKind>(), n => Assert.Contains("step." + n.ToLowerInvariant(), texts));
        Assert.All(Enum.GetNames<UserRole>(), n => Assert.Contains("role." + n.ToLowerInvariant(), texts));
    }

    private static string Source([CallerFilePath] string file = "") => Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "src", "Timesheet");

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex("(?:WorkException|Check|Refuse)\\(\"([a-z_]+)\"\\)")]
    private static partial Regex Refusal();

    [GeneratedRegex("\\bT(?:\\[|\\()\"([a-z_.]+)\"")]
    private static partial Regex Key();
}
