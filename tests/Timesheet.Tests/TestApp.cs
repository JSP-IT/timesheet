using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Timesheet.Auth;
using Timesheet.Core;
using Timesheet.Data;
using Timesheet.Domain;
using Timesheet.Suite;
using Timesheet.Work;

namespace Timesheet.Tests;

public sealed class ManualTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// The services on a database of their own: a copy of one migrated database, so that a test does not run the migrations.
/// SQLite by default; with TS_TEST_POSTGRES set to a connection string, PostgreSQL.
/// </summary>
public sealed class TestApp : IAsyncDisposable
{
    /// <summary>Wednesday 10 February 2027, 12:00 in Helsinki (UTC+2).</summary>
    public static readonly DateTimeOffset StartTime = new(2027, 2, 10, 10, 0, 0, TimeSpan.Zero);

    public static readonly DateOnly Today = new(2027, 2, 10);

    public static readonly IsoWeek Week = IsoWeek.Of(Today);

    private static readonly string? Server = Environment.GetEnvironmentVariable("TS_TEST_POSTGRES");
    private static readonly Lazy<Task<string>> Template = new(CreateTemplateAsync);
    private static readonly SemaphoreSlim Copying = new(1);

    private readonly ServiceProvider provider;
    private readonly string database;

    private TestApp(ServiceProvider provider, string database) => (this.provider, this.database) = (provider, database);

    public static bool UsesPostgres => !string.IsNullOrEmpty(Server);

    public ManualTime Time => provider.GetRequiredService<ManualTime>();

    public TimeEntryService Entries => provider.GetRequiredService<TimeEntryService>();

    public IServiceProvider Services => provider;

    public ClockService Clocks => provider.GetRequiredService<ClockService>();

    public PersonalDataService PersonalData => provider.GetRequiredService<PersonalDataService>();

    public AccountService Accounts => provider.GetRequiredService<AccountService>();

    public AdminService Admin => provider.GetRequiredService<AdminService>();

    public WeekService Weeks => provider.GetRequiredService<WeekService>();

    public Task<TimesheetDbContext> DbAsync() => provider.GetRequiredService<IDbContextFactory<TimesheetDbContext>>().CreateDbContextAsync();

    public static async Task<TestApp> CreateAsync()
    {
        var name = await CreateDatabaseAsync();
        return new(Provider(name), name);
    }

    /// <summary>The services on a database that has only the migrations up to the given one, as an earlier version left it.</summary>
    public static async Task<TestApp> CreateAtAsync(string migration)
    {
        var name = NewName();
        var app = new TestApp(Provider(name), name);
        await using var db = await app.DbAsync();
        await db.GetService<IMigrator>().MigrateAsync(migration);
        return app;
    }

    /// <summary>A migrated, empty database for the caller to delete with <see cref="DropDatabaseAsync"/>.</summary>
    internal static async Task<string> CreateDatabaseAsync()
    {
        var template = await Template.Value;
        var name = NewName();
        if (UsesPostgres)
        {
            // PostgreSQL copies a database only while nobody else copies it.
            await Copying.WaitAsync();
            try
            {
                await AdminAsync($"CREATE DATABASE \"{name}\" TEMPLATE \"{template}\"");
            }
            finally
            {
                Copying.Release();
            }
        }
        else
        {
            File.Copy(template, name);
        }
        return name;
    }

    public async Task<Actor> PersonAsync(string name, UserRole role = UserRole.Employee, string? zone = null)
    {
        await using var db = await DbAsync();
        var user = new User { Name = name, Email = name.ToLowerInvariant() + "@example.com", Role = role, TimeZoneId = zone };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return Actor.For(user);
    }

    public async Task<Team> TeamAsync(string name, Actor? lead, params Actor[] members)
    {
        await using var db = await DbAsync();
        var team = new Team { Name = name, Members = [.. members.Select(m => new TeamMember { UserId = m.UserId })] };
        if (lead is not null)
        {
            team.Members.Add(new TeamMember { UserId = lead.UserId, IsLead = true });
        }
        db.Teams.Add(team);
        await db.SaveChangesAsync();
        return team;
    }

    public async Task<Project> ProjectAsync(string name, bool isActive = true)
    {
        await using var db = await DbAsync();
        var project = new Project { Name = name, IsActive = isActive, Customer = new Customer { Name = name + " customer" } };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    public static EntryForm At(string start, string end, DateOnly? date = null) =>
        new() { Date = date ?? Today, Start = TimeOnly.Parse(start, null), End = TimeOnly.Parse(end, null) };

    public static EntryForm For(int minutes, DateOnly? date = null) => new() { Date = date ?? Today, Minutes = minutes };

    public static async Task RefusedAsync(string key, Func<Task> action) => Assert.Equal(key, (await Assert.ThrowsAsync<WorkException>(action)).Key);

    public async ValueTask DisposeAsync()
    {
        await provider.DisposeAsync();
        await DropDatabaseAsync(database);
    }

    /// <summary>How many connections are open to a PostgreSQL database.</summary>
    internal static async Task<long> ConnectionsAsync(string database)
    {
        await using var connection = new NpgsqlConnection(Server);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname = @name", connection);
        command.Parameters.AddWithValue("name", database);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    internal static async Task DropDatabaseAsync(string database)
    {
        if (UsesPostgres)
        {
            await AdminAsync($"DROP DATABASE \"{database}\" WITH (FORCE)");
            return;
        }
        foreach (var file in new[] { database, database + "-wal", database + "-shm" })
        {
            File.Delete(file);
        }
    }

    private static string NewName() =>
        UsesPostgres ? $"ts_test_{Guid.NewGuid():N}" : Path.Combine(Path.GetTempPath(), $"ts-test-{Guid.NewGuid():N}.db");

    private static async Task<string> CreateTemplateAsync()
    {
        var name = NewName();
        await using (var services = Provider(name))
        await using (var db = await services.GetRequiredService<IDbContextFactory<TimesheetDbContext>>().CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (UsesPostgres)
            {
                AdminAsync($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)").GetAwaiter().GetResult();
            }
            else
            {
                File.Delete(name);
            }
        };
        return name;
    }

    internal static Dictionary<string, string?> Settings(string database) =>
        UsesPostgres
            ? new()
            {
                ["Database:Provider"] = "postgres",
                ["ConnectionStrings:Default"] = new NpgsqlConnectionStringBuilder(Server) { Database = database, Pooling = false }.ConnectionString,
            }
            : new()
            {
                ["ConnectionStrings:Default"] = new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ConnectionString,
            };

    private static ServiceProvider Provider(string database)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTimesheetDatabase(new ConfigurationBuilder().AddInMemoryCollection(Settings(database)).Build());
        services.AddSingleton(new ManualTime(StartTime));
        services.AddSingleton<TimeProvider>(sp => sp.GetRequiredService<ManualTime>());
        services.AddSingleton(new SuiteSettings());
        services.AddSingleton<AccountService>();
        services.AddWorkServices();
        return services.BuildServiceProvider();
    }

    private static async Task AdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Server) { Database = "postgres", Pooling = false }.ConnectionString);
        await connection.OpenAsync();
#pragma warning disable CA2100 // Only names this class made up.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }
}
