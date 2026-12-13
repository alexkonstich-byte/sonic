using Sonic.Core.Helpers;
using Sonic.Core.Models;
using Sonic.Core.Services;

namespace Sonic.Core.Tests;

public class AuditFixTests
{
    [Theory]
    [InlineData("Believer", "https://www.youtube.com/watch?v=7wtfhZwyrcc", false)]
    [InlineData("Summer2024", "https://www.youtube.com/watch?v=abc", false)]
    [InlineData("7wtfhZwyrcc", "https://www.youtube.com/watch?v=7wtfhZwyrcc", true)]
    public void Id_check_needs_the_whole_link_piece(string title, string url, bool expected) =>
        Assert.Equal(expected, PlaylistEntryDetails.LooksLikeId(title, url));

    [Theory]
    [InlineData("A – B - C", "A", "B - C")]
    [InlineData("Artist - Song | Label Records", "Artist", "Song")]
    [InlineData("«Кино» - Группа крови", "Кино", "Группа крови")]
    public void Splits_at_the_first_separator(string raw, string artist, string title)
    {
        Assert.True(TitleParser.TrySplitArtistTitle(raw, out var a, out var t));
        Assert.Equal(artist, a);
        Assert.Equal(title, t);
    }

    [Theory]
    [InlineData("Song (Clean Bandit Remix)", "Song (Clean Bandit Remix)")]
    [InlineData("Song (Official Video)", "Song")]
    [InlineData("Песня (Официальный клип)", "Песня")]
    [InlineData("Кино | Группа крови", "Кино | Группа крови")]
    public void Clean_keeps_credits_and_drops_noise(string raw, string expected) =>
        Assert.Equal(expected, TitleParser.Clean(raw));

    [Fact]
    public void Vevo_suffix_is_dropped_from_channels() => Assert.Equal("Adele", TitleParser.CleanUploader("AdeleVEVO"));

    [Fact]
    public void Missing_uploader_drops_its_separator() =>
        Assert.Equal("Clip", FileNameHelper.ExpandVideoTemplate("{uploader} - {title}", "Clip", null, "x", null, null));

    [Fact]
    public void Template_values_are_not_expanded_twice()
    {
        var meta = new TrackMetadata { Title = "{artist} tribute", Artist = "Band" };
        Assert.Equal("Band - {artist} tribute", FileNameHelper.ExpandTemplate("{artist} - {title}", meta, null, "id"));
    }

    [Fact]
    public void Line_breaks_become_spaces_and_emoji_are_not_split()
    {
        Assert.Equal("a b", FileNameHelper.SanitizeSegment("a\nb"));
        var longName = new string('x', 119) + "😀";
        var cut = FileNameHelper.SanitizeSegment(longName);
        Assert.False(char.IsHighSurrogate(cut[^1]));
    }

    [Fact]
    public void Reserved_names_include_console_devices() => Assert.StartsWith("_", FileNameHelper.SanitizeSegment("CONIN$"));

    [Theory]
    [InlineData("https://vk.com/video-1_2", "https://vkvideo.ru/video-1_2")]
    [InlineData("https://vk.com/video-1_2", "https://vk.com/video?z=video-1_2")]
    public void Vk_links_to_the_same_video_share_a_key(string a, string b) =>
        Assert.Equal(SourceDetector.CanonicalKey(a), SourceDetector.CanonicalKey(b));

    [Fact]
    public void Different_playlists_keep_different_keys() =>
        Assert.NotEqual(SourceDetector.CanonicalKey("https://example.com/playlist?list=A"), SourceDetector.CanonicalKey("https://example.com/playlist?list=B"));

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc&list=PL1", true)]
    [InlineData("https://www.youtube.com/playlist?list=PL1", false)]
    public void Spots_a_video_link_that_names_a_playlist(string url, bool expected) =>
        Assert.Equal(expected, YtDlpService.IsSingleVideoInPlaylist(url));

    [Theory]
    [InlineData("https://spotify.link/abc123", true)]
    [InlineData("https://open.spotify.com/track/abc", false)]
    public void Spots_short_spotify_links(string url, bool expected) => Assert.Equal(expected, SpotifyService.IsShortLink(url));

    [Fact]
    public void Missing_count_compares_with_the_reported_total()
    {
        var c = new SpotifyCollection { Id = "x", Name = "P", Tracks = [new SpotifyTrack { Id = "1", Name = "S" }], SkippedItems = 1, ReportedTotal = 5 };
        Assert.Equal(3, c.MissingItems);
    }

    [Fact]
    public void Search_pick_prefers_a_matching_title_over_a_wrong_song()
    {
        var entry = new PlaylistEntry { Artist = "Queen", Title = "Under Pressure", DurationSeconds = 248 };
        var best = PlaylistDownloadService.PickBest(entry,
        [
            new MediaInfo { Url = "https://youtu.be/1", Title = "Queen - Bohemian Rhapsody", DurationSeconds = 249 },
            new MediaInfo { Url = "https://youtu.be/2", Title = "Queen & David Bowie - Under Pressure", DurationSeconds = 244 },
        ]);
        Assert.Equal("https://youtu.be/2", best?.Url);
    }

    [Theory]
    [InlineData(@"C:\Music\a.mp3", @"C:\Music", true)]
    [InlineData(@"C:\Music\Sub\a.mp3", @"C:\Music\", true)]
    [InlineData(@"C:\MusicOld\a.mp3", @"C:\Music", false)]
    [InlineData(@"C:\Downloads\Sonic\a.mp3", @"C:\Downloads\music", false)]
    public void Knows_whether_a_file_is_in_a_folder(string path, string folder, bool expected) =>
        Assert.Equal(expected, FileNameHelper.IsInFolder(path, folder));

    [Fact]
    public void Reads_jpeg_size_from_the_header()
    {
        // SOI, APP0 (length 4, 2 payload bytes), SOF0 640x480, then padding.
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x01, 0xE0, 0x02, 0x80, 0x03, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.Equal((640, 480), ImageInfo.JpegSize(jpeg));
        Assert.Null(ImageInfo.JpegSize([0x89, 0x50, 0x4E, 0x47]));
    }

    [Fact]
    public void A_dropped_tls_connection_is_a_retryable_network_error()
    {
        var (message, retryable) = YtDlpOutputParser.Describe("ERROR: [youtube] abc: Unable to download API page: [SSL: UNEXPECTED_EOF_WHILE_READING] EOF occurred in violation of protocol (_ssl.c:1085)");
        Assert.Equal(YtDlpOutputParser.NetworkErrorMessage, message);
        Assert.True(retryable);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=x", true)]
    [InlineData("https://music.youtube.com/watch?v=x", true)]
    [InlineData("https://youtu.be/x", true)]
    [InlineData("ytsearch8:song", true)]
    [InlineData("https://vk.com/video1_2", false)]
    [InlineData("https://soundcloud.com/a/b", false)]
    public void YouTube_runs_without_cookies_first(string url, bool youtube) => Assert.Equal(youtube, YtDlpService.IsYouTube(url));

    [Fact]
    public void Sign_in_walls_are_recognised()
    {
        Assert.True(YtDlpService.NeedsSignIn("ERROR: [youtube] x: Sign in to confirm you're not a bot. Use --cookies-from-browser"));
        Assert.True(YtDlpService.NeedsSignIn("ERROR: [youtube] x: Sign in to confirm your age. This video may be inappropriate"));
        Assert.False(YtDlpService.NeedsSignIn("ERROR: [youtube] x: Video unavailable"));
    }
}
