using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore;

namespace DeutschTrainer.Core;

public static class CourseMigration
{
    // EnsureCreated cannot upgrade SQLite databases. Preserve all existing IDs and
    // scheduler/cache rows; legacy content and learners belong to German/English.
    public static async Task UpgradeCourses(this TrainerDb db, CancellationToken ct = default)
    {
        await db.Database.OpenConnectionAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var (table, column, definition) in new[] {
            ("RetryCards", "Practice", "INTEGER NOT NULL DEFAULT 0"),
            ("Cards", "CourseId", "TEXT NOT NULL DEFAULT 'de-en'"),
            ("Cards", "OwnerId", "INTEGER NOT NULL DEFAULT 0"),
            ("Learners", "CourseId", "TEXT NOT NULL DEFAULT 'de-en'"),
            ("Learners", "Onboarded", "INTEGER NOT NULL DEFAULT 0") })
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = tx.GetDbTransaction();
            command.CommandText = $"PRAGMA table_info({table});";
            bool exists = false;
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) exists |= reader.GetString(1) == column;
            if (!exists)
            {
                // Identifiers and definitions above are compile-time constants.
                command.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
                await command.ExecuteNonQueryAsync(ct);
            }
        }
        await tx.CommitAsync(ct);
    }
}
