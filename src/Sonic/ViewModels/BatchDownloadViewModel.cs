using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Sonic.Core.Abstractions;
using Sonic.Core.Helpers;
using Sonic.Core.Models;
using Sonic.Core.Services;
using Sonic.Helpers;
using Sonic.Services;

namespace Sonic.ViewModels;

public enum BatchItemState
{
    Ready,
    NotSearched,
    Searching,
    Found,
    NotFound,
    Error,
}

public sealed partial class BatchItemViewModel : ObservableObject
{
    private int _alternativeIndex;
    private string? _errorTitle;

    public BatchItemViewModel(BatchEntry entry, int index)
    {
        Entry = entry;
        _index = index;
        _state = entry.IsLink ? BatchItemState.Ready : BatchItemState.NotSearched;
        if (entry.Url is not { } url) return;

        // Links that can't be queued as-is: say why up front instead of failing at download time.
        var problem = SourceDetector.Detect(url) == SourcePlatform.Spotify ? "Spotify links: use Import playlist on Home"
            : SourceDetector.IsProtectedStreamingService(url) ? "This service is DRM-protected and can't be downloaded"
            : IsPlaylistOnlyLink(url) ? "Playlist link — open it on Home to pick videos"
            : null;
        if (problem is not null)
        {
            _errorTitle = "Can't download this link";
            _error = problem;
            _state = BatchItemState.Error;
        }
    }

    public BatchEntry Entry { get; }

    /// <summary>Position in the list; reused items get a new one when the list is re-parsed.</summary>
    [ObservableProperty] private int _index;

    public string Input => Entry.Display;
    public IReadOnlyList<MediaInfo> Alternatives { get; private set; } = [];

    /// <summary>Title of an earlier download of this link (from the history), when known.</summary>
    internal string? KnownTitle { get; set; }

