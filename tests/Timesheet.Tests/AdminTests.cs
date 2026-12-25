using System.Text;
using Microsoft.EntityFrameworkCore;
using Timesheet.Domain;
using Timesheet.Reports;
using Timesheet.Work;
using static Timesheet.Tests.TestApp;

namespace Timesheet.Tests;

public sealed class AdminTests
{
    [Fact]
    public async Task Only_an_administrator_manages_users_teams_and_projects()
    {
        await using var app = await CreateAsync();
        foreach (var role in new[] { UserRole.Employee, UserRole.Supervisor })
        {
            var actor = await app.PersonAsync(role.ToString(), role);
            await RefusedAsync("forbidden", () => app.Admin.UsersAsync(actor));
            await RefusedAsync("forbidden", () => app.Admin.TeamsAsync(actor));
            await RefusedAsync("forbidden", () => app.Admin.SaveUserAsync(actor, actor.UserId, new() { Name = "X", Email = "x@example.com", Role = UserRole.Admin }));
            await RefusedAsync("forbidden", () => app.Admin.SaveTeamAsync(actor, null, new() { Name = "Mine", LeadIds = [actor.UserId] }));
            await RefusedAsync("forbidden", () => app.Admin.SaveProjectAsync(actor, null, new() { Name = "Mine" }));
        }
    }

