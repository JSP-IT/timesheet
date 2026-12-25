using PdfSharp.Fonts;

namespace Timesheet.Reports;

/// <summary>
/// Serves the bundled Lato font (SIL Open Font License) for every family, so PDFs look the same on every platform and
/// need no fonts installed on the server.
/// </summary>
public sealed class LatoFontResolver : IFontResolver
{
    public const string FamilyName = "Lato";
    private const string Regular = "Lato#Regular";
    private const string Bold = "Lato#Bold";
    private static readonly Lock InitLock = new();
    private static bool initialized;

    public static void EnsureRegistered()
    {
        lock (InitLock)
        {
            if (!initialized)
            {
                GlobalFontSettings.FontResolver = new LatoFontResolver();
                initialized = true;
            }
        }
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic) =>
        bold ? new FontResolverInfo(Bold) : new FontResolverInfo(Regular, mustSimulateBold: false, mustSimulateItalic: italic);

    public byte[]? GetFont(string faceName)
    {
        var file = faceName == Bold ? "Lato-Bold.ttf" : "Lato-Regular.ttf";
        using var stream = typeof(LatoFontResolver).Assembly.GetManifestResourceStream($"Timesheet.Fonts.{file}")
            ?? throw new InvalidOperationException($"Embedded font {file} is missing.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
