namespace Sonic.Core.Models;

/// <summary>What a Spotify link points at.</summary>
public enum SpotifyCollectionKind
{
    Playlist,
    Album,
    /// <summary>A single song, imported as a one-song playlist.</summary>
    Track,
    /// <summary>An artist: their top songs on Spotify.</summary>
    Artist,
}

public sealed class SpotifyCollection
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? Owner { get; init; }
    public string? ImageUrl { get; init; }
    public string? ExternalUrl { get; init; }
    public SpotifyCollectionKind Kind { get; init; } = SpotifyCollectionKind.Playlist;
    /// <summary>"Playlist", "Album", "Song" or "Top songs", for the UI.</summary>
    public string KindName => Kind switch
    {
        SpotifyCollectionKind.Album => "Album",
        SpotifyCollectionKind.Track => "Song",
        SpotifyCollectionKind.Artist => "Artist's top songs",
        _ => "Playlist",
    };
    public IReadOnlyList<SpotifyTrack> Tracks { get; init; } = [];
    /// <summary>Items Spotify returned that could not be imported (local files, episodes, removed tracks).</summary>
    public int SkippedItems { get; init; }
    /// <summary>Song count Spotify reported for the playlist; more than <see cref="Tracks"/> + skipped means pages were lost.</summary>
    public int? ReportedTotal { get; init; }
    public int MissingItems => ReportedTotal is { } t ? Math.Max(0, t - Tracks.Count - SkippedItems) : 0;
}

public sealed class SpotifyTrack
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public IReadOnlyList<string> Artists { get; init; } = [];
    public string? Album { get; init; }
    public string? AlbumArtist { get; init; }
    public uint? TrackNumber { get; init; }
    public uint? Year { get; init; }
    public double DurationSeconds { get; init; }
    public string? ImageUrl { get; init; }
    public string? Isrc { get; init; }
    /// <summary>When the user liked the song (Liked Songs only).</summary>
    public DateTime? AddedAt { get; init; }

    public string ArtistText => string.Join(", ", Artists);

    public SpotifyTrack WithAddedAt(DateTime? addedAt) => new()
    {
        Id = Id, Name = Name, Artists = Artists, Album = Album, AlbumArtist = AlbumArtist, TrackNumber = TrackNumber,
        Year = Year, DurationSeconds = DurationSeconds, ImageUrl = ImageUrl, Isrc = Isrc, AddedAt = addedAt,
    };
}

/// <summary>The user's Liked Songs, newest first.</summary>
public sealed record SpotifyLikedSongs(int Total, IReadOnlyList<SpotifyTrack> Tracks);
