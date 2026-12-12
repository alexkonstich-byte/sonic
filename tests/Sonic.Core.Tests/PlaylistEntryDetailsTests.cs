using Sonic.Core.Helpers;
using Sonic.Core.Models;

namespace Sonic.Core.Tests;

public class PlaylistEntryDetailsTests
{
    private static MediaInfo Vk() => new() { Id = "-220155889_456270490", Title = "-220155889_456270490", Url = "https://vk.com/video-220155889_456270490" };

    private static MediaInfo YouTube(string? date = null) => new()
    {
        Id = "dQw4w9WgXcQ", Title = "Song", Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
        ThumbnailUrl = "https://i.ytimg.com/vi/dQw4w9WgXcQ/mqdefault.jpg", DurationSeconds = 213, UploadDate = date,
    };

    [Fact]
    public void Id_only_entries_lack_a_title() => Assert.True(PlaylistEntryDetails.LacksTitle(Vk()));

    [Fact]
    public void Id_only_entries_are_loaded_anywhere_in_the_first_200()
    {
        Assert.True(PlaylistEntryDetails.ShouldLoad(Vk(), 0));
        Assert.True(PlaylistEntryDetails.ShouldLoad(Vk(), 199));
        Assert.False(PlaylistEntryDetails.ShouldLoad(Vk(), 200));
    }

    [Fact]
    public void Entries_missing_only_the_date_are_loaded_near_the_top()
    {
        Assert.True(PlaylistEntryDetails.ShouldLoad(YouTube(), 0));
        Assert.False(PlaylistEntryDetails.ShouldLoad(YouTube(), PlaylistEntryDetails.DateOnlyLimit));
        Assert.False(PlaylistEntryDetails.ShouldLoad(YouTube("20260101"), 0));
    }

    [Theory]
    [InlineData("20261205", "Dec 5, 2026")]
    [InlineData(null, "")]
    [InlineData("2026", "")]
    public void Formats_upload_dates(string? raw, string expected) => Assert.Equal(expected, PlaylistEntryDetails.FormatUploadDate(raw));

    [Theory]
    [InlineData("-220155889_456270490", "https://vk.com/video-220155889_456270490", true)]
    [InlineData("-220155889_playlist_138", "https://m.vkvideo.ru/playlist/-220155889_138", true)]
    [InlineData("dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ", true)]
    [InlineData("", "https://example.com", true)]
    [InlineData("Unstoppable", "https://www.youtube.com/watch?v=abc", false)]
    [InlineData("Военное образование. Крепкий тыл", "https://vk.com/video-1_2", false)]
    public void Spots_titles_that_are_only_an_id(string title, string url, bool expected) =>
        Assert.Equal(expected, PlaylistEntryDetails.LooksLikeId(title, url));

    [Fact]
    public void Names_a_playlist_after_the_start_its_videos_share()
    {
        MediaInfo E(string t) => new() { Id = "x", Title = t, Url = "https://vk.com/video-1_2", Uploader = "Звезда" };
        var title = PlaylistEntryDetails.SuggestPlaylistTitle([
            E("Военное образование. С учетом боевого опыта. Без нас - никто!"),
            E("Военное образование. С учетом боевого опыта. На страже неба"),
            Vk(),
        ]);
        Assert.Equal("Военное образование. С учетом боевого опыта", title);
    }

    [Fact]
    public void Falls_back_to_the_channel_or_nothing()
    {
        MediaInfo E(string t) => new() { Id = "x", Title = t, Url = "https://vk.com/video-1_2", Uploader = "Звезда" };
        Assert.Equal("Звезда — playlist", PlaylistEntryDetails.SuggestPlaylistTitle([E("Alpha one"), E("Beta two")]));
        Assert.Null(PlaylistEntryDetails.SuggestPlaylistTitle([Vk(), Vk()]));
    }
}
