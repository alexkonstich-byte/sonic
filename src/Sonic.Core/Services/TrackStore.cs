using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Sonic.Core.Abstractions;
using Sonic.Core.Helpers;
using Sonic.Core.Models;
using Sonic.Core.Repositories;

namespace Sonic.Core.Services;

public sealed class TrackStore(
    ITrackRepository tracks,
    IMetadataService metadata,
    IAppPaths paths,
    ILogger<TrackStore> logger) : ITrackStore
{
    public async Task<IReadOnlyList<Track>> GetTracksAsync(CancellationToken cancellationToken = default) =>
        await tracks.GetAllAsync(cancellationToken).ConfigureAwait(false);

    public async Task<Track?> ImportFileAsync(string path, string? sourceUrl = null, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path) || !FileNameHelper.IsAudioFile(path)) return null;
        var track = await Task.Run(() => BuildTrack(Path.GetFullPath(path), sourceUrl), cancellationToken).ConfigureAwait(false);
        await tracks.UpsertAsync(track, cancellationToken).ConfigureAwait(false);
        return track;
    }

    public async Task<Track?> FindByKeyAsync(string? artist, string? title, CancellationToken cancellationToken = default)
    {
        var key = TitleParser.NormalizeKey(artist, title);
        if (key.StartsWith('|') || key.EndsWith('|')) return null;
        var matches = await tracks.GetByKeyAsync(key, cancellationToken).ConfigureAwait(false);
        return matches.FirstOrDefault(t => File.Exists(t.FilePath));
    }

    /// <summary>Reads a file into a <see cref="Track"/>, caching its artwork. Runs on a background thread.</summary>
    private Track BuildTrack(string path, string? sourceUrl)
    {
        var info = new FileInfo(path);
        var meta = metadata.Read(path, includeArtwork: true);
        var title = string.IsNullOrWhiteSpace(meta.Title) ? Path.GetFileNameWithoutExtension(path) : meta.Title!;
        var artist = meta.Artist;

        // Untagged files named "Artist - Title.ext" still get sensible values.
        if (string.IsNullOrWhiteSpace(meta.Title) && string.IsNullOrWhiteSpace(artist) &&
            TitleParser.TrySplitArtistTitle(title, out var a, out var t))
        {
            artist = a;
            title = t;
        }

        return new Track
        {
            FilePath = path,
            Title = title,
            Artist = artist,
            Album = meta.Album,
            AlbumArtist = meta.AlbumArtist,
            Genre = meta.Genre,
            Comment = meta.Comment,
            TrackNumber = meta.TrackNumber,
            Year = meta.Year,
            DurationSeconds = meta.DurationSeconds,
            Bitrate = meta.Bitrate,
            SampleRate = meta.SampleRate,
            FileSize = info.Length,
            Extension = info.Extension.TrimStart('.').ToUpperInvariant(),
            FileModified = info.LastWriteTimeUtc,
            ArtworkPath = CacheArtwork(meta.Artwork, meta.ArtworkMimeType),
            SourceUrl = sourceUrl,
            NormalizedKey = TitleParser.NormalizeKey(artist, title),
            DateAdded = DateTime.UtcNow,
        };
    }

    private string? CacheArtwork(byte[]? data, string? mime)
    {
        if (data is not { Length: > 0 }) return null;
        try
        {
            var hash = Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();
            var ext = mime?.Contains("png", StringComparison.OrdinalIgnoreCase) == true ? ".png" : ".jpg";
            var path = Path.Combine(paths.ArtworkCacheDirectory, hash + ext);
            if (!File.Exists(path))
            {
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, data);
                try { File.Move(temp, path, overwrite: false); }
                catch (IOException) { File.Delete(temp); } // Another thread cached the same image.
            }

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not cache artwork");
            return null;
        }
    }
}
