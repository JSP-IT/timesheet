using Microsoft.EntityFrameworkCore;
using Timesheet.Auth;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Work;

namespace Timesheet;

/// <summary>A small fictitious company for trying the application out. Added only to a database without users.</summary>
public static partial class SampleData
{
    /// <summary>The password of every sample user. Documented in the README, so never use the sample data for real work.</summary>
    public const string Password = "sample-password";

    public static async Task AddAsync(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        await using var db = await services.GetRequiredService<IDbContextFactory<TimesheetDbContext>>().CreateDbContextAsync();
        if (await db.Users.AnyAsync())
        {
            return;
        }
        var settings = await db.Settings.SingleAsync();
        settings.OrganizationName = "Esimerkki Oy";
        User NewUser(string name, string email, UserRole role)
        {
            var user = new User { Name = name, Email = email, Role = role };
            AccountService.SetPassword(user, Password);
            db.Users.Add(user);
            return user;
        }
        NewUser("Aino Ylläpitäjä", "admin@example.com", UserRole.Admin);
        var lead = NewUser("Sami Esihenkilö", "supervisor@example.com", UserRole.Supervisor);
        var first = NewUser("Emma Esimerkki", "employee@example.com", UserRole.Employee);
        var second = NewUser("Otto Malli", "otto@example.com", UserRole.Employee);
        db.Teams.Add(new Team
        {
            Name = "Asiakasprojektit",
            Members = [new() { User = lead, IsLead = true }, new() { User = first }, new() { User = second }],
        });
        var acme = new Customer { Name = "Malliasiakas Oy" };
        var site = new Project { Name = "Verkkosivut", Code = "WEB", Customer = acme, BillableByDefault = true };
        var support = new Project { Name = "Tukipalvelu", Code = "TUKI", Customer = acme, BillableByDefault = true };
        var office = new Project { Name = "Sisäinen työ", Code = "INT" };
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
                    await entries.CreateAsync(actor, new() { Date = day, Start = new(8, 0), End = new(11, 30), ProjectId = site.Id, Description = "Suunnittelu ja toteutus", IsBillable = true });
                    await entries.CreateAsync(actor, new() { Date = day, Start = new(12, 0), End = new(15, 0), ProjectId = support.Id, Description = "Asiakkaan tukipyynnöt", IsBillable = true });
                    await entries.CreateAsync(actor, new() { Date = day, Minutes = 60, ProjectId = office.Id, Description = "Palaverit" });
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
