using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Sonic.Core.Abstractions;
using Sonic.Core.Helpers;
using Sonic.Core.Models;

namespace Sonic.Core.Services;

/// <summary>An audio file found on disk, described by its tags (or its file name when untagged).</summary>
public sealed record LocalAudioFile(string Path, string? Artist, string? Title, double DurationSeconds);

/// <summary>A playlist entry that already exists as a file.</summary>
public sealed record LocalMatch(PlaylistEntry Entry, string FilePath);

/// <summary>What "Download all" will do for a playlist and a target folder.</summary>
public sealed class PlaylistDownloadPlan
{
    public required int PlaylistId { get; init; }
    public string? PlaylistName { get; init; }
    public required string Folder { get; init; }
    public int ScannedFiles { get; init; }
    /// <summary>Already linked to a downloaded file that exists.</summary>
    public List<PlaylistEntry> AlreadyDownloaded { get; } = [];
    /// <summary>Found in the folder (or among earlier downloads); will be linked instead of downloaded.</summary>
    public List<LocalMatch> FoundInFolder { get; } = [];
    /// <summary>Already waiting or downloading in the queue.</summary>
    public List<PlaylistEntry> AlreadyQueued { get; } = [];
    public List<PlaylistEntry> ToDownload { get; } = [];
    /// <summary>1-based position of every entry in the playlist (entry id → number), for numbered file names.</summary>
    public Dictionary<int, int> Numbers { get; } = [];
    public int TotalEntries => Numbers.Count;
}

/// <param name="NumberByPosition">Prefix file names with the song's position in the playlist ("01 - Artist - Title").</param>
/// <param name="InOrder">Start the songs from the top of the playlist.</param>
public sealed record PlaylistDownloadOptions(string Folder, AudioFormat Format, AudioQuality Quality, string FilenameTemplate, bool NumberByPosition = false, bool InOrder = false);

/// <param name="NotFound">YouTube had no matching upload.</param>
/// <param name="Failed">The search itself failed (network, YouTube blocked…); worth trying again later.</param>
public sealed record PlaylistQueueResult(int Queued, IReadOnlyList<PlaylistEntry> NotFound, IReadOnlyList<PlaylistEntry> Failed)
{
    public PlaylistQueueResult(int queued, IReadOnlyList<PlaylistEntry> notFound) : this(queued, notFound, []) { }
}

/// <summary>
/// Matches playlist entries against audio files: by normalized "artist|title", then ignoring version suffixes
/// ("- Remastered 2011", "(Radio Edit)", "[Live]"), and by length when both sides know it.
/// </summary>
public sealed class LocalTrackIndex
{
    private const double ExactTolerance = 10;
    private const double LooseTolerance = 5;
    private readonly Dictionary<string, List<LocalAudioFile>> _exact = [];
    private readonly Dictionary<string, List<LocalAudioFile>> _loose = [];

    public LocalTrackIndex(IEnumerable<LocalAudioFile> files)
    {
        foreach (var f in files)
        {
            if (string.IsNullOrWhiteSpace(f.Title)) continue;
            Add(_exact, TitleParser.NormalizeKey(f.Artist, f.Title), f);
            Add(_loose, TitleParser.NormalizeKey(f.Artist, StripVersion(f.Title)), f);
        }
    }

    private static void Add(Dictionary<string, List<LocalAudioFile>> map, string key, LocalAudioFile f)
    {
        if (key.StartsWith('|') || key.EndsWith('|')) return; // needs both artist and title
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        list.Add(f);
    }

    public LocalAudioFile? Find(string? artist, string title, double durationSeconds) =>
        Best(_exact, TitleParser.NormalizeKey(artist, title), durationSeconds, ExactTolerance)
        ?? Best(_loose, TitleParser.NormalizeKey(artist, StripVersion(title)), durationSeconds, LooseTolerance, needLength: true);

    /// <param name="needLength">
    /// Loose matches ("Song" for "Song (Remix)") only count when both lengths are known and close, so a remix or live
    /// version on disk is never taken for the studio song.
    /// </param>
    private static LocalAudioFile? Best(Dictionary<string, List<LocalAudioFile>> map, string key, double duration, double tolerance, bool needLength = false)
    {
        if (!map.TryGetValue(key, out var candidates)) return null;
        if (needLength && duration <= 0) return null;
        return candidates
            .Where(c => needLength
                ? c.DurationSeconds > 0 && Math.Abs(c.DurationSeconds - duration) <= tolerance
                : duration <= 0 || c.DurationSeconds <= 0 || Math.Abs(c.DurationSeconds - duration) <= tolerance)
            .OrderBy(c => duration > 0 && c.DurationSeconds > 0 ? Math.Abs(c.DurationSeconds - duration) : 0)
            .FirstOrDefault();
    }