    [Fact]
    public async Task Users_are_validated_and_the_password_stays_out_of_the_audit_log()
    {
        await using var app = await CreateAsync();
        var admin = await app.PersonAsync("Ada", UserRole.Admin);
        UserForm Form(string email, string password = "a long password") => new() { Name = "Eero", Email = email, Password = password };

        await RefusedAsync("email", () => app.Admin.SaveUserAsync(admin, null, Form("not an address")));
        await RefusedAsync("email_taken", () => app.Admin.SaveUserAsync(admin, null, Form("ADA@example.com")));
        await RefusedAsync("password", () => app.Admin.SaveUserAsync(admin, null, Form("eero@example.com", "short")));
        await RefusedAsync("name", () => app.Admin.SaveUserAsync(admin, null, new() { Name = " ", Email = "eero@example.com" }));
        await RefusedAsync("own_account", () => app.Admin.SaveUserAsync(admin, admin.UserId, new() { Name = "Ada", Email = "ada@example.com", Role = UserRole.Employee }));
        await app.Admin.SaveUserAsync(admin, null, Form(" Eero@Example.com "));

        await using var db = await app.DbAsync();
        var eero = await db.Users.SingleAsync(u => u.Email == "eero@example.com");
        Assert.True(eero.HasPassword);
        var audit = await db.AuditEntries.SingleAsync();
        Assert.Equal((eero.Id, admin.UserId), (audit.SubjectId, audit.ActorId));
        Assert.DoesNotContain("a long password", audit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Projects_share_a_customer_and_a_code_is_used_once()
    {
        await using var app = await CreateAsync();
        var admin = await app.PersonAsync("Ada", UserRole.Admin);
        await app.Admin.SaveProjectAsync(admin, null, new() { Name = "Site", Code = "A-1", CustomerName = "Acme" });
        await app.Admin.SaveProjectAsync(admin, null, new() { Name = "Shop", Code = "A-2", CustomerName = " Acme ", IsActive = false });
        await RefusedAsync("code_taken", () => app.Admin.SaveProjectAsync(admin, null, new() { Name = "Other", Code = "A-1" }));

        await using var db = await app.DbAsync();
        Assert.Equal(1, await db.Customers.CountAsync());
        Assert.Equal(["Site"], (await app.Admin.ProjectsAsync(openOnly: true)).Select(p => p.Name));
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("-5", "'-5")]
    [InlineData("a;b", "\"a;b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("=a;b", "\"'=a;b\"")]
    [InlineData(null, "")]
    public void Csv_fields_are_quoted_and_cannot_run_as_formulas(string? value, string expected) => Assert.Equal(expected, WeekReport.Field(value, ';'));

    [Fact]
    public async Task The_csv_has_the_hours_and_instants_of_the_week()
    {
        await using var app = await CreateAsync();
        var eero = await app.PersonAsync("Eero");
        var project = await app.ProjectAsync("Site");
        await app.Entries.CreateAsync(eero, new() { Date = Today, Start = new(8, 0), End = new(9, 30), ProjectId = project.Id, IsBillable = true, Description = "Ääkköset; ja muut" });

        var bytes = WeekReport.Csv(await app.Weeks.GetAsync(eero, eero.UserId, Week), "fi");
        var lines = Encoding.UTF8.GetString(bytes).TrimStart('\ufeff').Split("\r\n");

        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        Assert.Equal("Eero;2027-W06;Avoin;2027-02-10;2027-02-10T08:00+02:00;2027-02-10T09:30+02:00;Europe/Helsinki;1:30;1,50;Site customer;Site;;Kyllä;\"Ääkköset; ja muut\"", lines[1]);
    }

    [Fact]
    public async Task Settings_and_time_zones_are_checked()
    {
        await using var app = await CreateAsync();
        var admin = await app.PersonAsync("Ada", UserRole.Admin);
        var eero = await app.PersonAsync("Eero");
        await RefusedAsync("forbidden", () => app.Admin.SaveSettingsAsync(eero, "Mine", "Europe/Helsinki"));
        await RefusedAsync("forbidden", () => app.Admin.AuditAsync(eero, null, 10));
        await RefusedAsync("time_zone", () => app.Admin.SaveSettingsAsync(admin, "Acme", "Mars/Base"));
        await RefusedAsync("time_zone", () => app.Admin.SaveSettingsAsync(admin, "Acme", " "));
        await RefusedAsync("time_zone", () => app.Admin.SaveOwnTimeZoneAsync(eero, "Mars/Base"));

        await app.Admin.SaveSettingsAsync(admin, "Acme", "Europe/Stockholm");
        await app.Admin.SaveOwnTimeZoneAsync(eero, "America/New_York");
        Assert.Equal(new DateTime(2027, 2, 10, 5, 0, 0), (await app.Clocks.ForAsync(eero)).ToLocal(app.Time.Now.UtcDateTime));
        await app.Admin.SaveOwnTimeZoneAsync(eero, "");
        Assert.Equal(new DateTime(2027, 2, 10, 11, 0, 0), (await app.Clocks.ForAsync(eero)).ToLocal(app.Time.Now.UtcDateTime));

        var newest = await app.Admin.AuditAsync(admin, null, 2);
        Assert.Equal(["user.time_zone", "user.time_zone"], newest.Select(a => a.Action));
        Assert.Equal(["settings.saved"], (await app.Admin.AuditAsync(admin, newest[^1].Id, 2)).Select(a => a.Action));
    }

    [Fact]
    public async Task A_person_exports_their_own_data_and_only_an_administrator_someone_elses()
    {
        await using var app = await CreateAsync();
        var admin = await app.PersonAsync("Ada", UserRole.Admin);
        var lead = await app.PersonAsync("Sanna", UserRole.Supervisor);
        var eero = await app.PersonAsync("Eero");
        await app.TeamAsync("North", lead, eero);
        await app.Entries.CreateAsync(eero, new() { Date = Today, Minutes = 60, Description = "Eeron työ" });
        await app.Entries.CreateAsync(lead, new() { Date = Today, Minutes = 60, Description = "Lead's own" });

        await RefusedAsync("not_found", () => app.PersonalData.ExportAsync(lead, eero.UserId));
        await RefusedAsync("not_found", () => app.PersonalData.ExportAsync(eero, lead.UserId));
        var own = Encoding.UTF8.GetString(await app.PersonalData.ExportAsync(eero, eero.UserId));
        Assert.Contains("Eeron työ", own, StringComparison.Ordinal);
        Assert.DoesNotContain("Lead's own", own, StringComparison.Ordinal);
        Assert.DoesNotContain("password", own, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("stamp", own, StringComparison.OrdinalIgnoreCase);

        await app.PersonalData.ExportAsync(admin, eero.UserId);
        Assert.Equal(("personal_data.exported", (int?)eero.UserId), (await app.Admin.AuditAsync(admin, null, 1)).Select(a => (a.Action, a.SubjectId)).Single());
    }

    [Theory]
    [InlineData("fi", "Esimerkki Oy")]
    [InlineData("en", "Example Ltd")]
    public async Task The_sample_company_is_added_once_and_only_to_an_empty_database(string language, string organization)
    {
        await using var app = await CreateAsync();
        await SampleData.AddAsync(app.Services, language);
        await SampleData.AddAsync(app.Services, language);
        await using (var db = await app.DbAsync())
        {
            Assert.Equal(4, await db.Users.CountAsync());
            Assert.All(await db.Users.ToListAsync(), user => Assert.Equal(language, user.Locale));
            Assert.Equal(organization, (await db.Settings.SingleAsync()).OrganizationName);
            Assert.Equal([WeekStatus.Submitted, WeekStatus.Submitted, WeekStatus.Approved, WeekStatus.Approved],
                (await db.WeekSheets.Where(s => s.Status != WeekStatus.Open).Select(s => s.Status).ToListAsync()).Order());
        }
        await using var used = await CreateAsync();
        await used.PersonAsync("Ada", UserRole.Admin);
        await SampleData.AddAsync(used.Services, language);
        await using var other = await used.DbAsync();
        Assert.Equal(1, await other.Users.CountAsync());
    }
}
