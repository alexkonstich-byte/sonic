using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Sonic.Core.Abstractions;
using Sonic.Core.Helpers;
using Sonic.Core.Models;
using Sonic.Core.Services;
using Sonic.Helpers;
using Sonic.Services;
using Windows.ApplicationModel.DataTransfer;

namespace Sonic.ViewModels;

public sealed partial class FormatChoice(MediaFormat? format)
{
    public MediaFormat? Format { get; } = format;

    public string Label => Format is null
        ? "Automatic (best available)"
        : string.Join(" · ", new[]
        {
            Format.AudioCodec?.Split('.')[0].ToUpperInvariant(),
            Format.AudioBitrateKbps is > 0 ? $"{Format.AudioBitrateKbps:0} kbps" : null,
            Format.SampleRate is > 0 ? $"{Format.SampleRate / 1000.0:0.#} kHz" : null,
            Format.FileSize is > 0 ? Helpers.Format.Bytes(Format.FileSize) : null,
            Format.Extension.ToUpperInvariant(),
        }.Where(s => !string.IsNullOrEmpty(s)));

    public override string ToString() => Label;
}

public sealed partial class PlaylistItemChoice(MediaInfo info, int index) : ObservableObject
{
    /// <summary>What the playlist read gave, replaced by the video's full details once they're loaded.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Subtitle), nameof(Thumbnail), nameof(DurationText))]
    private MediaInfo _info = info;

    public int Index { get; } = index;
    public string Title => IsLoadingDetails && PlaylistEntryDetails.LacksTitle(Info) ? "Loading title…" : Info.Title;

    /// <summary>Channel · upload date.</summary>
    public string Subtitle => string.Join(" · ", new[] { Info.DisplayArtist, PlaylistEntryDetails.FormatUploadDate(Info.UploadDate) }.Where(s => !string.IsNullOrEmpty(s)));

    public string? Thumbnail => Info.ThumbnailUrl ?? (Info.Source is SourcePlatform.YouTube or SourcePlatform.YouTubeMusic && Info.Id.Length == 11 ?$"https://i.ytimg.com/vi/{Info.Id}/mqdefault.jpg" : null);
    public string DurationText => Info.DurationSeconds is > 0 ? Helpers.Format.Duration(Info.DurationSeconds) : string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    private bool _isLoadingDetails;

    [ObservableProperty] private bool _isSelected = true;
}

public sealed partial class SubtitleChoice(SubtitleTrack track) : ObservableObject
{
    public SubtitleTrack Track { get; } = track;
    public string Label => Track.IsAuto ? $"{Track.Name} · auto-generated" : Track.Name;

    [ObservableProperty] private bool _isSelected;
}

public sealed partial class HomeViewModel : ObservableObject, INavigationAware
{
    private readonly IYtDlpService _ytDlp;
    private readonly IDownloadQueueService _queue;
    private readonly IPlaylistService _playlists;
    private readonly ISpotifyService _spotify;
    private readonly ISpotifyDownloadService _spotifyDownloads;
    private readonly ISettingsService _settings;
    private readonly INavigationService _navigation;
    private readonly IDialogService _dialogs;
    private readonly IShellLauncher _launcher;
    private readonly IInAppNotificationService _notifications;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger<HomeViewModel> _logger;
    private CancellationTokenSource? _analyzeCts;
    private CancellationTokenSource? _detailsCts;

    /// <summary>The link box text the shown analysis belongs to; editing the box to something else drops the stale card.</summary>
    private string? _analyzedUrl;

    /// <summary>Set while Select all/none flips every row, so each row doesn't recount the whole list.</summary>
    private bool _bulkSelecting;

    /// <summary>A header refresh is already scheduled; background details arrive per row and would otherwise re-render the header for each one.</summary>
    private bool _headerRefreshPending;

    /// <summary>The page moves keyboard focus back to the link box (after Clear, Download, Quick download).</summary>
    public event EventHandler? FocusUrlRequested;

