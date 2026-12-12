using System.Text;
using Sonic.Core.Helpers;

namespace Sonic.Core.Tests;

public class BatchListParserFixTests
{
    [Fact]
    public void Exportify_csv_artists_separated_by_comma_take_the_first()
    {
        const string csv = "\"Track Name\",\"Artist Name(s)\",\"Duration (ms)\"\n" +
                           "\"Get Lucky\",\"Daft Punk,Pharrell Williams,Nile Rodgers\",\"369626\"\n" +
                           "\"One More Time\",\"Daft Punk; Romanthony\",\"320357\"\n";
        var items = BatchListParser.ParseCsv(csv);
        Assert.Equal(2, items.Count);
        Assert.Equal("Daft Punk", items[0].Artist);
        Assert.Equal("Daft Punk - Get Lucky", items[0].Query);
        Assert.Equal("Daft Punk", items[1].Artist);
    }

    [Fact]
    public void Links_are_deduplicated_by_canonical_key()
    {
        var items = BatchListParser.ParseLines("""
            https://youtu.be/abcDEF12345
            https://www.youtube.com/watch?v=abcDEF12345&t=10
            https://music.youtube.com/watch?v=abcDEF12345
            https://www.youtube.com/watch?v=abcdef12345
            """);
        // youtu.be and watch?v= of the same id merge; ids differing only in case are different videos.
        Assert.Equal(2, items.Count);
        Assert.Equal("https://youtu.be/abcDEF12345", items[0].Url);
        Assert.Equal("https://www.youtube.com/watch?v=abcdef12345", items[1].Url);
    }

    [Fact]
    public void Different_playlist_links_are_not_merged()
    {
        var items = BatchListParser.ParseLines("https://www.youtube.com/playlist?list=PLaaa\nhttps://www.youtube.com/playlist?list=PLbbb");
        Assert.Equal(2, items.Count);
    }

    [Fact]
    public void Plain_queries_are_deduplicated_case_insensitively()
    {
        var items = BatchListParser.ParseLines("Daft Punk - Get Lucky\nDAFT PUNK - GET LUCKY\nRadiohead - Creep");
        Assert.Equal(2, items.Count);
        Assert.Equal(BatchListParser.KeyOf(items[0]), BatchListParser.KeyOf(new BatchEntry { Artist = "daft punk", Title = "get lucky", Display = "x" }));
    }

    [Fact]
    public void Cap_applies_after_dedup_and_reports_truncation()
    {
        // 3000 lines but only 1500 distinct songs: everything fits, nothing is truncated.
        var duplicated = string.Join("\n", Enumerable.Range(0, 3000).Select(i => $"Artist - Song {i % 1500}"));
        var items = BatchListParser.ParseLines(duplicated, out var truncated);
        Assert.Equal(1500, items.Count);
        Assert.False(truncated);

        var tooMany = string.Join("\n", Enumerable.Range(0, BatchListParser.MaxEntries + 5).Select(i => $"Artist - Song {i}"));
        items = BatchListParser.ParseLines(tooMany, out truncated);
        Assert.Equal(BatchListParser.MaxEntries, items.Count);
        Assert.True(truncated);
    }

    [Fact]
    public void Cap_reports_truncation_for_csv()
    {
        var csv = "title,artist\n" + string.Join("\n", Enumerable.Range(0, BatchListParser.MaxEntries + 1).Select(i => $"Song {i},Band"));
        var items = BatchListParser.ParseCsv(csv, out var truncated);
        Assert.Equal(BatchListParser.MaxEntries, items.Count);
        Assert.True(truncated);
    }

    [Fact]
    public void Decodes_utf8_with_and_without_bom_and_falls_back_to_legacy_code_page()
    {
        const string text = "Кино - Группа крови";
        Assert.Equal(text, BatchListParser.DecodeText(Encoding.UTF8.GetBytes(text)));
        Assert.Equal(text, BatchListParser.DecodeText([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)]));
        Assert.Equal(text, BatchListParser.DecodeText(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray()));

        var cp1251 = CodePagesEncodingProvider.Instance.GetEncoding(1251);
        if (cp1251 is not null) Assert.Equal(text, BatchListParser.DecodeText(cp1251.GetBytes(text)));
    }
}
