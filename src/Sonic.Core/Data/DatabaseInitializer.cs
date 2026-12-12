using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sonic.Core.Abstractions;

namespace Sonic.Core.Data;

public interface IDatabaseInitializer
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Set when the database was damaged and moved aside: the path of the backup copy, so the UI can tell the user.</summary>
    string? RecoveredBackupPath { get; }
}

public sealed class DatabaseInitializer(
    IDbContextFactory<SonicDbContext> factory,
    IAppPaths paths,
    ILogger<DatabaseInitializer> logger) : IDatabaseInitializer
{
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;

    public string? RecoveredBackupPath { get; private set; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCorruption(ex))
        {
            // Only a really damaged database is moved aside (a locked file, a full disk or a failed migration must not
            // silently wipe the user's history): keep a copy and start fresh.
            logger.LogError(ex, "The database is damaged; backing it up and recreating {Path}", paths.DatabasePath);
            SqliteConnection.ClearAllPools();
            var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
            var backup = paths.DatabasePath + $".{stamp}.bak";
            if (File.Exists(paths.DatabasePath)) File.Move(paths.DatabasePath, backup);
            // The write-ahead log belongs to the damaged file; replaying it into a new database would corrupt it again.
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var side = paths.DatabasePath + suffix;
                if (File.Exists(side)) File.Move(side, backup + suffix, overwrite: true);
            }

            RecoveredBackupPath = backup;
            await MigrateAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Started with a new database; the damaged one was kept as {Backup}", backup);
        }
    }

    private static bool IsCorruption(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SqliteException { SqliteErrorCode: SqliteCorrupt or SqliteNotADatabase }) return true;
        }

        return false;
    }

    private async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
    }
}
