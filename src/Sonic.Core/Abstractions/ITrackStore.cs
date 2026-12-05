using Sonic.Core.Models;

namespace Sonic.Core.Abstractions;

/// <summary>
/// Remembers the audio files Sonic downloaded or linked to playlists, so playlists and the player can find
/// them and repeat downloads can be skipped. It never scans folders on its own.
/// </summary>
public interface ITrackStore
{
    Task<IReadOnlyList<Track>> GetTracksAsync(CancellationToken cancellationToken = default);

    /// <summary>Records or refreshes a single file, returning its entry.</summary>
    Task<Track?> ImportFileAsync(string path, string? sourceUrl = null, CancellationToken cancellationToken = default);

    Task<Track?> FindByKeyAsync(string? artist, string? title, CancellationToken cancellationToken = default);
}