    [ObservableProperty] private bool _isSelected = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MatchTitle), nameof(MatchDetails), nameof(Thumbnail), nameof(StatusGlyph), nameof(IsSearching), nameof(CanCycle), nameof(IsReady))]
    private BatchItemState _state;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MatchTitle), nameof(MatchDetails), nameof(Thumbnail), nameof(IsReady))]
    private MediaInfo? _match;

    [ObservableProperty] private string _error = string.Empty;

    /// <summary>Found in the download history; such items start deselected.</summary>
    [ObservableProperty] private bool _isDownloaded;

    /// <summary>The URL last looked up in the history (avoids repeated lookups).</summary>
    internal string? CheckedUrl { get; set; }

    public bool IsSearching => State == BatchItemState.Searching;
    public bool IsReady => State == BatchItemState.Ready || (State == BatchItemState.Found && Match is not null);
    public bool CanCycle => State == BatchItemState.Found && Alternatives.Count > 1;
    public string? Url => Entry.Url ?? Match?.Url;
    public string? Thumbnail => Match?.ThumbnailUrl;

    public string MatchTitle => State switch
    {
        BatchItemState.Ready => "Direct link",
        BatchItemState.NotSearched => "Not searched yet",
        BatchItemState.Searching => "Searching…",
        BatchItemState.Found => Match?.Title ?? "Found",
        BatchItemState.NotFound => "Nothing found",
        _ => _errorTitle ?? "Search failed",
    };

    public string MatchDetails
    {
        get
        {
            if (State == BatchItemState.Error) return Error;
            if (State == BatchItemState.Ready) return SourceDetector.GetDisplayName(SourceDetector.Detect(Entry.Url));
            if (Match is not { } m) return string.Empty;
            var parts = new List<string?> { m.Uploader, m.DurationSeconds is > 0 ? Format.Duration(m.DurationSeconds) : null };
            if (Entry.DurationSeconds is > 0 && m.DurationSeconds is > 0)
            {
                var diff = Math.Abs(m.DurationSeconds.Value - Entry.DurationSeconds.Value);
                parts.Add(diff <= 3 ? "length matches" : $"{diff:0}s longer/shorter");
            }

            if (Alternatives.Count > 1) parts.Add($"match {_alternativeIndex + 1} of {Alternatives.Count}");
            return string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));
        }
    }

    public string StatusGlyph => State switch
    {
        BatchItemState.Ready or BatchItemState.Found => Glyphs.Completed,
        BatchItemState.NotFound or BatchItemState.Error => Glyphs.Warning,
        BatchItemState.Searching => Glyphs.Search,
        _ => Glyphs.Clock,
    };

    private static bool IsPlaylistOnlyLink(string url) =>
        SourceDetector.Detect(url) is SourcePlatform.YouTube or SourcePlatform.YouTubeMusic
        && !SourceDetector.CanonicalKey(url).StartsWith("youtube:", StringComparison.Ordinal)
        && SourceDetector.TryNormalizeUrl(url, out var uri)
        && uri.Query.TrimStart('?').Split('&').Any(p => p.StartsWith("list=", StringComparison.Ordinal));

    /// <summary>Marks the item as failed with a short title and the reason shown under it.</summary>
    public void Fail(string title, string message)
    {
        _errorTitle = title;
        Error = message;
        if (State == BatchItemState.Error)
        {
            OnPropertyChanged(nameof(MatchTitle));
            OnPropertyChanged(nameof(MatchDetails));
        }
        else State = BatchItemState.Error;
    }

    public void SetResults(IReadOnlyList<MediaInfo> results)
    {
        // Prefer the result whose length matches the list (when known), otherwise the top search hit.
        var target = Entry.DurationSeconds;
        var ordered = target is > 0
            ? results.OrderBy(r => r.DurationSeconds is > 0 ? Math.Abs(r.DurationSeconds.Value - target.Value) <= 15 ? 0 : 1 : 2)
                .ThenBy(r => r.DurationSeconds is > 0 ? Math.Abs(r.DurationSeconds.Value - target.Value) : double.MaxValue).ToList()
            : results.ToList();
        // The same scoring as playlist downloads (title/artist/length, no karaoke/cover/live) picks the first match.
        var best = PlaylistDownloadService.PickBest(new PlaylistEntry
        {
            Title = Entry.Title ?? Entry.Display,
            Artist = Entry.Artist,
            Album = Entry.Album,
            DurationSeconds = Entry.DurationSeconds ?? 0,
        }, results);
        if (best is not null && ordered.Remove(best)) ordered.Insert(0, best);
        _errorTitle = null;
        Alternatives = ordered;
        _alternativeIndex = 0;
        Match = ordered.FirstOrDefault();
        State = Match is null ? BatchItemState.NotFound : BatchItemState.Found;
        OnPropertyChanged(nameof(CanCycle));
        OnPropertyChanged(nameof(MatchDetails));
    }

    [RelayCommand]
    private void NextMatch()
    {
        if (Alternatives.Count < 2) return;
        _alternativeIndex = (_alternativeIndex + 1) % Alternatives.Count;
        // The history check was for the previous match: clear it so the new URL is looked up again.
        if (IsDownloaded)
        {
            IsDownloaded = false;
            IsSelected = true;
        }

        CheckedUrl = null;
        Match = Alternatives[_alternativeIndex];
        OnPropertyChanged(nameof(MatchDetails));
    }
}

/// <summary>
/// Downloads a list of links and/or "Artist - Title" queries (pasted, or loaded from .txt/.csv/.m3u).
/// Queries are searched on YouTube and shown for review before anything is downloaded.
/// </summary>
public sealed partial class BatchDownloadViewModel : ObservableObject
{
    private const int SearchParallelism = 3;
    private readonly IYtDlpService ytDlp;
    private readonly IDownloadQueueService queue;
    private readonly IPlaylistService playlists;
    private readonly ISettingsService settings;
    private readonly IWindowService windows;
    private readonly IUiDispatcher dispatcher;
    private readonly ILogger<BatchDownloadViewModel> logger;

