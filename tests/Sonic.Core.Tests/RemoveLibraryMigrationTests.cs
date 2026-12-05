using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Sonic.Core.Data;

namespace Sonic.Core.Tests;

/// <summary>The migration that drops library-only columns must keep downloaded songs and their playlist links.</summary>
public sealed class RemoveLibraryMigrationTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "sonic-migration-" + Guid.NewGuid().ToString("N") + ".db");

    [Fact]
    public async Task Upgrading_keeps_tracks_and_playlist_links()
    {
        var options = new DbContextOptionsBuilder<SonicDbContext>().UseSqlite($"Data Source={_path}").Options;
        await using (var db = new SonicDbContext(options))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261117213130_VideoDownloads");
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO Tracks (Id, FilePath, Title, DurationSeconds, Bitrate, SampleRate, FileSize, Extension, DateAdded, FileModified, IsFavorite, NormalizedKey)
                VALUES (7, 'C:\music\a.mp3', 'Song A', 180, 320, 44100, 1000, 'MP3', '2026-01-01', '2026-01-01', 1, 'artist|song a');
                INSERT INTO Playlists (Id, Name, SourceType, CreatedAt, UpdatedAt) VALUES (1, 'Mix', 'Local', '2026-01-01', '2026-01-01');
                INSERT INTO PlaylistEntries (Id, PlaylistId, Position, TrackId, Title, DurationSeconds, AddedAt)
                VALUES (1, 1, 0, 7, 'Song A', 180, '2026-01-01');
                """);
        }

        await using (var db = new SonicDbContext(options))
        {
            await db.Database.MigrateAsync();
            var track = Assert.Single(await db.Tracks.ToListAsync());
            Assert.Equal(7, track.Id);
            Assert.Equal("Song A", track.Title);
            var entry = Assert.Single(await db.PlaylistEntries.ToListAsync());
            Assert.Equal(7, entry.TrackId);
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }
}