    /// <summary>"Song - Remastered 2011" / "Song (Radio Edit)" / "Song [Live]" → "Song".</summary>
    public static string StripVersion(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var t = Regex.Replace(title, @"\s*[\(\[][^\)\]]*[\)\]]", string.Empty);
        var dash = t.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0) t = t[..dash];
        return t.Trim();
    }
}

public interface IPlaylistDownloadService
{
    /// <summary>Scans <paramref name="folder"/> (with subfolders) and sorts the playlist's songs into what exists and what to download.</summary>
    Task<PlaylistDownloadPlan> AnalyzeAsync(int playlistId, string folder, IProgress<string>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Links songs found in the folder them to their playlist entries.</summary>
    Task<int> LinkFoundAsync(PlaylistDownloadPlan plan, CancellationToken cancellationToken = default);

    /// <summary>Searches each missing song on YouTube (matching the length) and queues the best result.</summary>
    Task<PlaylistQueueResult> QueueMissingAsync(PlaylistDownloadPlan plan, PlaylistDownloadOptions options, IProgress<int>? searched = null, CancellationToken cancellationToken = default);
}

public sealed partial class PlaylistDownloadService(
    IPlaylistService playlists,
    ITrackStore trackStore,
    IMetadataService metadata,
    IYtDlpService ytDlp,
    IDownloadQueueService queue,
    ILogger<PlaylistDownloadService> logger) : IPlaylistDownloadService
{
    /// <summary>YouTube searches running at once while a playlist is being queued.</summary>
    private const int SearchParallelism = 8;
    private const int SearchResults = 8;
    private static readonly string[] UnwantedWords = ["karaoke", "cover", "instrumental", "8d", "slowed", "sped up", "nightcore", "reverb", "live"];

    public async Task<PlaylistDownloadPlan> AnalyzeAsync(int playlistId, string folder, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var playlist = await playlists.GetPlaylistAsync(playlistId, cancellationToken).ConfigureAwait(false)
                       ?? throw new InvalidOperationException("The playlist no longer exists.");

        progress?.Report("Scanning the folder…");
        var files = await Task.Run(() => ScanFolder(folder, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
        // Only the chosen folder counts: a playlist downloaded into a new folder gets its own copy of every song,
        // even when the same songs were downloaded to another folder before.
        var index = new LocalTrackIndex(files);

        var queuedEntryIds = queue.Items
            .Where(i => i.PlaylistEntryId is not null && i.Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Converting or DownloadStatus.Tagging or DownloadStatus.Paused)
            .Select(i => i.PlaylistEntryId!.Value)
            .ToHashSet();

        var plan = new PlaylistDownloadPlan { PlaylistId = playlistId, PlaylistName = playlist.Name, Folder = folder, ScannedFiles = files.Count };
        var number = 0;
        foreach (var entry in playlist.Entries.OrderBy(e => e.Position))
        {
            plan.Numbers[entry.Id] = ++number;
            if (entry.Track is { } track && File.Exists(track.FilePath) && FileNameHelper.IsInFolder(track.FilePath, folder)) plan.AlreadyDownloaded.Add(entry);
            else if (index.Find(entry.Artist, entry.Title, entry.DurationSeconds) is { } file)
                plan.FoundInFolder.Add(new LocalMatch(entry, file.Path));
            else if (queuedEntryIds.Contains(entry.Id)) plan.AlreadyQueued.Add(entry);
            else plan.ToDownload.Add(entry);
        }

        logger.LogInformation("Playlist {Id}: {Files} files scanned; {Lib} already downloaded, {Found} found in folder, {Queued} queued, {Missing} to download",
            playlistId, files.Count, plan.AlreadyDownloaded.Count, plan.FoundInFolder.Count, plan.AlreadyQueued.Count, plan.ToDownload.Count);
        return plan;
    }

    private List<LocalAudioFile> ScanFolder(string folder, IProgress<string>? progress, CancellationToken ct)
    {
        var result = new List<LocalAudioFile>();
        if (!Directory.Exists(folder)) return result;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var path in Directory.EnumerateFiles(folder, "*", options).Where(FileNameHelper.IsAudioFile))
        {
            ct.ThrowIfCancellationRequested();
            string? artist = null, title = null;
            double duration = 0;
            try
            {
                var tags = metadata.Read(path, includeArtwork: false);
                artist = tags.Artist;
                title = tags.Title;
                duration = tags.DurationSeconds;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Couldn't read tags of {Path}", path);
            }

            // Untagged files: "Artist - Title.mp3".
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (TitleParser.TrySplitArtistTitle(name, out var a, out var t))
                {
                    artist ??= a;
                    title = string.IsNullOrWhiteSpace(title) ? t : title;
                }
            }

            result.Add(new LocalAudioFile(path, artist, title, duration));
            if (result.Count % 50 == 0) progress?.Report($"Scanning the folder… {result.Count} files");
        }

        return result;
    }

    public async Task<int> LinkFoundAsync(PlaylistDownloadPlan plan, CancellationToken cancellationToken = default)
    {
        var linked = 0;
        foreach (var match in plan.FoundInFolder)
        {
            try
            {
                var track = await trackStore.ImportFileAsync(match.FilePath, null, cancellationToken).ConfigureAwait(false);
                if (track is null) continue;
                await playlists.LinkEntryAsync(match.Entry.Id, track.Id, cancellationToken).ConfigureAwait(false);
                linked++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Couldn't link {Path}", match.FilePath);
            }
        }

        return linked;
    }

    public async Task<PlaylistQueueResult> QueueMissingAsync(PlaylistDownloadPlan plan, PlaylistDownloadOptions options, IProgress<int>? searched = null, CancellationToken cancellationToken = default)
    {
        var notFound = new List<PlaylistEntry>();
        var failed = new List<PlaylistEntry>();
        var queued = 0;
        var done = 0;
        using var gate = new SemaphoreSlim(SearchParallelism);
        var digits = Math.Max(2, plan.TotalEntries.ToString(System.Globalization.CultureInfo.InvariantCulture).Length);

        // Searches run in parallel, but each song is queued only after the one before it, so downloads start in
        // playlist order. A song that isn't found doesn't hold up the rest.
        var ordered = plan.ToDownload.OrderBy(e => plan.Numbers.GetValueOrDefault(e.Id, int.MaxValue)).ToList();
        var sequenceKey = options.InOrder ? DownloadSequence.NewKey($"playlist-{plan.PlaylistId}") : null;
        var previous = Task.CompletedTask;
        var tasks = new List<Task>(ordered.Count);
        foreach (var entry in ordered)
        {
            var before = previous;
            var task = ProcessAsync(entry, before);
            tasks.Add(task);
            previous = task;
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return new PlaylistQueueResult(queued, notFound, failed);

        async Task ProcessAsync(PlaylistEntry entry, Task before)
        {
            MediaInfo? best = null;
            Exception? error = null;
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var query = string.IsNullOrWhiteSpace(entry.Artist) ? entry.Title : $"{entry.Artist} - {entry.Title}";
                // YouTube sometimes fails a search under load; two more tries with a pause save most of them.
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        var results = await ytDlp.SearchAsync(query + " audio", SearchResults, cancellationToken).ConfigureAwait(false);
                        // YouTube now and then answers a search with nothing at all: that's a hiccup, not "not found".
                        if (results.Count == 0 && attempt < 2) throw new YtDlpException("The search returned no results.", null, true);
                        best = PickBest(entry, results);
                        if (best is null)
                        {
                            // A second, wider search without "audio" (some songs only exist as plain uploads), and
                            // then a looser match: same title and artist even if the length differs more.
                            var more = await ytDlp.SearchAsync(query, 15, cancellationToken).ConfigureAwait(false);
                            var all = results.Concat(more).GroupBy(r => r.Url).Select(g => g.First()).ToList();
                            best = PickBest(entry, all) ?? PickBest(entry, all, lenient: true);
                            if (best is not null) logger.LogInformation("Found {Query} with the wider search: {Title}", query, best.Title);
                        }

                        error = null;
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && attempt < 2)
                    {
                        error = ex;
                        logger.LogInformation(ex, "Search for {Query} failed; retrying", query);
                        await Task.Delay(TimeSpan.FromSeconds(5 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Any failure (yt-dlp missing, bad output…) marks this song as failed instead of losing the whole run.
                error = ex;
            }
            finally
            {
                gate.Release();
            }

            // Wait for the previous song to be queued (or skipped); its outcome doesn't matter here.
            try { await before.ConfigureAwait(false); } catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (error is not null) throw error;
                if (best is null)
                {
                    lock (notFound) notFound.Add(entry);
                    return;
                }

                var template = options.NumberByPosition && plan.Numbers.TryGetValue(entry.Id, out var n)
                    ? FileNameHelper.WithNumberPrefix(options.FilenameTemplate, n, digits)
                    : options.FilenameTemplate;
                await queue.EnqueueAsync(new DownloadRequest
                {
                    Url = best.Url,
                    Kind = MediaKind.Audio,
                    Title = entry.Title,
                    Artist = entry.Artist,
                    ThumbnailUrl = entry.ArtworkUrl ?? best.ThumbnailUrl,
                    DurationSeconds = best.DurationSeconds,
                    PlaylistEntryId = entry.Id,
                    SequenceKey = sequenceKey,
                    OutputDirectory = options.Folder,
                    FilenameTemplate = template,
                    Format = options.Format,
                    Quality = options.Quality,
                    Hints = new MetadataHints
                    {
                        Title = entry.Title,
                        Artist = entry.Artist,
                        Album = entry.Album,
                        AlbumArtist = entry.AlbumArtist,
                        TrackNumber = entry.TrackNumber,
                        Year = entry.Year,
                        ArtworkUrl = entry.ArtworkUrl,
                        PlaylistId = plan.PlaylistId,
                        PlaylistName = plan.PlaylistName,
                        PlaylistPosition = plan.Numbers.TryGetValue(entry.Id, out var position) ? (uint)position : null,
                    },
                }, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref queued);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not "not found": the search or the queue failed, so the song may well exist.
                logger.LogWarning(ex, "Couldn't queue {Artist} - {Title}", entry.Artist, entry.Title);
                lock (failed) failed.Add(entry);
            }
            finally
            {
                searched?.Report(Interlocked.Increment(ref done));
            }
        }
    }

    /// <summary>The closest-length result, skipping karaoke/cover/live versions the playlist didn't ask for.</summary>
    /// <summary>
    /// The best search result for a song: right length (within 25 s), title words present, the artist named in the
    /// title or channel, and no karaoke/cover/live version the playlist didn't ask for.
    /// </summary>
    /// <param name="lenient">
    /// Accept a longer length difference when the title and artist match fully (edits, remasters, sped-up versions
    /// that Spotify and YouTube time differently).
    /// </param>
    public static MediaInfo? PickBest(PlaylistEntry entry, IReadOnlyList<MediaInfo> results, bool lenient = false)
    {
        var maxDiff = lenient ? Math.Max(60, entry.DurationSeconds * 0.5) : 25;
        var wanted = Words(entry.Title + " " + entry.Album);
        var titleWords = Words(TitleParser.Clean(entry.Title)).Where(w => w.Length > 1 || char.IsDigit(w[0])).ToList();
        var artistWords = Words(entry.Artist).ToList();
        var candidates = results
            .Where(r => !string.IsNullOrWhiteSpace(r.Url) && !r.IsLive)
            .Select(r =>
            {
                var found = Words(r.Title + " " + r.Uploader + " " + r.Artist + " " + r.Track);
                var titleShare = titleWords.Count == 0 ? 1 : titleWords.Count(found.Contains) / (double)titleWords.Count;
                var artistNamed = artistWords.Count == 0 || artistWords.Any(found.Contains);
                var unwanted = UnwantedWords.Any(w => ContainsWords(r.Title, w) && !wanted.IsSupersetOf(Words(w)));
                var diff = entry.DurationSeconds > 0 && r.DurationSeconds is > 0 ? Math.Abs(r.DurationSeconds.Value - entry.DurationSeconds) : 0;
                // Lower is better: length difference in seconds plus penalties for a weak or wrong match.
                var score = diff + (unwanted ? 100 : 0) + (titleShare < 0.5 ? 40 : titleShare < 1 ? 6 : 0) + (artistNamed ? 0 : 6)
                            + (r.Uploader?.EndsWith(" - Topic", StringComparison.Ordinal) == true ? -2 : 0);
                return new { Info = r, Diff = diff, Score = score, Exact = titleShare >= 1 && artistNamed && !unwanted };
            })
            .Where(c => c.Diff <= maxDiff && (!lenient || c.Exact))
            .OrderBy(c => c.Score)
            .ToList();
        return candidates.FirstOrDefault()?.Info;
    }

    private static HashSet<string> Words(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : WordSplit().Split(text.ToLowerInvariant()).Where(w => w.Length > 0).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whole-word match, so "live" isn't found in "Oliver" nor "cover" in "Discover".</summary>
    private static bool ContainsWords(string text, string phrase) =>
        Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(phrase)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex WordSplit();
}
