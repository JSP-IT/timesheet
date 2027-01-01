using System.Globalization;
using System.Text;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using Timesheet.Core;
using Timesheet.Domain;
using Timesheet.Localization;
using Timesheet.Suite;
using Timesheet.Work;
using Text = Timesheet.Localization.Text;

namespace Timesheet.Reports;

/// <summary>A person's week as a CSV file for a spreadsheet and as a PDF for people.</summary>
public static class WeekReport
{
    private static readonly Color Muted = new(0x4b, 0x55, 0x63);
    private static readonly Color Rule = new(0xd1, 0xd5, 0xdb);
    private static readonly Color Stripe = new(0xf3, 0xf4, 0xf6);
    private static readonly Color Accent = new(0x0f, 0x76, 0x6e);

    public static byte[] Csv(WeekView week, string language)
    {
        ArgumentNullException.ThrowIfNull(week);
        string T(string key) => Text.Get(language, key);
        var lines = new List<string?[]>();
        void Line(params string?[] fields) => lines.Add(fields);
        Line(T("report.person"), T("week.week"), T("week.status"), T("entry.date"), T("entry.start"), T("entry.end"), T("report.time_zone"), T("entry.duration"),
            T("report.hours"), T("entry.customer"), T("entry.project"), T("report.code"), T("entry.billable"), T("entry.description"));
        foreach (var e in week.Entries.Where(e => !e.IsRunning))
        {
            Line(week.Person.Name, week.Week.ToString(), T("status." + week.Status.ToString().ToLowerInvariant()),
                e.WorkDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Instant(e, e.StartUtc), Instant(e, e.EndUtc), e.StartUtc is null ? "" : e.TimeZoneId,
                Duration.Format(e.Minutes), Duration.Hours(e.Minutes).ToString("0.00", Text.Culture(language)), e.Project?.Customer?.Name, e.Project?.Name, e.Project?.Code,
                T(e.IsBillable ? "app.yes" : "app.no"), e.Description);
        }
        return Csv(lines, language);
    }

    /// <summary>The approved billable entries that are shown, with what is known of their invoicing.</summary>
    public static byte[] Csv(IEnumerable<InvoicedRow> rows, string language)
    {
        ArgumentNullException.ThrowIfNull(rows);
        string T(string key) => Text.Get(language, key);
        return Csv([
            [T("entry.date"), T("report.person"), T("entry.customer"), T("entry.project"), T("report.code"), T("entry.description"), T("entry.duration"), T("report.hours"),
                T("invoiced.state"), T("invoiced.changed"), T("invoiced.invoice")],
            .. rows.Select(r => new[]
            {
                r.Entry.Date, r.Entry.Person, r.Entry.Customer?.Name, r.Entry.Project?.Name, r.Entry.Project?.Code, r.Entry.Description, Duration.Format(r.Entry.Minutes),
                Duration.Hours(r.Entry.Minutes).ToString("0.00", Text.Culture(language)), T(InvoicedShow.Key(r.State)),
                r.State is InvoicedState.Draft or InvoicedState.Issued ? T(r.Changed ? "app.yes" : "app.no") : "", r.Title,
            }),
        ], language);
    }

