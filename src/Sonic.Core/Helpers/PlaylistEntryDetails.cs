using System.Globalization;
using Sonic.Core.Models;

namespace Sonic.Core.Helpers;

/// <summary>
/// A quick ("flat") playlist read gives little for some sites: VK returns only ids, YouTube no upload date.
/// These helpers decide which entries need a full read and format what the list shows.
/// </summary>
public static partial class PlaylistEntryDetails
{
    /// <summary>Entries this far down are read in full only when they lack the title, cover or length.</summary>
    public const int DateOnlyLimit = 50;

    /// <summary>At most this many entries are read in full, so huge playlists don't flood the site.</summary>
    public const int MaxEntries = 200;

    public static bool LacksTitle(MediaInfo info) =>
        string.IsNullOrWhiteSpace(info.Title) || info.Title == info.Id || LooksLikeId(info.Title, info.Url);

    /// <summary>A "title" that is only the id from the link, such as VK's "-220155889_456270490".</summary>
    public static bool LooksLikeId(string? title, string? url)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        var t = title.Trim();
        // Ids are one word with digits or underscores; real one-word titles ("Believer", "Summer") never count.
        if (t.Contains(' ') || !t.Any(c => char.IsDigit(c) || c == '_')) return false;
        if (VkIdPattern().IsMatch(t)) return true;
        // Anything else only when it is a whole piece of the link: "watch?v=dQw4w9WgXcQ" → "dQw4w9WgXcQ".
        return url is not null && url.Split(['/', '?', '&', '=', '#'], StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Equals(t, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A name for a playlist the site didn't name (VK gives "-220155889_playlist_138"): the start its videos'
    /// titles share, or the channel's name; null when neither tells anything.
    /// </summary>
    public static string? SuggestPlaylistTitle(IEnumerable<MediaInfo> entries)
    {
        var known = entries.Where(e => !LacksTitle(e)).ToList();
        if (known.Count >= 2)
        {
            var prefix = known.Select(e => e.Title.Trim()).Aggregate(CommonPrefix);
            // Cut back to a whole word and drop trailing punctuation: "Show. Season one. Ep" -> "Show. Season one".
            if (prefix.Length < known.Min(e => e.Title.Trim().Length))
            {
                var cut = prefix.LastIndexOfAny([' ', '.', ',', ':', '|', '-', '–', '—']);
                prefix = cut > 0 ? prefix[..cut] : string.Empty;
            }

            prefix = prefix.TrimEnd(' ', '.', ',', ':', ';', '|', '-', '–', '—', '(', '[', '«', '"');
            if (prefix.Length >= 8) return prefix;
        }

        var channel = known.Select(e => e.DisplayArtist).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a));
        return channel is null ? null : $"{channel} — playlist";
    }

    private static string CommonPrefix(string a, string b)
    {
        var n = 0;
        while (n < a.Length && n < b.Length && a[n] == b[n]) n++;
        return a[..n];
    }

    /// <summary>VK owner/item ids: "-220155889_456239017", "-220155889_playlist_138".</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^-?\d+(?:_[a-z]*_?\d+)+$")]
    private static partial System.Text.RegularExpressions.Regex VkIdPattern();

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
