using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Timesheet.Domain;

namespace Timesheet.Data;

/// <summary>
/// The application's database. Each provider has its own subclass with its own migrations, because migrations are
/// provider-specific; the model is the same.
/// </summary>
public class TimesheetDbContext(DbContextOptions options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();

    public DbSet<Team> Teams => Set<Team>();

    public DbSet<TeamMember> TeamMembers => Set<TeamMember>();

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<Project> Projects => Set<Project>();

    public DbSet<TimeEntry> TimeEntries => Set<TimeEntry>();

    public DbSet<WeekSheet> WeekSheets => Set<WeekSheet>();

    public DbSet<WeekEvent> WeekEvents => Set<WeekEvent>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    public DbSet<Settings> Settings => Set<Settings>();

    public DbSet<EndedSession> EndedSessions => Set<EndedSession>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // Every DateTime in the model is UTC. SQLite does not store the kind, so it is restored on reading.
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(user =>
        {
            user.Property(u => u.Name).HasMaxLength(100);
            user.Property(u => u.Email).HasMaxLength(255);
            user.Property(u => u.PasswordHash).HasMaxLength(200);
            user.Property(u => u.Locale).HasMaxLength(5);
            user.Property(u => u.TimeZoneId).HasMaxLength(64);
            user.Property(u => u.SecurityStamp).HasMaxLength(64);
            user.Property(u => u.OidcSubject).HasMaxLength(255);
            user.HasIndex(u => u.Email).IsUnique();
            user.HasIndex(u => u.OidcSubject).IsUnique();
            user.Ignore(u => u.IsAdmin);
            user.Ignore(u => u.HasPassword);
        });

        modelBuilder.Entity<Team>(team =>
        {
            team.Property(t => t.Name).HasMaxLength(100);
            team.HasIndex(t => t.Name).IsUnique();
            team.HasIndex(t => t.Uid).IsUnique();
        });

        modelBuilder.Entity<TeamMember>(member =>
        {
            member.HasKey(m => new { m.TeamId, m.UserId });
            member.HasOne(m => m.Team).WithMany(t => t.Members).OnDelete(DeleteBehavior.Cascade);
            member.HasOne(m => m.User).WithMany(u => u.Memberships).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Customer>(customer =>
        {
            customer.Property(c => c.Name).HasMaxLength(200);
            customer.Property(c => c.BusinessId).HasMaxLength(50);
            customer.Property(c => c.SourceApp).HasMaxLength(40);
            customer.Property(c => c.SourceName).HasMaxLength(200);
            customer.Property(c => c.SourceUrl).HasMaxLength(500);
            customer.Property(c => c.SourceId).HasMaxLength(80);
            customer.Property(c => c.SourceTitle).HasMaxLength(200);
            customer.HasIndex(c => c.Name).IsUnique();
            customer.HasIndex(c => c.Uid).IsUnique();
        });

        modelBuilder.Entity<Project>(project =>
        {
            project.Property(p => p.Name).HasMaxLength(200);
            project.Property(p => p.Code).HasMaxLength(30);
            project.Property(p => p.SourceApp).HasMaxLength(40);
            project.Property(p => p.SourceId).HasMaxLength(80);
            project.Property(p => p.SourceTitle).HasMaxLength(200);
            project.Property(p => p.SourceUrl).HasMaxLength(500);
            project.HasIndex(p => new { p.SourceApp, p.SourceId }).IsUnique();
            project.HasIndex(p => p.Code).IsUnique();
            project.HasIndex(p => p.Uid).IsUnique();
            // Projects and customers with recorded time are deactivated, not deleted.
            project.HasOne(p => p.Customer).WithMany().OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TimeEntry>(entry =>
        {
            entry.Property(e => e.Description).HasMaxLength(TimeEntry.DescriptionMaxLength);
            entry.Property(e => e.TimeZoneId).HasMaxLength(64);
            entry.Property(e => e.Version).IsConcurrencyToken();
            entry.HasIndex(e => e.Uid).IsUnique();
            entry.HasIndex(e => new { e.UserId, e.WorkDate });
            entry.HasIndex(e => new { e.ProjectId, e.WorkDate });
            // One running timer per person.
            entry.HasIndex(e => e.UserId, Constraints.OneTimer).IsUnique().HasFilter("\"StartUtc\" IS NOT NULL AND \"EndUtc\" IS NULL");
            entry.HasOne(e => e.User).WithMany().OnDelete(DeleteBehavior.Restrict);
            entry.HasOne(e => e.Project).WithMany().OnDelete(DeleteBehavior.Restrict);
            entry.Ignore(e => e.IsRunning);
            entry.Ignore(e => e.Interval);
            entry.ToTable(t =>
            {
                t.HasCheckConstraint("CK_TimeEntries_Minutes",
                    "\"Minutes\" BETWEEN 0 AND 1440 AND (\"Minutes\" > 0 OR (\"StartUtc\" IS NOT NULL AND \"EndUtc\" IS NULL))");
                t.HasCheckConstraint("CK_TimeEntries_Times", "\"EndUtc\" IS NULL OR (\"StartUtc\" IS NOT NULL AND \"EndUtc\" > \"StartUtc\")");
            });
        });

        modelBuilder.Entity<WeekSheet>(sheet =>
        {
            sheet.Property(s => s.Version).IsConcurrencyToken();
            sheet.HasIndex(s => s.Uid).IsUnique();
            sheet.HasIndex(s => new { s.UserId, s.Monday }).IsUnique();
            sheet.HasIndex(s => new { s.Status, s.Monday });
            sheet.HasOne(s => s.User).WithMany().OnDelete(DeleteBehavior.Restrict);
            sheet.HasMany(s => s.Events).WithOne().HasForeignKey(e => e.WeekSheetId).OnDelete(DeleteBehavior.Cascade);
            sheet.Ignore(s => s.IsLocked);
        });

        modelBuilder.Entity<WeekEvent>(step =>
        {
            step.Property(e => e.ActorName).HasMaxLength(100);
            step.Property(e => e.Note).HasMaxLength(WeekSheet.NoteMaxLength);
            step.HasOne<User>().WithMany().HasForeignKey(e => e.ActorId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<AuditEntry>(entry =>
        {
            entry.Property(e => e.ActorName).HasMaxLength(100);
            entry.Property(e => e.Action).HasMaxLength(40);
            entry.Property(e => e.Target).HasMaxLength(60);
            entry.Property(e => e.Detail).HasMaxLength(AuditEntry.DetailMaxLength);
            entry.HasIndex(e => e.Utc);
            entry.HasIndex(e => new { e.SubjectId, e.Utc });
            entry.HasOne<User>().WithMany().HasForeignKey(e => e.ActorId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<EndedSession>(ended =>
        {
            ended.Property(e => e.SessionId).HasMaxLength(255);
            ended.Property(e => e.Subject).HasMaxLength(255);
            ended.HasIndex(e => e.SessionId);
            ended.HasIndex(e => e.Subject);
        });

        modelBuilder.Entity<Settings>(settings =>
        {
            settings.Property(s => s.Id).ValueGeneratedNever();
            settings.Property(s => s.OrganizationName).HasMaxLength(150);
            settings.Property(s => s.TimeZoneId).HasMaxLength(64);
            settings.Property(s => s.LastImportId).HasMaxLength(Domain.Settings.ImportIdMaxLength);
            settings.HasData(new Settings { Id = 1 });
        });
    }

    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcConverter() : ValueConverter<DateTime?, DateTime?>(
        v => v == null ? null : v.Value.Kind == DateTimeKind.Utc ? v : v.Value.ToUniversalTime(),
        v => v == null ? null : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc));
}

public sealed class SqliteTimesheetDbContext(DbContextOptions<SqliteTimesheetDbContext> options) : TimesheetDbContext(options);

public sealed class PostgresTimesheetDbContext(DbContextOptions<PostgresTimesheetDbContext> options) : TimesheetDbContext(options);
