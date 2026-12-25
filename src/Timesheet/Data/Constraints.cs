using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Timesheet.Data;

/// <summary>
/// Rules that the database keeps itself, also for requests at the same moment and for a program that bypasses the
/// application: a person's entries do not overlap, the entries of a submitted or approved week do not change, and the
/// steps of an approval and the audit trail are only added to. Deleting stays possible in the database, for retention
/// and example data; the services refuse to delete a locked entry. The texts are part of the first migration: a change
/// needs a new migration.
/// </summary>
public static class Constraints
{
    public const string OneTimer = "IX_TimeEntries_OneTimer";
    public const string Overlap = "entry_overlap";
    public const string Locked = "week_locked";
    public const string AppendOnly = "append_only";

    /// <summary>The namespace of the PostgreSQL advisory locks that put one person's changes in line.</summary>
    private const int LockSpace = 1414091092;

    public static IEnumerable<string> SqliteCreate()
    {
        foreach (var when in new[] { "INSERT", "UPDATE" })
        {
            var name = when.ToLowerInvariant();
            yield return $"""
                CREATE TRIGGER ts_overlap_{name} BEFORE {when} ON TimeEntries FOR EACH ROW
                WHEN NEW.StartUtc IS NOT NULL AND EXISTS (
                    SELECT 1 FROM TimeEntries e WHERE e.UserId = NEW.UserId AND e.Id <> NEW.Id AND e.StartUtc IS NOT NULL
                    AND e.StartUtc < COALESCE(NEW.EndUtc, '9999') AND COALESCE(e.EndUtc, '9999') > NEW.StartUtc)
                BEGIN SELECT RAISE(ABORT, '{Overlap}'); END;
                """;
            var rows = when == "INSERT" ? "(NEW.UserId, NEW.WorkDate)" : "(NEW.UserId, NEW.WorkDate), (OLD.UserId, OLD.WorkDate)";
            yield return $"""
                CREATE TRIGGER ts_locked_{name} BEFORE {when} ON TimeEntries FOR EACH ROW
                WHEN EXISTS (
                    WITH changed(UserId, WorkDate) AS (VALUES {rows})
                    SELECT 1 FROM WeekSheets s JOIN changed c ON c.UserId = s.UserId
                    WHERE s.Status IN (1, 2) AND c.WorkDate >= s.Monday AND c.WorkDate <= date(s.Monday, '+6 days'))
                BEGIN SELECT RAISE(ABORT, '{Locked}'); END;
                """;
        }
        yield return $"""
            CREATE TRIGGER ts_week_events BEFORE UPDATE ON WeekEvents FOR EACH ROW
            WHEN NEW.ActorId IS NOT NULL OR NEW.WeekSheetId IS NOT OLD.WeekSheetId OR NEW.Utc IS NOT OLD.Utc OR NEW.ActorName IS NOT OLD.ActorName
                OR NEW.Kind IS NOT OLD.Kind OR NEW.Note IS NOT OLD.Note OR NEW.Minutes IS NOT OLD.Minutes OR NEW.BillableMinutes IS NOT OLD.BillableMinutes
            BEGIN SELECT RAISE(ABORT, '{AppendOnly}'); END;
            """;
        yield return $"""
            CREATE TRIGGER ts_audit BEFORE UPDATE ON AuditEntries FOR EACH ROW
            WHEN NEW.ActorId IS NOT NULL OR NEW.Utc IS NOT OLD.Utc OR NEW.ActorName IS NOT OLD.ActorName OR NEW.Action IS NOT OLD.Action
                OR NEW.SubjectId IS NOT OLD.SubjectId OR NEW.Target IS NOT OLD.Target OR NEW.Detail IS NOT OLD.Detail
            BEGIN SELECT RAISE(ABORT, '{AppendOnly}'); END;
            """;
    }

    public static IEnumerable<string> PostgresCreate() =>
    [
        "CREATE EXTENSION IF NOT EXISTS btree_gist;",
        $"""
        ALTER TABLE "TimeEntries" ADD CONSTRAINT {Overlap} EXCLUDE USING gist
            ("UserId" WITH =, tstzrange("StartUtc", COALESCE("EndUtc", 'infinity')) WITH &&) WHERE ("StartUtc" IS NOT NULL);
        """,
        $"""
        CREATE FUNCTION ts_locked() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN
            PERFORM pg_advisory_xact_lock({LockSpace}, NEW."UserId");
            IF EXISTS (SELECT 1 FROM "WeekSheets" s WHERE s."UserId" = NEW."UserId" AND s."Status" IN (1, 2)
                    AND NEW."WorkDate" BETWEEN s."Monday" AND s."Monday" + 6)
                OR (TG_OP = 'UPDATE' AND EXISTS (SELECT 1 FROM "WeekSheets" s WHERE s."UserId" = OLD."UserId" AND s."Status" IN (1, 2)
                    AND OLD."WorkDate" BETWEEN s."Monday" AND s."Monday" + 6))
            THEN RAISE EXCEPTION '{Locked}'; END IF;
            RETURN NEW; END $$;
        """,
        """CREATE TRIGGER ts_locked BEFORE INSERT OR UPDATE ON "TimeEntries" FOR EACH ROW EXECUTE FUNCTION ts_locked();""",
        // Only the person of a step may be cleared, when their user is deleted.
        $"""
        CREATE FUNCTION ts_append_only() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN
            IF NEW."ActorId" IS NOT NULL OR (to_jsonb(NEW) - 'ActorId') IS DISTINCT FROM (to_jsonb(OLD) - 'ActorId')
            THEN RAISE EXCEPTION '{AppendOnly}'; END IF;
            RETURN NEW; END $$;
        """,
        """CREATE TRIGGER ts_week_events BEFORE UPDATE ON "WeekEvents" FOR EACH ROW EXECUTE FUNCTION ts_append_only();""",
        """CREATE TRIGGER ts_audit BEFORE UPDATE ON "AuditEntries" FOR EACH ROW EXECUTE FUNCTION ts_append_only();""",
    ];

    /// <summary>
    /// Puts the changes of one person's time in line until the transaction ends, so that a week is not submitted while an
    /// entry is being added to it. SQLite has one writer at a time and needs nothing.
    /// </summary>
    public static async Task LockPersonAsync(TimesheetDbContext db, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockSpace}, {userId})", ct);
        }
    }

    /// <summary>The rule the database refused a change for, or null for another error.</summary>
    public static string? Violated(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            var text = e switch
            {
                PostgresException { ConstraintName: { Length: > 0 } name } => name,
                PostgresException pg => pg.MessageText,
                SqliteException sqlite => sqlite.Message,
                _ => "",
            };
            foreach (var rule in new[] { Overlap, Locked, AppendOnly, OneTimer })
            {
                if (text.Contains(rule, StringComparison.Ordinal))
                {
                    return rule;
                }
            }
            // SQLite names the columns of a unique index, not the index.
            if (text.Contains("UNIQUE constraint failed: TimeEntries.UserId", StringComparison.Ordinal))
            {
                return OneTimer;
            }
        }
        return null;
    }
}
