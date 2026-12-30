using System.Text.RegularExpressions;
using Timesheet.Localization;
using Timesheet.Suite;

namespace Timesheet.Tests;

/// <summary>The apps of the suite have a Finnish name in Finnish and an English one in English, never a mix.</summary>
public sealed partial class SuiteAppNamesTests
{
    // No name of an app or of the suite starts with "JSP-"; only the maker is JSP-IT Solutions.
    [GeneratedRegex("JSP-(?!IT Solutions)")]
    private static partial Regex ProductPrefix();

    [Theory]
    [InlineData("business-calendar", "Business Calendar", "Vuosikello")]
    [InlineData("business-checklists", "Business Checklists", "Tarkistuslistat")]
    [InlineData("cashflow-planner", "Cashflow Planner", "Kassavirtasuunnittelu")]
    [InlineData("contract-reminder", "Contract Reminder", "Sopimusmuistuttaja")]
    [InlineData("csv-excel-toolbox", "CSV and Excel Toolbox", "CSV- ja Excel-työkalut")]
    [InlineData("customer-management", "Customer Management", "Asiakkuudenhallinta")]
    [InlineData("document-expiry-tracker", "Document Expiry Tracker", "Asiakirjaseuranta")]
    [InlineData("employee-onboarding", "Employee Onboarding", "Perehdytys")]
    [InlineData("equipment-checkout", "Equipment Checkout", "Lainausrekisteri")]
    [InlineData("expense-calculator", "Expense Calculator", "Kululaskuri")]
    [InlineData("handover-log", "Handover Log", "Vuoronvaihto")]
    [InlineData("invoicing", "Invoicing", "Laskutus")]
    [InlineData("meeting-minutes", "Meeting Minutes", "Kokousmuistio")]
    [InlineData("mileage-tracker", "Mileage Tracker", "Ajopäiväkirja")]
    [InlineData("office-booking", "Office Booking", "Tilavaraus")]
    [InlineData("price-list-builder", "Price List Builder", "Hinnastotyökalu")]
    [InlineData("project-management", "Project Management", "Projektinhallinta")]
    [InlineData("quotation-calculator", "Quotation Calculator", "Tarjouslaskuri")]
    [InlineData("staff-manager", "Staff Manager", "Henkilöstö")]
    [InlineData("stock-counter", "Stock Counter", "Inventaariolaskuri")]
    [InlineData("timesheet", "Timesheet", "Tuntikirjaus")]
    public void An_app_is_called_by_the_name_of_the_language(string app, string english, string finnish)
    {
        Assert.Equal(english, SuiteApps.Name(app, "en"));
        Assert.Equal(finnish, SuiteApps.Name(app, "fi"));
    }

    [Fact]
    public void Every_app_of_the_suite_is_known_and_an_unknown_one_is_shown_by_its_id()
    {
        Assert.Equal(21, SuiteApps.Ids.Count);
        Assert.Null(SuiteApps.Known("some-new-app", "fi"));
        Assert.Equal("some-new-app", SuiteApps.Name("some-new-app", "fi"));
    }

    [Theory]
    [InlineData("fi", "en")]
    [InlineData("en", "fi")]
    public void The_texts_have_only_the_names_of_their_own_language(string language, string other)
    {
        var texts = Text.All(language);
        var foreign = SuiteApps.Ids.Select(id => SuiteApps.Name(id, other)).ToList();

        Assert.Equal(SuiteApps.Name("timesheet", language), texts["app.name"]);
        Assert.Empty(texts.Where(t => ProductPrefix().IsMatch(t.Value)
            || foreign.Any(name => t.Value.Contains(name, StringComparison.Ordinal))).Select(t => $"{t.Key}: {t.Value}"));
    }
}
