using System.Globalization;
using Sonic.Core.Models;

namespace Sonic.Core.Helpers;

/// <summary>
/// A quick ("flat") playlist read gives little for some sites: VK returns only ids, YouTube no upload date.
/// These helpers decide which entries need a full read and format what the list shows.
/// </summary>
public static class PlaylistEntryDetails
{
    /// <summary>Entries this far down are read in full only when they lack the title, cover or length.</summary>
    public const int DateOnlyLimit = 50;

    /// <summary>At most this many entries are read in full, so huge playlists don't flood the site.</summary>
    public const int MaxEntries = 200;

    public static bool LacksTitle(MediaInfo info) =>
        string.IsNullOrWhiteSpace(info.Title) || info.Title == info.Id || info.Title == "Untitled";

    /// <summary>Title, cover or length is missing: the row can't be recognized without a full read.</summary>
    public static bool LacksEssentials(MediaInfo info) =>
        LacksTitle(info) || string.IsNullOrEmpty(info.ThumbnailUrl) || info.DurationSeconds is null or <= 0;

    public static bool LacksDate(MediaInfo info) => string.IsNullOrEmpty(info.UploadDate);

    /// <summary>Whether the entry at <paramref name="index"/> (0-based) of a playlist should be read in full.</summary>
    public static bool ShouldLoad(MediaInfo info, int index) =>
        index < MaxEntries && (LacksEssentials(info) || (index < DateOnlyLimit && LacksDate(info)));

    /// <summary>"Dec 5, 2026" from yt-dlp's yyyyMMdd, or an empty string.</summary>
    public static string FormatUploadDate(string? yyyymmdd) =>
        DateTime.TryParseExact(yyyymmdd, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("MMM d, yyyy", CultureInfo.GetCultureInfo("en-US"))
            : string.Empty;
}