    /// <summary>UTF-8 with a byte order mark; semicolons and decimal commas in Finnish, commas and points in English, as those spreadsheets expect.</summary>
    private static byte[] Csv(IEnumerable<string?[]> lines, string language)
    {
        var separator = Text.Normalize(language) == "fi" ? ';' : ',';
        var text = new StringBuilder();
        foreach (var fields in lines)
        {
            text.Append(string.Join(separator, fields.Select(f => Field(f, separator)))).Append("\r\n");
        }
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text.ToString())];
    }

    /// <summary>One field, quoted when needed. Text that a spreadsheet would run as a formula gets a leading apostrophe.</summary>
    public static string Field(string? value, char separator)
    {
        var text = value ?? "";
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            text = "'" + text;
        }
        return text.IndexOfAny([separator, '"', '\n', '\r']) >= 0 ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : text;
    }

    public static byte[] Pdf(WeekView week, string organization, string language)
    {
        ArgumentNullException.ThrowIfNull(week);
        LatoFontResolver.EnsureRegistered();
        string T(string key) => Text.Get(language, key);
        var doc = new Document();
        doc.Info.Title = $"{T("report.title")} {week.Week} – {week.Person.Name}";
        var normal = doc.Styles[StyleNames.Normal]!;
        normal.Font.Name = LatoFontResolver.FamilyName;
        normal.Font.Size = 9.5;

        var section = doc.AddSection();
        section.PageSetup = doc.DefaultPageSetup.Clone();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.LeftMargin = section.PageSetup.RightMargin = Unit.FromMillimeter(18);
        section.PageSetup.TopMargin = section.PageSetup.BottomMargin = Unit.FromMillimeter(18);
        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Font.Size = 8;
        footer.Format.Font.Color = Muted;
        footer.AddText(T("app.footer") + "  ·  ");
        footer.AddPageField();
        footer.AddText(" / ");
        footer.AddNumPagesField();

        if (organization.Length > 0)
        {
            section.AddParagraph(organization).Format.Font.Color = Muted;
        }
        var title = section.AddParagraph($"{T("report.title")} – {week.Person.Name}");
        title.Format.Font.Size = 17;
        title.Format.Font.Bold = true;
        title.Format.Font.Color = Accent;
        section.AddParagraph($"{T("week.week")} {week.Week}  ·  {Formats.Date(week.Week.Monday, language)} – {Formats.Date(week.Week.Sunday, language)}");
        section.AddParagraph($"{T("week.status")}: {T("status." + week.Status.ToString().ToLowerInvariant())}");
        var totals = section.AddParagraph($"{T("week.total")} {Duration.Format(week.Minutes)}  ·  {T("week.billable")} {Duration.Format(week.BillableMinutes)}");
        totals.Format.Font.Bold = true;
        totals.Format.SpaceBefore = totals.Format.SpaceAfter = Unit.FromMillimeter(4);

        var table = NewTable(section, (24, T("entry.date")), (30, T("entry.time")), (18, T("entry.duration")), (48, T("entry.project")), (54, T("entry.description")));
        foreach (var e in week.Entries.Where(e => !e.IsRunning))
        {
            var project = e.Project is null ? "" : e.Project.Customer is null ? e.Project.Name : $"{e.Project.Customer.Name}: {e.Project.Name}";
            AddRow(table, Formats.Date(e.WorkDate, language), Times(e), Duration.Format(e.Minutes) + (e.IsBillable ? " *" : ""), project, e.Description);
        }
        var note = section.AddParagraph("* " + T("entry.billable"));
        note.Format.Font.Size = 8;
        note.Format.Font.Color = Muted;

        if (week.Events.Count > 0)
        {
            var heading = section.AddParagraph(T("week.history"));
            heading.Format.Font.Bold = true;
            heading.Format.SpaceBefore = Unit.FromMillimeter(6);
            var steps = NewTable(section, (38, "UTC"), (34, T("week.step")), (38, T("report.person")), (18, T("week.total")), (46, T("week.note")));
            foreach (var step in week.Events)
            {
                AddRow(steps, step.Utc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), T("step." + step.Kind.ToString().ToLowerInvariant()), step.ActorName,
                    Duration.Format(step.Minutes), step.Note ?? "");
            }
        }

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var stream = new MemoryStream();
        renderer.PdfDocument.Save(stream, false);
        return stream.ToArray();
    }

    /// <summary>"08:00–16:00" in the entry's own zone, "22:00–06:00 +1" over midnight, or empty for a duration.</summary>
    public static string Times(TimeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.StartUtc is not { } start)
        {
            return "";
        }
        var clock = Clock(entry);
        var from = clock.ToLocal(start);
        if (entry.EndUtc is not { } end)
        {
            return Formats.Time(from) + "–";
        }
        var to = clock.ToLocal(end);
        return $"{Formats.Time(from)}–{Formats.Time(to)}{(to.Date > from.Date ? " +1" : "")}";
    }

    public static ZoneClock Clock(TimeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new(ZoneClock.TryFindZone(entry.TimeZoneId, out var zone) ? zone : TimeZoneInfo.Utc, TimeProvider.System);
    }

    /// <summary>With the UTC offset, so that the repeated hour of the autumn is not ambiguous.</summary>
    private static string Instant(TimeEntry entry, DateTime? utc) => utc is { } value
        ? TimeZoneInfo.ConvertTime(new DateTimeOffset(value), Clock(entry).Zone).ToString("yyyy-MM-dd'T'HH:mmzzz", CultureInfo.InvariantCulture)
        : "";

    private static Table NewTable(Section section, params (double Millimeters, string Title)[] columns)
    {
        var table = section.AddTable();
        table.Borders.Bottom.Color = Rule;
        table.Borders.Bottom.Width = 0.5;
        table.TopPadding = table.BottomPadding = Unit.FromMillimeter(1);
        foreach (var (width, _) in columns)
        {
            table.AddColumn(Unit.FromMillimeter(width));
        }
        var header = table.AddRow();
        header.HeadingFormat = true;
        header.Shading.Color = Stripe;
        header.Format.Font.Bold = true;
        for (var i = 0; i < columns.Length; i++)
        {
            header.Cells[i].AddParagraph(columns[i].Title);
        }
        return table;
    }

    private static void AddRow(Table table, params string[] cells)
    {
        var row = table.AddRow();
        for (var i = 0; i < cells.Length; i++)
        {
            row.Cells[i].AddParagraph(cells[i]);
        }
    }
}