    public HomeViewModel(
        IYtDlpService ytDlp,
        IDownloadQueueService queue,
        IPlaylistService playlists,
        ISpotifyService spotify,
        ISpotifyDownloadService spotifyDownloads,
        ISettingsService settings,
        INavigationService navigation,
        IDialogService dialogs,
        IShellLauncher launcher,
        IInAppNotificationService notifications,
        IUiDispatcher dispatcher,
        DownloadsStore downloads,
        ToolsStore tools,
        ILogger<HomeViewModel> logger)
    {
        _ytDlp = ytDlp;
        _queue = queue;
        _playlists = playlists;
        _spotify = spotify;
        _spotifyDownloads = spotifyDownloads;
        _settings = settings;
        _navigation = navigation;
        _dialogs = dialogs;
        _launcher = launcher;
        _notifications = notifications;
        _dispatcher = dispatcher;
        _logger = logger;
        Downloads = downloads;
        Tools = tools;
        var s = settings.Current;
        _selectedFormat = Options.Find(Options.Formats, s.DefaultFormat);
        _selectedQuality = Options.Find(Options.Qualities, s.DefaultQuality);
        _modeIndex = s.LastMediaKind == MediaKind.Video ? 1 : 0;
        _selectedContainer = Options.Find(Options.Containers, s.DefaultVideoContainer);
        _selectedVideoCodec = Options.Find(Options.VideoCodecs, s.DefaultVideoCodec);
        _selectedSubtitleMode = Options.Find(Options.SubtitleModes, s.DefaultSubtitleMode);
        _selectedSubtitleFormat = Options.Find(Options.SubtitleFormats, s.DefaultSubtitleFormat);
        _subtitleLanguagesText = s.DefaultSubtitleLanguages;
        _includeAutoSubtitles = s.IncludeAutoSubtitles;
        _embedThumbnail = s.EmbedVideoThumbnail;
        _embedChapters = s.EmbedVideoChapters;
        _filenameTemplate = _modeIndex == 1 ? s.VideoFilenameTemplate : s.FilenameTemplate;
        foreach (var q in Options.StandardVideoQualities) VideoQualityOptions.Add(q);
        _selectedVideoQuality = Options.PickHeight(VideoQualityOptions, s.DefaultVideoMaxHeight);
        UpdatePreview();
        ApplyDefaultFolder();
        LoadPresets();
        settings.Changed += (_, _) => dispatcher.Post(() =>
        {
            ApplyDefaultFolder();
            if (!_settings.Current.Presets.Select(p => p.Id).SequenceEqual(Presets.Select(p => p.Id))) LoadPresets();
            // Both checkboxes are shared with Download all / Download a list, which may have changed them.
            _numberPlaylistFiles = null;
            OnPropertyChanged(nameof(DownloadInOrder));
            OnPropertyChanged(nameof(NumberPlaylistFiles));
            UpdatePreview(); // "Clean up titles" changes the file name.
        });
        SearchResults.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasSearchResults));

        playlists.PlaylistsChanged += (_, _) => dispatcher.Post(() => _ = LoadRecentPlaylistsAsync());
    }

    public DownloadsStore Downloads { get; }
    public ToolsStore Tools { get; }
    public IReadOnlyList<Option<AudioFormat>> FormatOptions => Options.Formats;
    public IReadOnlyList<Option<AudioQuality>> QualityOptions => Options.Qualities;

    public ObservableCollection<PlaylistSummary> RecentPlaylists { get; } = [];
    public ObservableCollection<FormatChoice> SourceFormats { get; } = [];
    public ObservableCollection<PlaylistItemChoice> PlaylistItems { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceName), nameof(SourceGlyph), nameof(HasUrl), nameof(IsSpotifyUrl), nameof(IsSpotifySongList), nameof(AnalyzeButtonText), nameof(IsSearchQuery), nameof(CanQuickDownload), nameof(QuickDownloadToolTip))]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeCommand), nameof(QuickDownloadCommand))]
    private string _url = string.Empty;

    [ObservableProperty] private SourcePlatform _detectedSource;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeCommand))]
    private bool _isAnalyzing;

    /// <summary>What the progress row says while busy ("Analyzing link…", "Finding songs on YouTube… 3 of 40").</summary>
    [ObservableProperty] private string _analyzingText = AnalyzingLinkText;

    private const string AnalyzingLinkText = "Analyzing link…";

    /// <summary>Every run starts with the plain text; a Spotify run then replaces it, so a previous run's "3 of 40" never lingers.</summary>
    partial void OnIsAnalyzingChanged(bool value)
    {
        if (value) AnalyzingText = AnalyzingLinkText;
    }

    private const string AnalyzeErrorTitle = "Couldn't analyze this link";

    /// <summary>Title of the error bar; searches and Spotify downloads fail differently from analyzing a link.</summary>
    [ObservableProperty] private string _analysisErrorTitle = AnalyzeErrorTitle;

    private void ShowError(string title, string message)
    {
        AnalysisErrorTitle = title;
        AnalysisError = message;
    }

    /// <summary>Tool errors are logged; while the tool is still being installed or checked, say so instead of "not installed".</summary>
    private string DescribeToolError(Exception ex, string context)
    {
        _logger.LogWarning(ex, "{Context} failed", context);
        return ex is DependencyMissingException missing && Tools.Get(missing.Kind).IsChecking
            ? $"{Tools.Get(missing.Kind).DisplayName} is still being set up — try again in a moment."
            : ex.Message;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnalysis), nameof(IsSingleItem), nameof(IsPlaylist), nameof(AnalysisTitle), nameof(AnalysisSubtitle),
        nameof(AnalysisThumbnail), nameof(AnalysisDuration), nameof(AnalysisPlatform), nameof(AnalysisPlatformGlyph), nameof(PlaylistSummaryText))]
    private MediaInfo? _analysis;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCookieHint))]
    private string _analysisError = string.Empty;

    /// <summary>Sign-in related failures can be solved with cookies.</summary>
    public bool ShowCookieHint => AnalysisError is { Length: > 0 } e &&
        (e.Contains("cookies", StringComparison.OrdinalIgnoreCase) || e.Contains("not a bot", StringComparison.OrdinalIgnoreCase) || e.Contains("age-restricted", StringComparison.OrdinalIgnoreCase) || e.Contains("members", StringComparison.OrdinalIgnoreCase));

    [RelayCommand]
    private async Task BatchDownloadAsync() => await OpenBatchAsync(null, null);

    /// <summary>Opens the list download dialog (also used for files/text dropped on the page).</summary>
    public async Task OpenBatchAsync(string? filePath, string? text)
    {
        var queued = await _dialogs.BatchDownloadAsync(filePath, text);
        if (queued > 0) _notifications.ShowSuccess("Added to downloads", $"{Format.Count(queued, "item")} queued from your list.");
    }

    [RelayCommand]
    private void OpenCookieSettings() => _navigation.NavigateTo(PageKey.Settings, "cookies");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQualityEnabled), nameof(QualityHint))]
    private Option<AudioFormat> _selectedFormat;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QualityHint))]
    private Option<AudioQuality> _selectedQuality;

    [ObservableProperty] private FormatChoice? _selectedSourceFormat;
    [ObservableProperty] private int _selectedPlaylistCount;

    private void OnPlaylistItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Rows also change while their details load in the background; only ticking a box changes the count.
        if (_bulkSelecting || e.PropertyName != nameof(PlaylistItemChoice.IsSelected)) return;
        SelectedPlaylistCount = PlaylistItems.Count(p => p.IsSelected);
    }
    [ObservableProperty] private bool _hasRecentPlaylists;

    // ---- Audio / video mode ----
    public IReadOnlyList<Option<VideoContainer>> ContainerOptions => Options.Containers;
    public IReadOnlyList<Option<VideoCodecPreference>> VideoCodecOptions => Options.VideoCodecs;
    public IReadOnlyList<Option<SubtitleMode>> SubtitleModeOptions => Options.SubtitleModes;
    public IReadOnlyList<Option<SubtitleFormat>> SubtitleFormatOptions => Options.SubtitleFormats;
    public ObservableCollection<Option<int>> VideoQualityOptions { get; } = [];
    public ObservableCollection<SubtitleChoice> SubtitleChoices { get; } = [];

    [ObservableProperty] private int _modeIndex;
    [ObservableProperty] private Option<VideoContainer> _selectedContainer;
    [ObservableProperty] private Option<int>? _selectedVideoQuality;
    [ObservableProperty] private Option<VideoCodecPreference> _selectedVideoCodec;
    [ObservableProperty] private Option<SubtitleMode> _selectedSubtitleMode;
    [ObservableProperty] private Option<SubtitleFormat> _selectedSubtitleFormat;
    [ObservableProperty] private string _subtitleLanguagesText;
    [ObservableProperty] private bool _includeAutoSubtitles;
    [ObservableProperty] private bool _embedThumbnail;
    [ObservableProperty] private bool _embedChapters;
    [ObservableProperty] private string _filenameTemplate;
    [ObservableProperty] private string _filenameError = string.Empty;

    // ---- Save to ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FolderError), nameof(HasFolderError))]
    private string _saveToFolder = string.Empty;

    [ObservableProperty] private string _defaultFolder = string.Empty;
    [ObservableProperty] private IReadOnlyList<string> _recentFolders = [];

    public string? FolderError => FileNameHelper.ValidateDirectory(SaveToFolder);
    public bool HasFolderError => FolderError is not null;

    private void ApplyDefaultFolder()
    {
        var s = _settings.Current;
        var newDefault = IsVideoMode ? s.VideoDirectory : s.DownloadDirectory;
        // Follow the default unless the user picked a different folder for this download.
        if (string.IsNullOrWhiteSpace(SaveToFolder) || string.Equals(SaveToFolder, DefaultFolder, StringComparison.OrdinalIgnoreCase))
            SaveToFolder = newDefault;
        DefaultFolder = newDefault;
        RecentFolders = s.RecentFolders.ToList();
    }
    [ObservableProperty] private string _filenamePreview = string.Empty;

    public bool IsVideoMode => ModeIndex == 1;
    public bool ShowAudioOptions => !IsVideoMode;
    public bool ShowSourceFormat => IsSingleItem && !IsVideoMode;
    public bool IsSubtitleEnabled => SelectedSubtitleMode.Value != SubtitleMode.None;
    public bool ShowSubtitleChoices => IsVideoMode && IsSubtitleEnabled && IsSingleItem && SubtitleChoices.Count > 0;
    /// <summary>Playlists: subtitle availability differs per video, so languages are typed instead of picked.</summary>
    public bool ShowSubtitleLanguageBox => IsVideoMode && IsSubtitleEnabled && IsPlaylist;
    public bool ShowNoSubtitles => IsVideoMode && IsSubtitleEnabled && IsSingleItem && SubtitleChoices.Count == 0;
    public bool ShowNoVideoWarning => IsVideoMode && IsSingleItem && Analysis?.HasVideo == false;
    public string TokensHint => "Tokens: " + string.Join("  ", FileNameHelper.TokensFor(IsVideoMode ? MediaKind.Video : MediaKind.Audio)) + "   ·   use / for folders";

    private void RaiseModeProperties()
    {
        foreach (var name in new[]
                 {
                     nameof(IsVideoMode), nameof(ShowAudioOptions), nameof(ShowSourceFormat), nameof(IsSubtitleEnabled),
                     nameof(ShowSubtitleChoices), nameof(ShowSubtitleLanguageBox), nameof(ShowNoSubtitles), nameof(ShowNoVideoWarning), nameof(TokensHint),
                     nameof(QualityHint), nameof(PreviousDownloadText),
                 })
            OnPropertyChanged(name);
    }

    partial void OnModeIndexChanged(int value)
    {
        var kind = value == 1 ? MediaKind.Video : MediaKind.Audio;
        FilenameTemplate = kind == MediaKind.Video ? _settings.Current.VideoFilenameTemplate : _settings.Current.FilenameTemplate;
        ApplyDefaultFolder();
        RaiseModeProperties();
        UpdatePreview();
        _ = _settings.UpdateAsync(s => s.LastMediaKind = kind);
    }

    partial void OnSelectedSubtitleModeChanged(Option<SubtitleMode> value) => RaiseModeProperties();
    partial void OnSelectedContainerChanged(Option<VideoContainer> value) => UpdatePreview();
    partial void OnSelectedVideoQualityChanged(Option<int>? value) => UpdatePreview();
    partial void OnSelectedFormatChanged(Option<AudioFormat> value) => UpdatePreview();
    partial void OnFilenameTemplateChanged(string value) => UpdatePreview();
    partial void OnAnalysisChanged(MediaInfo? value)
    {
        RaiseModeProperties();
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        var kind = IsVideoMode ? MediaKind.Video : MediaKind.Audio;
        FilenameError = FileNameHelper.ValidateTemplate(FilenameTemplate, kind) ?? string.Empty;
        if (FilenameError.Length > 0)
        {
            FilenamePreview = string.Empty;
            return;
        }

        // For a playlist, the first row: its details may have been loaded in full since the analysis.
        var info = Analysis is { IsPlaylist: false } single ? single : PlaylistItems.FirstOrDefault()?.Info ?? Analysis?.Entries.FirstOrDefault();
        // Mirrors DownloadPipeline: a missing uploader or date stays missing ("Unknown…"), so the preview matches the saved file.
        var title = info?.Title ?? "Example title";
        var uploader = info?.Uploader;
        if (kind == MediaKind.Video)
        {
            var height = SelectedVideoQuality?.Value is > 0 and var h ? Math.Min(h, info?.VideoHeights.FirstOrDefault() is > 0 and var max ? max : h) : info?.VideoHeights.FirstOrDefault();
            FilenamePreview = FileNameHelper.ExpandVideoTemplate(FilenameTemplate, title, uploader, info?.Id ?? "dQw4w9WgXcQ", info?.UploadDate, height)
                              + "." + SelectedContainer.Value.ToString().ToLowerInvariant();
        }
        else
        {
            // Same steps as DownloadPipeline.BuildMetadata (titles are cleaned only when Settings say so).
            var artist = info?.Artist;
            var trackTitle = info?.Track;
            if (trackTitle is null)
            {
                if (artist is null && TitleParser.TrySplitArtistTitle(title, out var a, out var t))
                {
                    artist = a;
                    trackTitle = t;
                }
                else
                {
                    trackTitle = _settings.Current.CleanTitles ? TitleParser.Clean(title) : title;
                }
            }

            artist ??= uploader;
            var meta = new TrackMetadata
            {
                Title = string.IsNullOrWhiteSpace(trackTitle) ? null : trackTitle.Trim(),
                Artist = string.IsNullOrWhiteSpace(artist) ? null : TitleParser.CleanUploader(artist)?.Trim(),
                Album = info?.Album,
                TrackNumber = info?.TrackNumber,
                Year = info?.ReleaseYear,
                Genre = info?.Genre,
            };
            var ext = SelectedFormat.Value == AudioFormat.Original ? ".m4a" : FileNameHelper.GetExtension(SelectedFormat.Value);
            FilenamePreview = FileNameHelper.ExpandTemplate(FilenameTemplate, meta, uploader, info?.Id) + ext;
        }
    }

    [RelayCommand]
    private void ResetFilenameTemplate() => FilenameTemplate = FileNameHelper.DefaultTemplateFor(IsVideoMode ? MediaKind.Video : MediaKind.Audio);

    private void BuildVideoChoices(MediaInfo info)
    {
        var s = _settings.Current;
        VideoQualityOptions.Clear();
        VideoQualityOptions.Add(Options.HeightOption(0));
        var heights = info.IsPlaylist || info.VideoHeights.Count == 0 ? Options.StandardHeights : info.VideoHeights.Where(h => h >= 144);
        foreach (var h in heights) VideoQualityOptions.Add(Options.HeightOption(h));
        SelectedVideoQuality = Options.PickHeight(VideoQualityOptions, s.DefaultVideoMaxHeight);

        SubtitleChoices.Clear();
        var wanted = (SubtitleLanguagesText ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var choices = info.Subtitles.Select(track =>
        {
            var code = track.IsAuto && track.Code.EndsWith("-orig", StringComparison.Ordinal) ? track.Code[..^5] : track.Code;
            var matches = wanted.Any(w => string.Equals(w, code, StringComparison.OrdinalIgnoreCase) || code.StartsWith(w + "-", StringComparison.OrdinalIgnoreCase));
            return new SubtitleChoice(track) { IsSelected = matches && (!track.IsAuto || IncludeAutoSubtitles) };
        });
        // Preferred languages first, then manual subtitles before automatic captions, alphabetically.
        foreach (var choice in choices.OrderByDescending(c => c.IsSelected).ThenBy(c => c.Track.IsAuto).ThenBy(c => c.Label, StringComparer.CurrentCultureIgnoreCase))
            SubtitleChoices.Add(choice);

        RaiseModeProperties();
    }

    private VideoOptions BuildVideoOptions()
    {
        string languages;
        bool includeAuto;
        if (IsSingleItem && SubtitleChoices.Count > 0)
        {
            var selected = SubtitleChoices.Where(c => c.IsSelected).ToList();
            languages = string.Join(',', selected.Select(c => c.Track.Code));
            includeAuto = selected.Any(c => c.Track.IsAuto);
        }
        else
        {
            languages = SubtitleLanguagesText ?? string.Empty;
            includeAuto = IncludeAutoSubtitles;
        }

        return new VideoOptions
        {
            Container = SelectedContainer.Value,
            MaxHeight = SelectedVideoQuality?.Value ?? 0,
            Codec = SelectedVideoCodec.Value,
            SubtitleMode = SelectedSubtitleMode.Value,
            SubtitleFormat = SelectedSubtitleFormat.Value,
            SubtitleLanguages = languages,
            IncludeAutoSubtitles = includeAuto,
            EmbedThumbnail = EmbedThumbnail,
            EmbedChapters = EmbedChapters,
        };
    }

    /// <param name="thumbnail">Artwork for the Downloads row when the source gave none (playlist rows guess the YouTube thumbnail).</param>
    private DownloadRequest CreateRequest(MediaInfo info, string? title, string? artist, string? sequenceKey = null, string? thumbnail = null) => new()
    {
        SequenceKey = sequenceKey,
        Url = info.Url,
        Kind = IsVideoMode ? MediaKind.Video : MediaKind.Audio,
        Video = IsVideoMode ? BuildVideoOptions() : null,
        FilenameTemplate = FilenameTemplate,
        OutputDirectory = SaveToFolder.Trim(),
        Title = title,
        Artist = artist,
        ThumbnailUrl = info.ThumbnailUrl ?? thumbnail,
        DurationSeconds = info.DurationSeconds,
        FormatId = IsVideoMode || info.IsPlaylist ? null : SelectedSourceFormat?.Format?.FormatId,
        Format = SelectedFormat.Value,
        Quality = SelectedQuality.Value,
    };

    public bool HasUrl => !string.IsNullOrWhiteSpace(Url);
    public bool IsSpotifyUrl => DetectedSource == SourcePlatform.Spotify;

    /// <summary>"track", "album", "playlist", "artist"… for a Spotify link in the box, otherwise null.</summary>
    private string? SpotifyLinkKind => IsSpotifyUrl && SpotifyService.TryParseReference(Url, out var kind, out _) ? kind : null;

    /// <summary>A Spotify link with several songs (not a single song), where numbering files makes sense.</summary>
    public bool IsSpotifySongList => IsSpotifyUrl && SpotifyLinkKind != "track";

    /// <summary>Playlists download one item at a time, top first (shared with Download all and Download a list).</summary>
    public bool DownloadInOrder
    {
        get => _settings.Current.DownloadPlaylistsInOrder;
        set
        {
            if (value == DownloadInOrder) return;
            _ = _settings.UpdateAsync(s => s.DownloadPlaylistsInOrder = value);
            OnPropertyChanged();
        }
    }

    /// <summary>Spotify playlists: name files "01 - Artist - Title" in playlist order (shared with Download all).</summary>
    public bool NumberPlaylistFiles
    {
        get => _numberPlaylistFiles ??= _settings.Current.NumberPlaylistDownloads;
        set
        {
            if (value == NumberPlaylistFiles) return;
            _numberPlaylistFiles = value;
            _ = _settings.UpdateAsync(s => s.NumberPlaylistDownloads = value);
            OnPropertyChanged();
        }
    }

    private bool? _numberPlaylistFiles;
    public string AnalyzeButtonText => IsSpotifyUrl
        ? SpotifyLinkKind switch
        {
            "track" => "Download song",
            "album" => "Download album",
            "artist" => "Download top songs",
            "playlist" => "Download playlist",
            _ => "Download from Spotify",
        }
        : IsSearchQuery ? "Search" : "Analyze";
    /// <summary>Empty for search text and unparsable input, so the page doesn't claim an "Unknown link detected".</summary>
    public string SourceName => HasUrl && !IsSearchQuery && DetectedSource != SourcePlatform.Unknown ? SourceDetector.GetDisplayName(DetectedSource) : string.Empty;
    public string SourceGlyph => Glyphs.ForSource(DetectedSource);

    public bool HasAnalysis => Analysis is not null;
    public bool IsPlaylist => Analysis?.IsPlaylist == true;
    public bool IsSingleItem => Analysis is { IsPlaylist: false };
    /// <summary>The playlist's name; one built from its videos when the site gives only an id (VK).</summary>
    public string AnalysisTitle => Analysis switch
    {
        null => string.Empty,
        { IsPlaylist: true } p when PlaylistEntryDetails.LooksLikeId(p.Title, p.Url) =>
            PlaylistEntryDetails.SuggestPlaylistTitle(PlaylistItems.Select(i => i.Info)) ?? $"{SourceDetector.GetDisplayName(p.Source)} playlist",
        var a => a.Title,
    };

    public string AnalysisSubtitle => Analysis?.DisplayArtist
                                      ?? (Analysis is { IsPlaylist: true } ? PlaylistItems.Select(i => i.Info.DisplayArtist).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)) : null)
                                      ?? string.Empty;
    public string? AnalysisThumbnail => Analysis?.ThumbnailUrl ?? PlaylistItems.FirstOrDefault(p => p.Info.ThumbnailUrl is not null)?.Info.ThumbnailUrl;
    public string AnalysisDuration => Analysis?.DurationSeconds is > 0 ? Format.Duration(Analysis.DurationSeconds) : string.Empty;
    public string AnalysisPlatform => Analysis is null ? string.Empty : SourceDetector.GetDisplayName(Analysis.Source);
    public string AnalysisPlatformGlyph => Glyphs.ForSource(Analysis?.Source ?? SourcePlatform.Unknown);
    /// <summary>Counted from the rows, whose durations fill in as their details load in the background.</summary>
    public string PlaylistSummaryText => Analysis is { IsPlaylist: true }
        ? $"{Format.Count(PlaylistItems.Count, "item")}" + (PlaylistItems.Sum(p => p.Info.DurationSeconds ?? 0) is > 0 and var total ? $" · {Format.LongDuration(total)}" : string.Empty)
        : string.Empty;

    public bool IsQualityEnabled => SelectedFormat.Value is not (AudioFormat.Flac or AudioFormat.Wav or AudioFormat.Original);

    public string QualityHint => IsVideoMode ? Format.VideoSummary(BuildVideoOptions()) : SelectedFormat.Value switch
    {
        AudioFormat.Original => "The source audio is kept as-is (no re-encoding).",
        AudioFormat.Flac or AudioFormat.Wav => "Lossless output. Note: converting a lossy source to FLAC/WAV does not add quality.",
        _ => Options.QualityLabel(SelectedQuality.Value, SelectedFormat.Value),
    };

    partial void OnUrlChanged(string value)
    {
        DetectedSource = SourceDetector.Detect(value);
        AnalysisError = string.Empty;
        // A card for another link would download the old link with the new one in the box.
        if (Analysis is not null && !string.Equals(value.Trim(), _analyzedUrl, StringComparison.Ordinal)) ResetAnalysisState();
    }

    /// <summary>
    /// Drops everything a previous analysis, search or Spotify run left behind (and stops it), so a new run or
    /// Clear never shows or downloads stale rows, formats or qualities. The link box is left alone.
    /// </summary>
    private void ResetAnalysisState()
    {
        _analyzeCts?.Cancel();
        _analyzeCts = null;
        CancelEntryDetails();
        ClearSearch();
        _analyzedUrl = null;
        Analysis = null;
        AnalysisError = string.Empty;
        PlaylistItems.Clear();
        PreviousDownload = null;
        SourceFormats.Clear();
        SelectedSourceFormat = null;
        SubtitleChoices.Clear();
        SelectedPlaylistCount = 0;

        // The last video's own heights go away; keep the user's choice as close as the standard list allows.
        var height = SelectedVideoQuality?.Value ?? _settings.Current.DefaultVideoMaxHeight;
        VideoQualityOptions.Clear();
        foreach (var q in Options.StandardVideoQualities) VideoQualityOptions.Add(q);
        SelectedVideoQuality = Options.PickHeight(VideoQualityOptions, height);

        IsAnalyzing = false;
        RaiseModeProperties();
        OnPropertyChanged(nameof(PlaylistSummaryText));
    }

    public async Task OnNavigatedToAsync(object? parameter)
    {
        await LoadRecentPlaylistsAsync();
        // Opened with a link (clipboard offer, sonic:// link, YouTube page…): analyze it right away.
        if (parameter is string url && !string.IsNullOrWhiteSpace(url))
        {
            Url = url;
            if (AnalyzeCommand.CanExecute(null)) await AnalyzeCommand.ExecuteAsync(null);
        }
    }

    public void OnNavigatedFrom() { }

    private async Task LoadRecentPlaylistsAsync()
    {
        try
        {
            var playlists = await _playlists.GetPlaylistsAsync();
            RecentPlaylists.Clear();
            foreach (var p in playlists.Where(p => p.SourceType == PlaylistSource.Spotify).OrderByDescending(p => p.CreatedAt).Take(4))
                RecentPlaylists.Add(p);
            HasRecentPlaylists = RecentPlaylists.Count > 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Loading recent playlists failed");
        }
    }

    [RelayCommand]
    private async Task PasteAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text))
            {
                _notifications.ShowInfo("Nothing to paste", "The clipboard doesn't contain a link.");
                return;
            }

            var text = (await content.GetTextAsync()).Trim();
            Url = text;
            // Through the command, so a paste during a running analysis doesn't start a second one.
            if (SourceDetector.TryNormalizeUrl(text, out _) && AnalyzeCommand.CanExecute(null)) await AnalyzeCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Clipboard read failed");
            _notifications.ShowWarning("Couldn't read the clipboard", ex.Message);
        }
    }

    private bool CanAnalyze() => HasUrl && !IsAnalyzing;

    [RelayCommand(CanExecute = nameof(CanAnalyze))]
    private async Task AnalyzeAsync()
    {
        if (IsSearchQuery)
        {
            await SearchAsync();
            return;
        }

        if (!SourceDetector.TryNormalizeUrl(Url, out var uri))
        {
            ResetAnalysisState();
            ShowError(AnalyzeErrorTitle, "That doesn't look like a valid link. Paste a full address such as https://www.youtube.com/watch?v=…");
            return;
        }

        if (IsSpotifyUrl)
        {
            await DownloadSpotifyAsync(uri.AbsoluteUri);
            return;
        }

        if (SourceDetector.IsProtectedStreamingService(uri.AbsoluteUri))
        {
            ResetAnalysisState();
            ShowError(AnalyzeErrorTitle, "This is a DRM-protected streaming service, so its audio can't be downloaded. Use the service's official offline mode instead.");
            return;
        }

        ResetAnalysisState();
        // Each run owns its token source; a cancelled older run must not touch the state of the newer one.
        var cts = new CancellationTokenSource();
        _analyzeCts = cts;
        var token = cts.Token;
        _analyzedUrl = Url.Trim();
        IsAnalyzing = true;
        try
        {
            var info = await Task.Run(() => _ytDlp.AnalyzeAsync(uri.AbsoluteUri, token), token);
            if (token.IsCancellationRequested) return;
            if (info.IsLive)
            {
                ShowError(AnalyzeErrorTitle, "Live streams can't be downloaded while they're live.");
                return;
            }

            SourceFormats.Add(new FormatChoice(null));
            foreach (var f in info.AudioFormats) SourceFormats.Add(new FormatChoice(f));
            SelectedSourceFormat = SourceFormats[0];

            var index = 1;
            foreach (var entry in info.Entries)
            {
                var choice = new PlaylistItemChoice(entry, index++);
                choice.PropertyChanged += OnPlaylistItemPropertyChanged;
                PlaylistItems.Add(choice);
            }

            SelectedPlaylistCount = PlaylistItems.Count;
            BuildVideoChoices(info);
            Analysis = info;
            LoadEntryDetails();
            await CheckPreviousDownloadAsync(info);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Stopping yt-dlp can surface as an ordinary failure; the user (or a newer run) asked for it.
        }
        catch (DependencyMissingException ex)
        {
            ShowError(AnalyzeErrorTitle, DescribeToolError(ex, "Analyze"));
        }
        catch (YtDlpException ex)
        {
            ShowError(AnalyzeErrorTitle, DescribeToolError(ex, "Analyze"));
            App.GetService<IZapretAdvisor>().MaybeSuggest(ex.Message, uri.AbsoluteUri);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Analyze failed");
            ShowError(AnalyzeErrorTitle, "Something went wrong while analyzing the link: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(cts, _analyzeCts)) IsAnalyzing = false;
        }
    }

    [RelayCommand]
    private void CancelAnalyze()
    {
        _analyzeCts?.Cancel();
        _analyzeCts = null;
        IsAnalyzing = false;
        AnalyzingText = AnalyzingLinkText;
    }

    /// <summary>Esc on the page: stop a running analysis or search, otherwise clear what's shown. False when there was nothing to do.</summary>
    public bool HandleEscape()
    {
        if (IsAnalyzing)
        {
            CancelAnalyze();
            return true;
        }

        if (IsSearching)
        {
            ClearSearch();
            return true;
        }

        if (HasAnalysis || HasSearchResults || AnalysisError.Length > 0)
        {
            ClearAnalysis();
            return true;
        }

        return false;
    }

    /// <summary>A link pasted into the box is analyzed right away (a Spotify link starts downloading), unless something is already running.</summary>
    public void OnUrlPasted()
    {
        if (!AnalyzeCommand.CanExecute(null) || IsSearchQuery) return;
        var text = Url.Trim();
        var isWebLink = Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.Host.Contains('.');
        if (IsSpotifyUrl || isWebLink) AnalyzeCommand.Execute(null);
    }

    private const string SpotifyErrorTitle = "Couldn't download from Spotify";

    /// <summary>
    /// Spotify song, album, playlist or artist link: import it as a playlist (an artist gives their top songs), link songs that are already on disk and queue the rest
    /// from YouTube with the current audio options — no dialogs.
    /// </summary>
    private async Task DownloadSpotifyAsync(string url)
    {
        if (!_spotify.IsConfigured)
        {
            // The import dialog explains how to add the Spotify Client ID and Secret.
            var id = await _dialogs.ImportSpotifyAsync(url);
            if (id is { } playlistId) _navigation.NavigateTo(PageKey.PlaylistDetail, playlistId);
            return;
        }

        // Spotify songs are always audio; in Video mode the audio defaults from Settings are used.
        var folder = IsVideoMode ? _settings.Current.DownloadDirectory : SaveToFolder.Trim();
        var template = IsVideoMode ? _settings.Current.FilenameTemplate : FilenameTemplate;
        if (FileNameHelper.ValidateTemplate(template, MediaKind.Audio) is { } templateError)
        {
            await _dialogs.ShowErrorAsync("Check the file name", templateError);
            return;
        }

        if (FileNameHelper.ValidateDirectory(folder) is { } folderError)
        {
            await _dialogs.ShowErrorAsync("Check the folder", folderError);
            return;
        }

        var options = new PlaylistDownloadOptions(
            folder,
            IsVideoMode ? _settings.Current.DefaultFormat : SelectedFormat.Value,
            IsVideoMode ? _settings.Current.DefaultQuality : SelectedQuality.Value,
            template,
            NumberPlaylistFiles,
            DownloadInOrder);

        ResetAnalysisState();
        var cts = new CancellationTokenSource();
        _analyzeCts = cts;
        var token = cts.Token;
        IsAnalyzing = true;
        AnalyzingText = "Loading from Spotify…";
        try
        {
            var progress = new Progress<string>(s =>
            {
                if (!token.IsCancellationRequested) AnalyzingText = s;
            });
            var r = await Task.Run(() => _spotifyDownloads.DownloadAsync(url, options, progress, token), token);
            if (token.IsCancellationRequested) return;
            Url = string.Empty;

            var have = r.AlreadyDownloaded + r.Linked;
            var parts = new List<string>();
            if (r.Queued > 0) parts.Add($"{Format.Count(r.Queued, "song")} queued");
            if (have > 0) parts.Add($"{have} already downloaded");
            if (r.AlreadyQueued > 0) parts.Add($"{r.AlreadyQueued} already in the queue");
            if (r.NotFound.Count > 0)
            {
                var names = string.Join(", ", r.NotFound.Take(3).Select(e => $"{e.Artist} – {e.Title}"));
                parts.Add($"{r.NotFound.Count} not found on YouTube ({names}{(r.NotFound.Count > 3 ? ", …" : string.Empty)}). Open the playlist and use Find source on those");
            }

            if (r.Failed.Count > 0)
                parts.Add($"{r.Failed.Count} couldn't be searched (check your connection or zapret) — paste the link again to retry them");
            if (r.Unavailable > 0)
                parts.Add($"{r.Unavailable} unavailable on Spotify skipped (local files, episodes or removed songs)");
            if (r.Missing > 0)
                parts.Add($"Spotify returned {r.Missing} fewer songs than the playlist has — paste the link again to load the rest");

            var title = $"\"{r.Playlist.Name}\"";
            if (r.Queued == 0 && r.NotFound.Count == 0 && r.Failed.Count == 0 && r.Missing == 0)
                _notifications.ShowInfo(title, $"Nothing new to download: {string.Join(" · ", parts)}.");
            else if (r.Queued == 0)
                _notifications.ShowWarning(title, string.Join(" · ", parts) + ".");
            else
                _notifications.ShowSuccess(title, string.Join(" · ", parts) + ".");
        }
        catch (Exception ex) when (ex is OperationCanceledException || token.IsCancellationRequested)
        {
            _notifications.ShowInfo("Stopped", "Songs found so far stay in the download queue.");
        }
        catch (SpotifyException ex)
        {
            ShowError(SpotifyErrorTitle, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Spotify download failed");
            ShowError(SpotifyErrorTitle, "Something went wrong while downloading from Spotify: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(cts, _analyzeCts))
            {
                IsAnalyzing = false;
                AnalyzingText = AnalyzingLinkText;
            }
        }
    }

    /// <summary>Concurrent full reads of playlist entries; low enough not to look like a flood to the site.</summary>
    private const int DetailsParallelism = 3;

    private void CancelEntryDetails()
    {
        _detailsCts?.Cancel();
        _detailsCts = null;
    }

    /// <summary>
    /// Fills in what the quick playlist read left out (VK gives only ids; YouTube gives no upload date) by reading
    /// each entry in full in the background, top of the list first. Downloads don't wait for it.
    /// </summary>
    private void LoadEntryDetails()
    {
        CancelEntryDetails();
        var pending = PlaylistItems.Where((p, i) => PlaylistEntryDetails.ShouldLoad(p.Info, i)).ToList();
        if (pending.Count == 0) return;

        _detailsCts = new CancellationTokenSource();
        var token = _detailsCts.Token;
        foreach (var p in pending) p.IsLoadingDetails = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(pending, new ParallelOptions { MaxDegreeOfParallelism = DetailsParallelism, CancellationToken = token }, async (item, ct) =>
                {
                    MediaInfo? full = null;
                    try
                    {
                        full = await _ytDlp.AnalyzeAsync(item.Info.Url, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogDebug(ex, "Couldn't load details of {Url}", item.Info.Url);
                    }

                    _dispatcher.Post(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        if (full is { IsPlaylist: false })
                        {
                            item.Info = full;
                            if (ReferenceEquals(item, PlaylistItems.FirstOrDefault())) UpdatePreview();
                            ScheduleHeaderRefresh();
                        }

                        item.IsLoadingDetails = false;
                    });
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    /// <summary>
    /// Re-reads the card header (title, artist, artwork, item count and total length) at most every ~300 ms while
    /// rows fill in, instead of once per row: the title is rebuilt from all rows, which is costly on long playlists.
    /// </summary>
    private void ScheduleHeaderRefresh()
    {
        if (_headerRefreshPending) return;
        _headerRefreshPending = true;
        _ = Task.Delay(300).ContinueWith(_ => _dispatcher.Post(() =>
        {
            _headerRefreshPending = false;
            if (Analysis is null) return;
            OnPropertyChanged(nameof(AnalysisTitle));
            OnPropertyChanged(nameof(AnalysisSubtitle));
            OnPropertyChanged(nameof(AnalysisThumbnail));
            OnPropertyChanged(nameof(PlaylistSummaryText));
        }), TaskScheduler.Default);
    }

    /// <summary>Stops a running analysis or search and empties the card and the link box.</summary>
    [RelayCommand]
    private void ClearAnalysis()
    {
        ResetAnalysisState();
        AnalysisErrorTitle = AnalyzeErrorTitle;
        Url = string.Empty;
        FocusUrlRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (Analysis is not { } info) return;
        if (FilenameError.Length > 0)
        {
            await _dialogs.ShowErrorAsync("Check the file name", FilenameError);
            return;
        }

        if (FolderError is { } folderError)
        {
            await _dialogs.ShowErrorAsync("Check the folder", folderError);
            return;
        }

        try
        {
            await _queue.EnqueueAsync(CreateRequest(info, IsVideoMode ? info.Title : info.Track ?? info.Title, info.DisplayArtist));
            _notifications.ShowSuccess("Added to downloads", info.Title);
            ClearAnalysis();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await _dialogs.ShowErrorAsync("Couldn't add the download", ex.Message);
        }
    }

    [RelayCommand]
    private async Task DownloadSelectedAsync()
    {
        var selected = PlaylistItems.Where(p => p.IsSelected).ToList();
        if (selected.Count == 0) return;
        if (FilenameError.Length > 0)
        {
            await _dialogs.ShowErrorAsync("Check the file name", FilenameError);
            return;
        }

        if (FolderError is { } folderError)
        {
            await _dialogs.ShowErrorAsync("Check the folder", folderError);
            return;
        }

        var added = 0;
        var sequenceKey = DownloadInOrder ? DownloadSequence.NewKey("playlist") : null;
        foreach (var item in selected)
        {
            try
            {
                await _queue.EnqueueAsync(CreateRequest(item.Info, item.Info.Title, item.Info.DisplayArtist, sequenceKey, item.Thumbnail));
                added++;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Skipping playlist entry {Url}", item.Info.Url);
            }
        }

        if (added == 0)
        {
            // Keep the card so the user can fix the options and try again.
            _notifications.ShowWarning("Nothing was added", $"None of the {Format.Count(selected.Count, "selected item")} could be queued. Check the folder and file name, then try again.");
            return;
        }

        _notifications.ShowSuccess("Added to downloads", $"{Format.Count(added, "item")} queued from \"{AnalysisTitle}\".");
        ClearAnalysis();
    }

    [RelayCommand]
    private void SelectAll(bool select)
    {
        _bulkSelecting = true;
        try
        {
            foreach (var p in PlaylistItems) p.IsSelected = select;
        }
        finally
        {
            _bulkSelecting = false;
        }

        SelectedPlaylistCount = select ? PlaylistItems.Count : 0;
    }

    [RelayCommand]
    private void OpenMusicFolder()
    {
        var dir = _settings.Current.DownloadDirectory;
        Directory.CreateDirectory(dir);
        _launcher.OpenFolder(dir);
    }

    [RelayCommand]
    private async Task ImportSpotifyAsync()
    {
        var id = await _dialogs.ImportSpotifyAsync(null);
        if (id is { } playlistId) _navigation.NavigateTo(PageKey.PlaylistDetail, playlistId);
    }

    [RelayCommand]
    private void Navigate(string page)
    {
        if (Enum.TryParse<PageKey>(page, out var key)) _navigation.NavigateTo(key);
    }

    [RelayCommand]
    private void OpenPlaylist(PlaylistSummary playlist) => _navigation.NavigateTo(PageKey.PlaylistDetail, playlist.Id);
}
