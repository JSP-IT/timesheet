using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Timesheet.Data;

/// <summary>Chooses SQLite or PostgreSQL from the configuration and registers the matching context.</summary>
public static class DatabaseProvider
{
    public static void AddTimesheetDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        var provider = (configuration["Database:Provider"] ?? "sqlite").Trim().ToLowerInvariant();
        var connectionString = configuration.GetConnectionString("Default");

        switch (provider)
        {
            case "sqlite":
                connectionString ??= "Data Source=timesheet.db";
                services.AddDbContextFactory<SqliteTimesheetDbContext>(o => o.UseSqlite(connectionString));
                services.AddSingleton<IDbContextFactory<TimesheetDbContext>, Adapter<SqliteTimesheetDbContext>>();
                break;
            case "postgres" or "postgresql" or "pgsql":
                if (string.IsNullOrWhiteSpace(connectionString))
                {
                    throw new InvalidOperationException("ConnectionStrings__Default is required for PostgreSQL.");
                }
                services.AddDbContextFactory<PostgresTimesheetDbContext>(o => o.UseNpgsql(connectionString));
                services.AddSingleton<IDbContextFactory<TimesheetDbContext>, Adapter<PostgresTimesheetDbContext>>();
                break;
            default:
                throw new InvalidOperationException($"Unknown Database:Provider '{provider}'. Use sqlite or postgres.");
        }
    }

    private sealed class Adapter<T>(IDbContextFactory<T> inner) : IDbContextFactory<TimesheetDbContext>
        where T : TimesheetDbContext
    {
        public TimesheetDbContext CreateDbContext() => inner.CreateDbContext();
    }
}

/// <summary>Used by "dotnet ef migrations add ... --context SqliteTimesheetDbContext".</summary>
public sealed class SqliteDesignTimeFactory : IDesignTimeDbContextFactory<SqliteTimesheetDbContext>
{
    public SqliteTimesheetDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqliteTimesheetDbContext>().UseSqlite("Data Source=design.db").Options);
}

/// <summary>Used by "dotnet ef migrations add ... --context PostgresTimesheetDbContext".</summary>
public sealed class PostgresDesignTimeFactory : IDesignTimeDbContextFactory<PostgresTimesheetDbContext>
{
    public PostgresTimesheetDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<PostgresTimesheetDbContext>().UseNpgsql("Host=localhost;Database=design").Options);
}
