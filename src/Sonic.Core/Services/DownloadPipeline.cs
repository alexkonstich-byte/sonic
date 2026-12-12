using Microsoft.Extensions.Logging;
using Sonic.Core.Abstractions;
using Sonic.Core.Helpers;
using Sonic.Core.Models;

namespace Sonic.Core.Services;

/// <summary>Download → convert → tag → move → import, for a single item.</summary>
public sealed class DownloadPipeline(
    IYtDlpService ytDlp,
    IFfmpegService ffmpeg,
    IMetadataService metadata,
    ITrackStore trackStore,
    IPlaylistService playlists,
    ISettingsService settings,
    IAppPaths paths,
    IHttpClientFactory httpFactory,
    ICoverArtService coverArt,
    ILogger<DownloadPipeline> logger) : IDownloadPipeline
{
    /// <summary>Downloads running side by side must not write the same .m3u8 at once.</summary>
    private static readonly SemaphoreSlim PlaylistFileGate = new(1, 1);

    private readonly Dictionary<string, int> _pendingPlaylistFiles = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _playlistFileTimer;

    /// <summary>
    /// Asks for the playlist file to be rewritten. Songs of one playlist finish seconds apart, so writes are
    /// coalesced: the file is written once, 2 s after the last song that changed it.
    /// </summary>
    private void RequestPlaylistFile(string path, int playlistId)
    {
        lock (_pendingPlaylistFiles)
        {
            _pendingPlaylistFiles[path] = playlistId;
            _playlistFileTimer ??= new Timer(_ => _ = WritePendingPlaylistFilesAsync());
            _playlistFileTimer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        }
    }

    private async Task WritePendingPlaylistFilesAsync()
    {
        List<KeyValuePair<string, int>> pending;
        lock (_pendingPlaylistFiles)
        {
            pending = [.. _pendingPlaylistFiles];
            _pendingPlaylistFiles.Clear();
        }

        await PlaylistFileGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var (path, playlistId) in pending)
            {
                try
                {
                    await playlists.ExportM3uAsync(playlistId, path, CancellationToken.None, onlyInFolder: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Couldn't update the playlist file {Path}", path);
                }
            }
        }
        finally
        {
            PlaylistFileGate.Release();
        }
    }

    private string GetWorkDirectory(Guid id) => Path.Combine(paths.TempDirectory, id.ToString("N"));

    public void DeleteOrphanWorkingData(IReadOnlyCollection<Guid> keep)
    {
        if (!Directory.Exists(paths.TempDirectory)) return;
        var keepNames = keep.Select(k => k.ToString("N")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in Directory.EnumerateDirectories(paths.TempDirectory))
        {
            var name = Path.GetFileName(dir);
            // Only Sonic's own download folders (32 hex digits), and only ones untouched for an hour.
            if (name.Length != 32 || !Guid.TryParseExact(name, "N", out _) || keepNames.Contains(name)) continue;
            try
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) < TimeSpan.FromHours(1)) continue;
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not delete old working folder {Dir}", dir);
            }
        }
    }

    public void DeleteWorkingData(Guid id)
    {
        var dir = GetWorkDirectory(id);
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete working folder {Dir}", dir);
        }
    }

    public async Task ExecuteAsync(DownloadItem item, Action<DownloadItem> onProgress, CancellationToken cancellationToken)
    {
        var s = settings.Current;
        var work = GetWorkDirectory(item.Id);
        Directory.CreateDirectory(work);
        EnsureOutputDirectory(item.OutputDirectory);
        await FillMissingDetailsAsync(item, onProgress, cancellationToken).ConfigureAwait(false);

        if (item.Kind == MediaKind.Video)
        {
            await ExecuteVideoAsync(item, work, onProgress, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Skip early when we already know the artist/title and that song was downloaded before.
        if (s.DuplicateHandling == DuplicateHandling.Skip && await TrySkipDuplicateAsync(item, item.Hints?.Artist ?? TitleParser.CleanUploader(item.Artist), item.Hints?.Title, cancellationToken).ConfigureAwait(false))
        {
            DeleteWorkingData(item.Id);
            return;
        }

        // 1. Download
        SetStage(item, DownloadStatus.Downloading, "Downloading", onProgress);
        var result = await ytDlp.DownloadAsync(new YtDlpDownloadRequest
        {
            Url = item.Url,
            WorkingDirectory = work,
            FormatSelector = BuildFormatSelector(item),
            // With a catalog cover (Spotify) the video thumbnail is only a fallback, fetched later if ever needed:
            // skipping it saves a download and an FFmpeg run inside yt-dlp for every song.
            WriteThumbnail = s.EmbedArtwork && item.Hints?.ArtworkUrl is null,
            ExtraArguments = NetworkOptions.DownloadArguments(s, MediaKind.Audio).ToList(),
        }, new SyncProgress<YtDlpProgress>(p =>
        {
            if (p.Status == "postprocess")
            {
                // e.g. SponsorBlock cutting non-music parts before Sonic converts the file.
                item.StageText = YtDlpOutputParser.DescribePostprocessor(p.Postprocessor);
            }
            else if (p.Status == "finished")
            {
                item.Progress = 100;
            }
            else
            {
                item.DownloadedBytes = p.DownloadedBytes ?? item.DownloadedBytes;
                item.TotalBytes = p.TotalBytes ?? item.TotalBytes;
                if (item.TotalBytes is > 0) item.Progress = Math.Clamp(item.DownloadedBytes * 100.0 / item.TotalBytes.Value, 0, 100);
            }

            item.SpeedBytesPerSecond = p.SpeedBytesPerSecond;
            item.EtaSeconds = p.EtaSeconds;
            onProgress(item);
        }), cancellationToken).ConfigureAwait(false);

        item.SpeedBytesPerSecond = null;
        item.EtaSeconds = null;
        if (File.Exists(result.MediaFilePath)) item.TotalBytes = new FileInfo(result.MediaFilePath).Length;

        var info = result.InfoJsonPath is not null ? await ytDlp.ReadInfoJsonAsync(result.InfoJsonPath, cancellationToken).ConfigureAwait(false) : null;
        var tags = BuildMetadata(item, info, s.CleanTitles);
        item.Title = tags.Title;
        item.Artist = tags.Artist;
        item.ThumbnailUrl ??= info?.ThumbnailUrl;
        item.DurationSeconds ??= info?.DurationSeconds;

        if (s.DuplicateHandling == DuplicateHandling.Skip && await TrySkipDuplicateAsync(item, tags.Artist, tags.Title, cancellationToken).ConfigureAwait(false))
        {
            DeleteWorkingData(item.Id);
            return;
        }

        // 2. Convert (or losslessly remux)
        SetStage(item, DownloadStatus.Converting, "Converting", onProgress);
        var converted = await ffmpeg.ConvertAudioAsync(result.MediaFilePath, Path.Combine(work, "output"), item.Format, item.Quality,
            new SyncProgress<double>(p =>
            {
                item.Progress = p;
                onProgress(item);
            }), cancellationToken).ConfigureAwait(false);

        // 3. Tag
        SetStage(item, DownloadStatus.Tagging, "Writing tags", onProgress);
        if (s.EmbedArtwork) await AttachArtworkAsync(item, result.ThumbnailPath, tags, work, s.CropArtworkToSquare, s.FindAlbumArt, cancellationToken).ConfigureAwait(false);
        tags.Comment = item.Url;
        try
        {
            await Task.Run(() =>
            {
                // With catalog details (Spotify) the source video's own tags (upload date, description…) are replaced
                // entirely; otherwise tags copied from the source by FFmpeg are kept and known values replace them.
                var fromCatalog = item.Hints is { Title: not null, Artist: not null };
                var existing = metadata.Read(converted, includeArtwork: false);
                if (!fromCatalog && !string.IsNullOrWhiteSpace(existing.Comment)) tags.Comment = null;
                metadata.Write(converted, tags, overwriteAll: fromCatalog);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TagLib.CorruptFileException or TagLib.UnsupportedFormatException or IOException && !cancellationToken.IsCancellationRequested)
        {
            // The audio is fine; a file TagLib can't tag is still worth keeping.
            logger.LogWarning(ex, "Couldn't write tags for {Url}", item.Url);
        }

        // 4. Move into the download folder without overwriting anything.
        cancellationToken.ThrowIfCancellationRequested();
        var relative = FileNameHelper.ExpandTemplate(item.FilenameTemplate, tags, info?.Uploader, info?.Id) + Path.GetExtension(converted);
        var destination = MoveToDestination(converted, Path.Combine(item.OutputDirectory, relative));
        item.FilePath = destination;
        item.TotalBytes = new FileInfo(destination).Length;
        logger.LogInformation("Saved {File}", destination);

        // 5. Remember the file and link it to a playlist entry if requested.
        try
        {
            var track = await trackStore.ImportFileAsync(destination, item.Url, CancellationToken.None).ConfigureAwait(false);
            if (track is not null && item.PlaylistEntryId is { } entryId)
            {
                await playlists.LinkEntryAsync(entryId, track.Id, CancellationToken.None).ConfigureAwait(false);
                // An .m3u8 next to the songs lists them in playlist order for any player, whatever the file names.
                if (item.Hints is { PlaylistId: { } playlistId, PlaylistName: { Length: > 0 } playlistName })
                {
                    var m3u = Path.Combine(item.OutputDirectory, FileNameHelper.SanitizeSegment(playlistName) + ".m3u8");
                    RequestPlaylistFile(m3u, playlistId);
                }
            }
        }
        catch (Exception ex)
        {
            // The file is saved; only playlist linking and duplicate detection miss it.
            logger.LogError(ex, "Downloaded file could not be recorded");
        }

        item.Progress = 100;
        DeleteWorkingData(item.Id);
    }

    /// <summary>Video: yt-dlp selects streams, merges them with FFmpeg and embeds subtitles/thumbnail/chapters.</summary>
    private async Task ExecuteVideoAsync(DownloadItem item, string work, Action<DownloadItem> onProgress, CancellationToken cancellationToken)
    {
        var options = item.Video ?? settings.Current.CreateDefaultVideoOptions();
        SetStage(item, DownloadStatus.Downloading, "Downloading", onProgress);

        var result = await ytDlp.DownloadAsync(new YtDlpDownloadRequest
        {
            Url = item.Url,
            WorkingDirectory = work,
            FormatSelector = BuildVideoFormatSelector(options),
            WriteThumbnail = false,
            ExtraArguments = [.. BuildVideoArguments(options), .. NetworkOptions.DownloadArguments(settings.Current, MediaKind.Video)],
        }, new SyncProgress<YtDlpProgress>(p =>
        {
            switch (p.Status)
            {
                case "postprocess":
                    item.Status = DownloadStatus.Converting;
                    item.StageText = YtDlpOutputParser.DescribePostprocessor(p.Postprocessor);
                    item.Progress = 0;
                    item.SpeedBytesPerSecond = null;
                    item.EtaSeconds = null;
                    break;
                case "finished":
                    // Video, audio and subtitles arrive as separate streams; each reports its own progress.
                    item.Progress = 100;
                    break;
                default:
                    item.Status = DownloadStatus.Downloading;
                    item.StageText = p.Stream switch
                    {
                        "video" => "Downloading video",
                        "audio" => "Downloading audio",
                        "subtitles" => "Downloading subtitles",
                        _ => "Downloading",
                    };
                    item.DownloadedBytes = p.DownloadedBytes ?? item.DownloadedBytes;
                    item.TotalBytes = p.TotalBytes ?? item.TotalBytes;
                    if (p.TotalBytes is > 0 && p.DownloadedBytes is { } done) item.Progress = Math.Clamp(done * 100.0 / p.TotalBytes.Value, 0, 100);
                    item.SpeedBytesPerSecond = p.SpeedBytesPerSecond;
                    item.EtaSeconds = p.EtaSeconds;
                    break;
            }

            onProgress(item);
        }), cancellationToken).ConfigureAwait(false);

        item.SpeedBytesPerSecond = null;
        item.EtaSeconds = null;
        var info = result.InfoJsonPath is not null ? await ytDlp.ReadInfoJsonAsync(result.InfoJsonPath, cancellationToken).ConfigureAwait(false) : null;
        item.Title = info?.Title ?? item.Title;
        item.Artist = info?.Uploader ?? item.Artist;
        item.ThumbnailUrl ??= info?.ThumbnailUrl;
        item.DurationSeconds ??= info?.DurationSeconds;

        cancellationToken.ThrowIfCancellationRequested();
        SetStage(item, DownloadStatus.Tagging, "Saving", onProgress);
        var relative = FileNameHelper.ExpandVideoTemplate(item.FilenameTemplate, info?.Title ?? item.Title, info?.Uploader ?? item.Artist,
            info?.Id, info?.UploadDate, info?.Height);
        var destination = MoveToDestination(result.MediaFilePath, Path.Combine(item.OutputDirectory, relative + Path.GetExtension(result.MediaFilePath)));

        // Separate subtitle files keep the video's name: "Video.en.srt". When embedding, yt-dlp leaves the
        // converted files behind; they're already inside the video and are discarded with the working folder.
        var baseName = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetFileNameWithoutExtension(destination));
        var savedSubtitles = 0;
        if (options.SubtitleMode == SubtitleMode.Separate)
        {
            foreach (var subtitle in result.SubtitlePaths)
            {
                var suffix = Path.GetFileName(subtitle)["media".Length..];
                MoveToDestination(subtitle, baseName + suffix);
                savedSubtitles++;
            }
        }

        item.FilePath = destination;
        item.TotalBytes = new FileInfo(destination).Length;
        item.Progress = 100;
        logger.LogInformation("Saved video {File} ({Mode} subtitles, {Count} files found, {Saved} saved separately)",
            destination, options.SubtitleMode, result.SubtitlePaths.Count, savedSubtitles);
        DeleteWorkingData(item.Id);
    }

    internal static string BuildVideoFormatSelector(VideoOptions v)
    {
        var h = v.MaxHeight > 0 ? $"[height<={v.MaxHeight}]" : string.Empty;
        var preferred = (v.Container, v.Codec) switch
        {
            // H.264 + AAC in MP4: the combination every player, TV and editor understands.
            (VideoContainer.Mp4, VideoCodecPreference.Compatible) => $"bv*[vcodec^=avc1]{h}+ba[ext=m4a]/b[ext=mp4]{h}/",
            (VideoContainer.Webm, _) => $"bv*[ext=webm]{h}+ba[ext=webm]/",
            (_, VideoCodecPreference.Compatible) => $"bv*[vcodec^=avc1]{h}+ba/",
            _ => string.Empty,
        };
        // Fall back to the best streams within the height limit, then to anything at all.
        return $"{preferred}bv*{h}+ba/b{h}/bv*+ba/b";
    }

    internal static List<string> BuildVideoArguments(VideoOptions v)
    {
        var container = v.Container switch
        {
            VideoContainer.Mkv => "mkv",
            VideoContainer.Webm => "webm",
            _ => "mp4",
        };
        // --no-embed-info-json: MKV would otherwise carry the info.json (with request headers) as an attachment.
        var args = new List<string> { "--no-embed-info-json", "--merge-output-format", container == "webm" ? "webm/mkv" : container };
        if (container != "webm") args.AddRange(["--remux-video", container]);
        if (v.EmbedMetadata) args.Add("--embed-metadata");
        if (v.EmbedChapters) args.Add("--embed-chapters");
        // WebM can't carry cover art.
        if (v.EmbedThumbnail && container != "webm") args.Add("--embed-thumbnail");

        var languages = string.Join(',', (v.SubtitleLanguages ?? string.Empty)
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (v.SubtitleMode != SubtitleMode.None && languages.Length > 0)
        {
            var format = v.SubtitleFormat;
            if (v.SubtitleMode == SubtitleMode.Embed)
            {
                // Containers only accept certain subtitle codecs: WebM → WebVTT, MP4 → mov_text (from SRT/VTT).
                if (container == "webm") format = SubtitleFormat.Vtt;
                else if (container == "mp4" && format == SubtitleFormat.Ass) format = SubtitleFormat.Srt;
            }

            var ext = format switch
            {
                SubtitleFormat.Vtt => "vtt",
                SubtitleFormat.Ass => "ass",
                _ => "srt",
            };
            args.Add("--write-subs");
            if (v.IncludeAutoSubtitles) args.Add("--write-auto-subs");
            args.AddRange(["--sub-langs", languages, "--sub-format", $"{ext}/best", "--convert-subs", ext]);
            if (v.SubtitleMode == SubtitleMode.Embed) args.Add("--embed-subs");
        }

        return args;
    }

    private async Task<bool> TrySkipDuplicateAsync(DownloadItem item, string? artist, string? title, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) return false;
        var existing = await trackStore.FindByKeyAsync(artist, title, ct).ConfigureAwait(false);
        if (existing is null) return false;
        // A playlist song counts as there only in the playlist's own folder; elsewhere it is downloaded again.
        if (item.PlaylistEntryId is not null && !FileNameHelper.IsInFolder(existing.FilePath, item.OutputDirectory)) return false;

        logger.LogInformation("Skipping {Artist} - {Title}: already downloaded to {Path}", artist, title, existing.FilePath);
        item.Status = DownloadStatus.Skipped;
        item.FilePath = existing.FilePath;
        item.ErrorMessage = "Already downloaded";
        item.Progress = 100;
        if (item.PlaylistEntryId is { } entryId) await playlists.LinkEntryAsync(entryId, existing.Id, ct).ConfigureAwait(false);
        return true;
    }

    internal static string BuildFormatSelector(DownloadItem item)
    {
        var preferred = item.Format switch
        {
            AudioFormat.M4a => "bestaudio[ext=m4a]/",
            AudioFormat.Opus or AudioFormat.Ogg => "bestaudio[acodec=opus]/",
            AudioFormat.Mp3 => "bestaudio[acodec=mp3]/",
            _ => string.Empty,
        };
        var specific = string.IsNullOrWhiteSpace(item.FormatId) ? string.Empty : item.FormatId + "/";
        return specific + preferred + "bestaudio/best";
    }

    internal static TrackMetadata BuildMetadata(DownloadItem item, MediaInfo? info, bool cleanTitles)
    {
        var hints = item.Hints;
        var title = hints?.Title;
        var artist = hints?.Artist;

        if (info is not null)
        {
            title ??= info.Track;
            artist ??= info.Artist;
            if (title is null)
            {
                if (artist is null && TitleParser.TrySplitArtistTitle(info.Title, out var a, out var t))
                {
                    artist = a;
                    title = t;
                }
                else
                {
                    title = cleanTitles ? TitleParser.Clean(info.Title) : info.Title;
                }
            }

            artist ??= info.Uploader;
        }
        else
        {
            if (title is null && item.Title is not null)
            {
                if (artist is null && TitleParser.TrySplitArtistTitle(item.Title, out var a, out var t))
                {
                    artist = a;
                    title = t;
                }
                else
                {
                    title = cleanTitles ? TitleParser.Clean(item.Title) : item.Title;
                }
            }

            artist ??= item.Artist;
        }

        return new TrackMetadata
        {
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            Artist = string.IsNullOrWhiteSpace(artist) ? null : TitleParser.CleanUploader(artist)?.Trim(),
            Album = hints?.Album ?? info?.Album,
            AlbumArtist = hints?.AlbumArtist ?? info?.AlbumArtist,
            TrackNumber = hints?.TrackNumber ?? info?.TrackNumber,
            DiscNumber = hints?.DiscNumber ?? info?.DiscNumber,
            Grouping = hints?.PlaylistName,
            PlaylistPosition = hints?.PlaylistPosition,
            Year = hints?.Year ?? info?.ReleaseYear,
            Genre = hints?.Genre ?? info?.Genre,
        };
    }

    private async Task AttachArtworkAsync(DownloadItem item, string? thumbnailPath, TrackMetadata tags, string work, bool crop, bool findAlbumArt, CancellationToken ct)
    {
        try
        {
            string? source = null;
            var isAlbumArt = false;
            if (item.Hints?.ArtworkUrl is { } artUrl && await DownloadHintArtworkAsync(artUrl, work, ct).ConfigureAwait(false) is { } hinted)
            {
                source = hinted;
                isAlbumArt = true;
            }
            else if (findAlbumArt && await FindAlbumArtAsync(item, tags, work, ct).ConfigureAwait(false) is { } found)
            {
                source = found;
                isAlbumArt = true;
            }
            else if (thumbnailPath is not null && File.Exists(thumbnailPath))
            {
                source = thumbnailPath;
            }
            else if (item.ThumbnailUrl is { } thumbUrl && await DownloadHintArtworkAsync(thumbUrl, work, ct).ConfigureAwait(false) is { } thumb)
            {
                // The thumbnail wasn't written by yt-dlp (a catalog cover was expected): fetch it now.
                source = thumb;
            }

            if (source is null) return;
            // A catalog cover that is already a square JPEG of a sensible size is used as is (no FFmpeg run).
            var bytes = await File.ReadAllBytesAsync(source, ct).ConfigureAwait(false);
            if (isAlbumArt && ImageInfo.JpegSize(bytes) is { } size && size.Width == size.Height && size.Width is >= 300 and <= 1600)
            {
                tags.Artwork = bytes;
                tags.ArtworkMimeType = "image/jpeg";
                return;
            }

            var cover = await ffmpeg.PrepareArtworkAsync(source, Path.Combine(work, "cover-final.jpg"), crop && !isAlbumArt, ct).ConfigureAwait(false);
            tags.Artwork = await File.ReadAllBytesAsync(cover, ct).ConfigureAwait(false);
            tags.ArtworkMimeType = "image/jpeg";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Missing artwork should not fail the whole download (HttpClient timeouts also land here).
            logger.LogWarning(ex, "Could not prepare artwork for {Url}", item.Url);
        }
    }

    /// <summary>The catalog cover (Spotify): three tries with a short timeout each; null lets other sources take over.</summary>
    private async Task<string?> DownloadHintArtworkAsync(string url, string work, CancellationToken ct)
    {
        var http = httpFactory.CreateClient(DependencyService.HttpClientName);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var bytes = await http.GetByteArrayAsync(url, timeout.Token).ConfigureAwait(false);
                if (bytes.Length == 0) continue;
                var path = Path.Combine(work, "hint-artwork.img");
                await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
                return path;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogInformation(ex, "Cover download failed ({Attempt}/3): {Url}", attempt + 1, url);
                await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), ct).ConfigureAwait(false);
            }
        }

        return null;
    }

    /// <summary>
    /// Replaces the video thumbnail with the real album cover when a catalog match is confident.
    /// Also fills an empty album and year from the same release.
    /// </summary>
    private async Task<string?> FindAlbumArtAsync(DownloadItem item, TrackMetadata tags, string work, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tags.Title) || string.IsNullOrWhiteSpace(tags.Artist)) return null;
        try
        {
            var candidates = await coverArt.SearchAsync(tags.Artist, tags.Title!, item.DurationSeconds, ct).ConfigureAwait(false);
            if (candidates.FirstOrDefault() is not { Score: >= CoverArtService.ConfidentScore } best) return null;
            var bytes = await coverArt.DownloadAsync(best, ct).ConfigureAwait(false);
            if (bytes.Length == 0) return null;
            var path = Path.Combine(work, "album-art.img");
            await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
            tags.Album ??= best.Album;
            tags.Year ??= best.Year is > 0 ? (uint)best.Year.Value : null;
            logger.LogInformation("Album art for {Title}: {Album} ({Source}, score {Score:0.00})", tags.Title, best.Album, best.Source, best.Score);
            return path;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Album art lookup failed for {Url}", item.Url);
            return null;
        }
    }

    /// <summary>
    /// Items queued from a quick playlist read may carry only the video's id as their title (VK). A short read of
    /// the video fills in the name, channel, cover and length, so the Downloads list shows them while it downloads.
    /// </summary>
    private async Task FillMissingDetailsAsync(DownloadItem item, Action<DownloadItem> onProgress, CancellationToken ct)
    {
        if (!PlaylistEntryDetails.LooksLikeId(item.Title, item.Url)) return;
        try
        {
            var info = await ytDlp.AnalyzeAsync(item.Url, ct).ConfigureAwait(false);
            if (info.IsPlaylist || PlaylistEntryDetails.LacksTitle(info)) return;
            item.Title = info.Title;
            item.Artist ??= info.DisplayArtist;
            item.ThumbnailUrl ??= info.ThumbnailUrl;
            item.DurationSeconds ??= info.DurationSeconds;
            onProgress(item);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Couldn't read the details of {Url} before downloading", item.Url);
        }
    }

    private static void SetStage(DownloadItem item, DownloadStatus status, string text, Action<DownloadItem> onProgress)
    {
        item.Status = status;
        item.StageText = text;
        item.Progress = 0;
        onProgress(item);
    }

    private static void EnsureOutputDirectory(string dir)
    {
        if (FileNameHelper.ValidateDirectory(dir) is { } error) throw new InvalidOperationException($"Invalid download folder: {error}");
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Sonic doesn't have permission to write to \"{dir}\". Choose another download folder in Settings.");
        }
    }

    private static string MoveToDestination(string source, string desired)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(desired)!);
        for (var attempt = 0; ; attempt++)
        {
            var target = FileNameHelper.GetUniquePath(desired);
            try
            {
                File.Move(source, target, overwrite: false);
                return target;
            }
            catch (IOException) when (File.Exists(target) && attempt < 5)
            {
                // Another download claimed the same name between the check and the move; pick the next one.
            }
        }
    }
}