    public BatchDownloadViewModel(
        IYtDlpService ytDlp,
        IDownloadQueueService queue,
        IPlaylistService playlists,
        ISettingsService settings,
        IWindowService windows,
        IUiDispatcher dispatcher,
        ILogger<BatchDownloadViewModel> logger)
    {
        this.ytDlp = ytDlp;
        this.queue = queue;
        this.playlists = playlists;
        this.settings = settings;
        this.windows = windows;
        this.dispatcher = dispatcher;
        this.logger = logger;
        var s = settings.Current;
        _modeIndex = s.LastMediaKind == MediaKind.Video ? 1 : 0;
        _selectedFormat = Options.Find(Options.Formats, s.DefaultFormat);
        _selectedVideoQuality = Options.PickHeight(Options.StandardVideoQualities, s.DefaultVideoMaxHeight);
        _recentFolders = s.RecentFolders.ToList();
        _downloadInOrder = s.DownloadPlaylistsInOrder;
        ApplyDefaultFolder();
    }

    /// <summary>Download the list one item at a time, top first (shared with playlists).</summary>
    [ObservableProperty] private bool _downloadInOrder;

    partial void OnDownloadInOrderChanged(bool value) => _ = settings.UpdateAsync(s => s.DownloadPlaylistsInOrder = value);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FolderError), nameof(HasFolderError))]
    private string _saveToFolder = string.Empty;

    [ObservableProperty] private string _defaultFolder = string.Empty;
    [ObservableProperty] private IReadOnlyList<string> _recentFolders;

    public string? FolderError => FileNameHelper.ValidateDirectory(SaveToFolder);
    public bool HasFolderError => FolderError is not null;

    private void ApplyDefaultFolder()
    {
        var newDefault = IsVideoMode ? settings.Current.VideoDirectory : settings.Current.DownloadDirectory;
        if (string.IsNullOrWhiteSpace(SaveToFolder) || string.Equals(SaveToFolder, DefaultFolder, StringComparison.OrdinalIgnoreCase))
            SaveToFolder = newDefault;
        DefaultFolder = newDefault;
    }

    partial void OnModeIndexChanged(int value) => ApplyDefaultFolder();

    private IReadOnlyList<BatchEntry>? _fileEntries;
    private bool _fileTruncated;
    private bool _truncated;
    private Task<IReadOnlyDictionary<string, DownloadItem>>? _history;
    private bool _settingTextFromFile;
    private CancellationTokenSource? _parseDebounce;
    private CancellationTokenSource? _searchCts;

    public ObservableCollection<BatchItemViewModel> Items { get; } = [];
    public IReadOnlyList<Option<AudioFormat>> FormatOptions => Options.Formats;
    public IReadOnlyList<Option<int>> VideoQualityOptions => Options.StandardVideoQualities;

    [ObservableProperty] private string _inputText = string.Empty;
    [ObservableProperty] private string _fileName = string.Empty;
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private string _summary = "Paste links or song names, one per line — or open a .txt, .csv, .tsv or .m3u file.";
    [ObservableProperty] private string _error = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVideoMode), nameof(IsAudioMode), nameof(CanSaveAsPlaylist))]
    private int _modeIndex;

    [ObservableProperty] private Option<AudioFormat> _selectedFormat;
    [ObservableProperty] private Option<int> _selectedVideoQuality;
    [ObservableProperty] private bool _saveAsPlaylist;
    [ObservableProperty] private string _playlistName = "Batch " + DateTime.Now.ToString("d MMM yyyy", CultureInfo.GetCultureInfo("en-US"));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadButtonText), nameof(CanDownload))]
    private int _readyCount;

    [ObservableProperty] private int _unsearchedCount;

    public bool IsVideoMode => ModeIndex == 1;
    public bool IsAudioMode => !IsVideoMode;
    public bool CanSaveAsPlaylist => IsAudioMode;
    public bool CanDownload => ReadyCount > 0 && !IsSearching;
    public string DownloadButtonText => ReadyCount > 0 ? $"Download {ReadyCount}" : "Download";
    public int QueuedCount { get; private set; }

    partial void OnIsSearchingChanged(bool value) => OnPropertyChanged(nameof(CanDownload));

    partial void OnInputTextChanged(string value)
    {
        if (!_settingTextFromFile)
        {
            _fileEntries = null; // edited by hand: parse the text instead of the file's columns
            FileName = string.Empty;
        }

        _parseDebounce?.Cancel();
        _parseDebounce = new CancellationTokenSource();
        var token = _parseDebounce.Token;
        _ = Task.Delay(350, token).ContinueWith(t => { if (!t.IsCanceled) dispatcher.Post(Rebuild); }, TaskScheduler.Default);
    }

    public void LoadText(string text)
    {
        InputText = text;
        Rebuild();
    }

    public async Task LoadFileAsync(string path)
    {
        try
        {
            var (entries, truncated) = await Task.Run(() =>
            {
                var parsed = BatchListParser.ParseFile(path, out var cut);
                return (parsed, cut);
            });
            _fileEntries = entries;
            _fileTruncated = truncated;
            _settingTextFromFile = true;
            InputText = string.Join(Environment.NewLine, entries.Select(e => e.Url ?? e.Display));
            _settingTextFromFile = false;
            FileName = Path.GetFileName(path);
            if (Path.GetFileNameWithoutExtension(path) is { Length: > 0 } name) PlaylistName = name;
            Rebuild();
            Error = entries.Count == 0 ? "No songs or links were found in that file." : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = "The file couldn't be read: " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task OpenFileAsync()
    {
        var path = await windows.PickOpenFileAsync(".txt", ".csv", ".tsv", ".m3u", ".m3u8");
        if (path is not null) await LoadFileAsync(path);
    }

    private void Rebuild()
    {
        var truncated = _fileTruncated;
        var entries = _fileEntries ?? BatchListParser.ParseLines(InputText, out truncated);
        _truncated = truncated;
        // Keep results that were already searched when the same line is still present.
        var previous = new Dictionary<string, BatchItemViewModel>(StringComparer.Ordinal);
        foreach (var i in Items) previous.TryAdd(BatchListParser.KeyOf(i.Entry), i);
        Items.Clear();
        var index = 1;
        foreach (var entry in entries)
        {
            var item = previous.Remove(BatchListParser.KeyOf(entry), out var old) && old.Entry == entry ? old : CreateItem(entry, index);
            item.Index = index;
            Items.Add(item);
            index++;
        }

        UpdateCounts();
        _ = MarkDownloadedAsync(Items.ToList());
    }

    /// <summary>Creates a row and subscribes to it once (reused rows keep their single subscription).</summary>
    private BatchItemViewModel CreateItem(BatchEntry entry, int index)
    {
        var item = new BatchItemViewModel(entry, index);
        item.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(BatchItemViewModel.IsSelected) or nameof(BatchItemViewModel.State) or nameof(BatchItemViewModel.IsDownloaded):
                    UpdateCounts();
                    break;
                case nameof(BatchItemViewModel.Match) when item.Url is { } url && item.CheckedUrl != url && Items.Contains(item):
                    // A new match (search result or "next match"): look the new link up in the history.
                    _ = MarkDownloadedAsync([item]);
                    break;
            }
        };
        return item;
    }

    /// <summary>Flags (and deselects) items that were downloaded before.</summary>
    private async Task MarkDownloadedAsync(IReadOnlyList<BatchItemViewModel> items)
    {
        if (!settings.Current.WarnAlreadyDownloaded) return;
        var toCheck = new List<(BatchItemViewModel Item, string Url)>();
        foreach (var item in items)
        {
            if (item.Url is not { } url || item.CheckedUrl == url) continue;
            item.CheckedUrl = url;
            toCheck.Add((item, url));
        }

        if (toCheck.Count == 0) return;
        try
        {
            // The history is read once for the dialog, not once per item.
            _history ??= queue.FindPreviousDownloadsAsync();
            var history = await _history;
            // File.Exists touches the disk (possibly a network drive): keep it off the UI thread.
            var found = await Task.Run(() => toCheck
                .Select(c => history.TryGetValue(SourceDetector.CanonicalKey(c.Url), out var d) && d.FilePath is { } file && File.Exists(file) ? d : null)
                .ToList());
            for (var n = 0; n < toCheck.Count; n++)
            {
                var (item, url) = toCheck[n];
                if (item.Url != url) continue; // the match changed meanwhile; that change starts its own check
                item.IsDownloaded = found[n] is not null;
                if (found[n] is not { } previous) continue;
                item.KnownTitle = previous.Title;
                if (item.IsSelected) item.IsSelected = false;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "History lookup failed");
            _history = null;
            foreach (var (item, url) in toCheck)
            {
                if (item.CheckedUrl == url) item.CheckedUrl = null;
            }
        }
    }

    private void UpdateCounts()
    {
        ReadyCount = Items.Count(i => i.IsSelected && i.IsReady);
        UnsearchedCount = Items.Count(i => i.IsSelected && i.State == BatchItemState.NotSearched);
        var links = Items.Count(i => i.Entry.IsLink);
        var blocked = Items.Count(i => i.Entry.IsLink && i.State == BatchItemState.Error);
        var downloaded = Items.Count(i => i.IsDownloaded);
        Summary = Items.Count == 0
            ? "Paste links or song names, one per line — or open a .txt, .csv, .tsv or .m3u file."
            : $"{Format.Count(Items.Count, "item")}: {links} links, {Items.Count - links} to search" +
              (UnsearchedCount > 0 ? $" · {UnsearchedCount} not searched yet — select Find matches" : string.Empty) +
              (blocked > 0 ? $" · {Format.Count(blocked, "link")} can't be downloaded here" : string.Empty) +
              (downloaded > 0 ? $" · {Format.Count(downloaded, "item")} already downloaded (deselected)" : string.Empty) +
              (_truncated ? $" · Only the first {BatchListParser.MaxEntries.ToString("N0", CultureInfo.GetCultureInfo("en-US"))} were loaded" : string.Empty);
    }

    [RelayCommand]
    private async Task FindMatchesAsync()
    {
        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;
        // Links are never searched (an Error on a link means it can't be downloaded, not that a search failed).
        var pending = Items.Where(i => i.IsSelected && !i.Entry.IsLink && i.State is BatchItemState.NotSearched or BatchItemState.Error or BatchItemState.NotFound).ToList();
        if (pending.Count == 0) return;

        IsSearching = true;
        Error = string.Empty;
        var suffix = IsVideoMode ? string.Empty : " audio";
        using var gate = new SemaphoreSlim(SearchParallelism);
        try
        {
            await Task.WhenAll(pending.Select(async item =>
            {
                await gate.WaitAsync(token);
                try
                {
                    dispatcher.Post(() => item.State = BatchItemState.Searching);
                    var results = await ytDlp.SearchAsync(item.Entry.Query + suffix, 3, token);
                    dispatcher.Post(() => item.SetResults(results));
                }
                catch (OperationCanceledException)
                {
                    dispatcher.Post(() => item.State = BatchItemState.NotSearched);
                }
                catch (Exception ex) when (ex is YtDlpException or DependencyMissingException)
                {
                    dispatcher.Post(() =>
                    {
                        item.Error = ex.Message;
                        item.State = BatchItemState.Error;
                    });
                }
                finally
                {
                    gate.Release();
                }
            }));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsSearching = false;
            UpdateCounts();
            _ = MarkDownloadedAsync(Items.ToList());
            var failed = Items.Where(i => !i.Entry.IsLink && i.State == BatchItemState.Error).ToList();
            if (failed.Count > 0) Error = $"{failed.Count} searches failed. {failed[0].Error}";
        }
    }

    [RelayCommand]
    private void StopSearching() => _searchCts?.Cancel();

    [RelayCommand]
    private void SelectAll(bool select)
    {
        foreach (var i in Items) i.IsSelected = select;
    }

    /// <summary>Queues every selected item that has a link or a confirmed match. Returns false to keep the dialog open.</summary>
    public async Task<bool> DownloadAsync()
    {
        var ready = Items.Where(i => i.IsSelected && i.IsReady && i.Url is not null).ToList();
        if (ready.Count == 0) return false;
        if (FolderError is { } folderError)
        {
            Error = "Check the folder: " + folderError;
            return false;
        }

        Error = string.Empty;
        var kind = IsVideoMode ? MediaKind.Video : MediaKind.Audio;

        // Skip links already waiting or running in the queue, and items that resolved to the same media.
        var keys = new HashSet<string>(
            queue.Items.Where(d => !d.Status.IsTerminal()).Select(d => SourceDetector.CanonicalKey(d.Url)),
            StringComparer.Ordinal);
        var alreadyQueued = 0;
        var toQueue = new List<BatchItemViewModel>();
        foreach (var i in ready)
        {
            if (keys.Add(SourceDetector.CanonicalKey(i.Url))) toQueue.Add(i);
            else
            {
                alreadyQueued++;
                i.IsSelected = false;
            }
        }

        if (toQueue.Count == 0)
        {
            Error = "Everything selected is already in the download queue.";
            return false;
        }

        ready = toQueue;
        IReadOnlyList<PlaylistEntry>? entries = null;
        try
        {
            if (SaveAsPlaylist && kind == MediaKind.Audio)
            {
                var playlist = await playlists.CreateAsync(string.IsNullOrWhiteSpace(PlaylistName) ? "Batch" : PlaylistName);
                entries = await playlists.AddExternalEntriesAsync(playlist.Id, ready.Select(i => new PlaylistEntry
                {
                    // Link-only lines: the found match or an earlier download knows the real title; the URL is the last resort.
                    Title = i.Entry.Title ?? i.Match?.Track ?? i.Match?.Title ?? i.KnownTitle ?? i.Entry.Display,
                    Artist = i.Entry.Artist ?? i.Match?.Artist ?? i.Match?.Uploader,
                    Album = i.Entry.Album,
                    DurationSeconds = i.Entry.DurationSeconds ?? i.Match?.DurationSeconds ?? 0,
                    ArtworkUrl = i.Match?.ThumbnailUrl,
                }).ToList());
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Couldn't create the playlist for the list");
            Error = "The playlist couldn't be created: " + ex.Message;
            return false;
        }

        var video = kind == MediaKind.Video ? settings.Current.CreateDefaultVideoOptions() : null;
        if (video is not null) video.MaxHeight = SelectedVideoQuality.Value;

        var sequenceKey = DownloadInOrder ? DownloadSequence.NewKey("list") : null;
        var queued = new List<BatchItemViewModel>();
        var failed = new List<(BatchItemViewModel Item, string Message)>();
        for (var n = 0; n < ready.Count; n++)
        {
            var item = ready[n];
            // Song lists know the real artist/title; use them for the tags instead of the video title.
            var hints = kind == MediaKind.Audio && item.Entry is { Title: { Length: > 0 }, Artist: { Length: > 0 } } e
                ? new MetadataHints { Title = e.Title, Artist = e.Artist, Album = e.Album }
                : null;
            try
            {
                await queue.EnqueueAsync(new DownloadRequest
                {
                    Url = item.Url!,
                    Kind = kind,
                    OutputDirectory = SaveToFolder.Trim(),
                    Video = video,
                    Title = item.Entry.Title ?? item.Match?.Title ?? item.KnownTitle,
                    Artist = item.Entry.Artist ?? item.Match?.Uploader,
                    ThumbnailUrl = item.Match?.ThumbnailUrl,
                    DurationSeconds = item.Match?.DurationSeconds,
                    Format = SelectedFormat.Value,
                    Hints = hints,
                    PlaylistEntryId = entries?[n].Id,
                    SequenceKey = sequenceKey,
                });
                QueuedCount++;
                queued.Add(item);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad link (DRM, unsupported site…) must not stop the rest of the list.
                logger.LogWarning(ex, "Couldn't queue {Url}", item.Url);
                failed.Add((item, ex.Message));
            }
        }

        if (queued.Count > 0) await settings.UpdateAsync(s => s.LastMediaKind = kind);
        if (failed.Count == 0) return true;

        // Keep the dialog open listing what failed; deselect what was queued so another click doesn't queue it twice.
        foreach (var item in queued) item.IsSelected = false;
        foreach (var (item, message) in failed) item.Fail("Couldn't queue", message);
        Error = $"{failed.Count} couldn't be queued: {failed[0].Message}" +
                (queued.Count > 0 ? $" {Format.Count(queued.Count, "item")} queued." : string.Empty) +
                (alreadyQueued > 0 ? $" {alreadyQueued} already in the queue." : string.Empty);
        return false;
    }

    public void Cancel()
    {
        _searchCts?.Cancel();
        _parseDebounce?.Cancel();
    }
}
