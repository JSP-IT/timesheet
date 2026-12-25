using Microsoft.EntityFrameworkCore;
using Timesheet.Auth;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Work;

namespace Timesheet;

/// <summary>A small fictitious company for trying the application out, in Finnish or English. Added only to a database without users.</summary>
public static partial class SampleData
{
    /// <summary>The password of every sample user. Documented in the README, so never use the sample data for real work.</summary>
    public const string Password = "sample-password";

    public static async Task AddAsync(IServiceProvider services, string language)
    {
        ArgumentNullException.ThrowIfNull(services);
        string In(string finnish, string english) => language == "en" ? english : finnish;
        await using var db = await services.GetRequiredService<IDbContextFactory<TimesheetDbContext>>().CreateDbContextAsync();
        if (await db.Users.AnyAsync())
        {
            return;
        }
        var settings = await db.Settings.SingleAsync();
        settings.OrganizationName = In("Esimerkki Oy", "Example Ltd");
        User NewUser(string name, string email, UserRole role)
        {
            var user = new User { Name = name, Email = email, Role = role, Locale = language };
            AccountService.SetPassword(user, Password);
            db.Users.Add(user);
            return user;
        }
        NewUser(In("Aino Ylläpitäjä", "Aino Admin"), "admin@example.com", UserRole.Admin);
        var lead = NewUser(In("Sami Esihenkilö", "Sami Supervisor"), "supervisor@example.com", UserRole.Supervisor);
        var first = NewUser(In("Emma Esimerkki", "Emma Example"), "employee@example.com", UserRole.Employee);
        var second = NewUser(In("Otto Malli", "Otto Sample"), "otto@example.com", UserRole.Employee);
        db.Teams.Add(new Team
        {
            Name = In("Asiakasprojektit", "Customer projects"),
            Members = [new() { User = lead, IsLead = true }, new() { User = first }, new() { User = second }],
        });
        var acme = new Customer { Name = In("Malliasiakas Oy", "Sample Customer Ltd") };
        var site = new Project { Name = In("Verkkosivut", "Website"), Code = "WEB", Customer = acme, BillableByDefault = true };
        var support = new Project { Name = In("Tukipalvelu", "Support"), Code = In("TUKI", "SUP"), Customer = acme, BillableByDefault = true };
        var office = new Project { Name = In("Sisäinen työ", "Internal work"), Code = "INT" };
        db.Projects.AddRange(site, support, office);
        await db.SaveChangesAsync();

        // Through the services, so that the sample follows the same rules as real work: two weeks ago is approved,
        // last week waits for approval, and this week has the days before today.
        var entries = services.GetRequiredService<TimeEntryService>();
        var weeks = services.GetRequiredService<WeekService>();
        var today = services.GetRequiredService<ClockService>().In(TimeZoneInfo.FindSystemTimeZoneById(settings.TimeZoneId)).Today;
        var thisWeek = IsoWeek.Of(today);
        foreach (var user in new[] { first, second })
        {
            var actor = Actor.For(user);
            foreach (var week in new[] { thisWeek.AddWeeks(-2), thisWeek.AddWeeks(-1), thisWeek })
            {
                foreach (var day in week.Days.Take(5).Where(d => d < today))
                {
                    await entries.CreateAsync(actor, new() { Date = day, Start = new(8, 0), End = new(11, 30), ProjectId = site.Id, Description = In("Suunnittelu ja toteutus", "Design and development"), IsBillable = true });
                    await entries.CreateAsync(actor, new() { Date = day, Start = new(12, 0), End = new(15, 0), ProjectId = support.Id, Description = In("Asiakkaan tukipyynnöt", "Support requests"), IsBillable = true });
                    await entries.CreateAsync(actor, new() { Date = day, Minutes = 60, ProjectId = office.Id, Description = In("Palaverit", "Meetings") });
                }
                if (week != thisWeek)
                {
                    await weeks.SubmitAsync(actor, week, (await weeks.GetAsync(actor, user.Id, week)).Version);
                }
            }
            var approver = Actor.For(lead);
            var oldest = thisWeek.AddWeeks(-2);
            await weeks.ApproveAsync(approver, user.Id, oldest, (await weeks.GetAsync(approver, user.Id, oldest)).Version);
        }
        Added(services.GetRequiredService<ILoggerFactory>().CreateLogger("Timesheet.SampleData"));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sample data added. Its users have a published password: do not use this database for real work.")]
    private static partial void Added(ILogger logger);
}
