#:property TreatWarningsAsErrors=false
#:property RestorePackagesWithLockFile=false
#:property ManagePackageVersionsCentrally=false

// Checks the licence of every NuGet package in the lock files, direct and transitive, against an allow-list of
// permissive licences. Run after "dotnet restore":  dotnet run scripts/check-licenses.cs
using System.Text.Json;
using System.Xml.Linq;

string[] allowed = ["MIT", "Apache-2.0", "BSD-2-Clause", "BSD-3-Clause", "PostgreSQL", "ISC", "MS-PL"];

// Packages from Microsoft and the .NET Foundation that give a licence URL instead of an SPDX expression.
string[] allowedUrls =
[
    "https://licenses.nuget.org/MIT",
    "https://github.com/dotnet/corefx/blob/master/LICENSE.TXT",
    "https://dot.net/",
];

var root = Directory.GetCurrentDirectory();
var packagesRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

var packages = new SortedSet<(string Id, string Version)>();
foreach (var lockFile in Directory.EnumerateFiles(Path.Combine(root, "src"), "packages.lock.json", SearchOption.AllDirectories)
    .Concat(Directory.EnumerateFiles(Path.Combine(root, "tests"), "packages.lock.json", SearchOption.AllDirectories)))
{
    using var json = JsonDocument.Parse(File.ReadAllText(lockFile));
    foreach (var framework in json.RootElement.GetProperty("dependencies").EnumerateObject())
    {
        foreach (var package in framework.Value.EnumerateObject())
        {
            if (package.Value.GetProperty("type").GetString() is "Direct" or "Transitive" or "CentralTransitive"
                && package.Value.TryGetProperty("resolved", out var resolved))
            {
                packages.Add((package.Name, resolved.GetString()!));
            }
        }
    }
}

var problems = 0;
foreach (var (id, version) in packages)
{
    var nuspec = Path.Combine(packagesRoot, id.ToLowerInvariant(), version.ToLowerInvariant(), $"{id.ToLowerInvariant()}.nuspec");
    if (!File.Exists(nuspec))
    {
        Console.WriteLine($"MISSING  {id} {version}: run dotnet restore first");
        problems++;
        continue;
    }
    var metadata = XDocument.Load(nuspec).Root!.Elements().First(e => e.Name.LocalName == "metadata");
    var license = metadata.Elements().FirstOrDefault(e => e.Name.LocalName == "license");
    var licenseUrl = metadata.Elements().FirstOrDefault(e => e.Name.LocalName == "licenseUrl")?.Value;

    string text;
    bool ok;
    if (license?.Attribute("type")?.Value == "expression")
    {
        text = license.Value;
        var parts = text.Split([" OR ", " AND ", "(", ")"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ok = text.Contains(" OR ", StringComparison.Ordinal) ? parts.Any(allowed.Contains) : parts.All(allowed.Contains);
    }
    else
    {
        text = licenseUrl ?? "(none)";
        ok = allowedUrls.Contains(licenseUrl);
    }
    Console.WriteLine($"{(ok ? "ok      " : "REJECTED")} {id} {version}: {text}");
    problems += ok ? 0 : 1;
}

Console.WriteLine();
Console.WriteLine(problems == 0 ? $"All {packages.Count} packages have allowed licences." : $"{problems} package(s) need a review.");
return problems == 0 ? 0 : 1;
