using Microsoft.EntityFrameworkCore;
using Sonic.Core.Data;
using Sonic.Core.Models;

namespace Sonic.Core.Repositories;

public interface ITrackRepository
{
    Task<List<Track>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<List<Track>> GetByKeyAsync(string normalizedKey, CancellationToken cancellationToken = default);
    Task<Track> UpsertAsync(Track track, CancellationToken cancellationToken = default);
    Task UpsertManyAsync(IReadOnlyCollection<Track> tracks, CancellationToken cancellationToken = default);
}

public sealed class TrackRepository(IDbContextFactory<SonicDbContext> factory) : ITrackRepository
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public async Task<List<Track>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Tracks.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<Track>> GetByKeyAsync(string normalizedKey, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Tracks.AsNoTracking().Where(t => t.NormalizedKey == normalizedKey).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Track> UpsertAsync(Track track, CancellationToken cancellationToken = default)
    {
        await UpsertManyAsync([track], cancellationToken).ConfigureAwait(false);
        return track;
    }

    public async Task UpsertManyAsync(IReadOnlyCollection<Track> tracks, CancellationToken cancellationToken = default)
    {
        if (tracks.Count == 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var paths = tracks.Select(t => t.FilePath).ToList();
            var existing = await db.Tracks.Where(t => paths.Contains(t.FilePath))
                .ToDictionaryAsync(t => t.FilePath, StringComparer.OrdinalIgnoreCase, cancellationToken).ConfigureAwait(false);

            foreach (var track in tracks)
            {
                if (existing.TryGetValue(track.FilePath, out var row))
                {
                    // Preserve user-owned state that does not come from the file.
                    track.Id = row.Id;
                    track.DateAdded = row.DateAdded;
                    track.SourceUrl ??= row.SourceUrl;
                    db.Entry(row).CurrentValues.SetValues(track);
                }
                else
                {
                    track.Id = 0;
                    db.Tracks.Add(track);
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }
}
