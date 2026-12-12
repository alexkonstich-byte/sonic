using System.Net.NetworkInformation;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using Sonic.Core.Abstractions;
using Sonic.Core.Helpers;
using Sonic.Core.Models;
using Sonic.Core.Services;

namespace Sonic.Services;

/// <summary>Suggests (or auto-starts) zapret when YouTube fails in a way that looks like provider blocking.</summary>
public interface IZapretAdvisor
{
    /// <summary>
    /// Returns true when a failure was already covered by a recent "Start zapret" suggestion (so the caller can skip
    /// its own error). Otherwise checks in the background whether zapret is installed but stopped and offers it.
    /// </summary>
    bool MaybeSuggest(string? error, string? url);

    Task AutoStartAsync();

    Task StartWithSavedStrategyAsync();

    /// <summary>
    /// Checks YouTube; only if it's blocked while the internet works, downloads zapret (when missing) and offers to
    /// start it — or starts it when "Start with Sonic" is on.
    /// </summary>
    Task EnsureIfBlockedAsync();
}

public sealed class ZapretAdvisor : IZapretAdvisor
{
    private static readonly TimeSpan SuggestionInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan NetworkSettleDelay = TimeSpan.FromSeconds(3);

    private readonly IZapretService _zapret;
    private readonly ISettingsService _settings;
    private readonly IInAppNotificationService _notifications;
    private readonly IToastService _toasts;
    private readonly IWindowService _windows;
    private readonly INavigationService _navigation;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger<ZapretAdvisor> _logger;
    private readonly Timer _networkTimer;
    private readonly Lock _logLock = new();

    private DateTime _lastSuggestion = DateTime.MinValue;
    private int _ensuring;
    private int _suggesting;
    private int _checkingNetwork;
    // Set once "Start with Sonic" has tried (and maybe been declined at the UAC prompt) this session.
    private volatile bool _autoStartAttempted;
    private string? _loggedVpn;
    private string? _warnedVpn;

    public ZapretAdvisor(
        IZapretService zapret,
        ISettingsService settings,
        IInAppNotificationService notifications,
        IToastService toasts,
        IWindowService windows,
        INavigationService navigation,
        IUiDispatcher dispatcher,
        ILogger<ZapretAdvisor> logger)
    {
        _zapret = zapret;
        _settings = settings;
        _notifications = notifications;
        _toasts = toasts;
        _windows = windows;
        _navigation = navigation;
        _dispatcher = dispatcher;
        _logger = logger;
        // A VPN that connects while zapret runs breaks the connection: notice it and offer to stop zapret.
        _networkTimer = new Timer(_ => _ = CheckVpnAgainstZapretAsync(), null, Timeout.Infinite, Timeout.Infinite);
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) =>
        // Adapters come up in several steps; wait until things settle.
        _networkTimer.Change(NetworkSettleDelay, Timeout.InfiniteTimeSpan);

    private async Task CheckVpnAgainstZapretAsync()
    {
        if (Interlocked.Exchange(ref _checkingNetwork, 1) == 1) return;
        try
        {
            var adapter = VpnDetector.FindActiveAdapter();
            if (adapter is null)
            {
                _warnedVpn = null;
                return;
            }

            if (adapter == _warnedVpn || !_zapret.GetStatus().Running) return;
            _warnedVpn = adapter;
            _logger.LogWarning("A VPN connected ({Adapter}) while zapret is running", adapter);
            await _dispatcher.RunAsync(() =>
            {
                // Stopping needs administrator approval, so it's only offered, never done automatically.
                _notifications.Show(new InAppNotification
                {
                    Title = "VPN connected while zapret is running",
                    Message = $"{adapter} is on. zapret isn't needed with a VPN and can break the connection.",
                    Severity = InfoBarSeverity.Warning,
                    ActionText = "Stop zapret",
                    ActionCommand = new AsyncRelayCommand(StopZapretAsync),
                }, TimeSpan.FromSeconds(30));
                if (!_windows.IsForeground) _toasts.ShowAlways("VPN connected while zapret is running", "Open Sonic to stop zapret.");
                return Task.CompletedTask;
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Checking the VPN after a network change failed");
        }
        finally
        {
            Interlocked.Exchange(ref _checkingNetwork, 0);
        }
    }

    private async Task StopZapretAsync()
    {
        try
        {
            await _zapret.StopAsync();
            _notifications.ShowSuccess("zapret stopped", "Your VPN handles the connection now.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Stopping zapret failed");
            _notifications.ShowError("zapret", ex.Message);
        }
    }

    public async Task EnsureIfBlockedAsync()
    {
        if (Interlocked.Exchange(ref _ensuring, 1) == 1) return;
        try
        {
            var status = await Task.Run(() => _zapret.GetStatus());
            if (status.Running) return;
            // "Start with Sonic" already tried this session (declined or failed): don't ask for administrator approval again.
            if (status.Installed && _autoStartAttempted) return;
            if (await VpnIsOnAsync()) return;
            if (!status.Installed && !_settings.Current.ZapretAutoInstall) return;
            if (status.Installed && !_settings.Current.ZapretAutoStart && !_settings.Current.ZapretSuggest) return;

            var reach = await Task.Run(() => _zapret.CheckYouTubeAsync());
            _logger.LogInformation("YouTube reachability: {Details}", reach.Details);
            if (!reach.LooksBlocked) return; // YouTube works (or the whole internet is down): nothing to do.

            if (!status.Installed)
            {
                _notifications.Show(new InAppNotification
                {
                    Title = "YouTube seems to be blocked",
                    Message = "The internet works but YouTube doesn't. Downloading zapret from its official GitHub page…",
                    Severity = InfoBarSeverity.Warning,
                }, TimeSpan.FromSeconds(10));
                await Task.Run(() => _zapret.InstallAsync(null));
            }

            if (_settings.Current.ZapretAutoStart && !_autoStartAttempted)
            {
                _autoStartAttempted = true;
                await StartCoreAsync(automatic: true);
                return;
            }

            // Suggestions are off: zapret was installed quietly, the user can start it from Settings.
            if (!_settings.Current.ZapretSuggest) return;

            _lastSuggestion = DateTime.UtcNow;
            _notifications.Show(new InAppNotification
            {
                Title = "zapret is ready",
                Message = "YouTube looks blocked by your provider. Start zapret to get around it (Windows will ask for administrator approval).",
                Severity = InfoBarSeverity.Warning,
                ActionText = "Start zapret",
                ActionCommand = new AsyncRelayCommand(StartWithSavedStrategyAsync),
            }, TimeSpan.FromSeconds(30));
            if (!_windows.IsForeground) _toasts.ShowAlways("YouTube seems to be blocked", "Open Sonic to start zapret.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "zapret setup failed");
            _notifications.ShowError("zapret", ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _ensuring, 0);
        }
    }

    public bool MaybeSuggest(string? error, string? url)
    {
        if (!_settings.Current.ZapretSuggest || !_zapret.LooksLikeBlocking(error)) return false;
        var source = SourceDetector.Detect(url);
        if (url is not null && source is not (SourcePlatform.YouTube or SourcePlatform.YouTubeMusic)) return false;
        // Cheap throttle first: a suggestion was shown moments ago, don't nag (or scan folders) after every failed item.
        if (DateTime.UtcNow - _lastSuggestion < SuggestionInterval) return true;
        // The status (folder scans, process list) and the VPN scan are too slow for the UI thread: check in the
        // background and offer zapret afterwards. This failure is reported normally meanwhile.
        if (Interlocked.Exchange(ref _suggesting, 1) == 0) _ = SuggestAsync();
        return false;
    }

    private async Task SuggestAsync()
    {
        try
        {
            var status = await Task.Run(() => _zapret.GetStatus());
            if (status.Running || await VpnIsOnAsync()) return;
            if (!status.Installed)
            {
                // Not installed yet: check whether YouTube is really blocked and fetch zapret only then.
                if (_settings.Current.ZapretAutoInstall) _ = EnsureIfBlockedAsync();
                return;
            }

            if (DateTime.UtcNow - _lastSuggestion < SuggestionInterval) return;
            _lastSuggestion = DateTime.UtcNow;

            if (_windows.IsForeground)
            {
                _notifications.Show(new InAppNotification
                {
                    Title = "YouTube may be blocked",
                    Message = "Downloads from YouTube are failing with network errors. zapret is installed but not running.",
                    Severity = InfoBarSeverity.Warning,
                    ActionText = "Start zapret",
                    ActionCommand = new AsyncRelayCommand(StartWithSavedStrategyAsync),
                }, TimeSpan.FromSeconds(20));
            }
            else
            {
                _toasts.ShowAlways("YouTube may be blocked", "Open Sonic › Settings › Integrations › zapret to start it.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Checking whether to suggest zapret failed");
        }
        finally
        {
            Interlocked.Exchange(ref _suggesting, 0);
        }
    }

    public Task StartWithSavedStrategyAsync() => StartCoreAsync(automatic: false);

    private async Task StartCoreAsync(bool automatic)
    {
        try
        {
            // Automatic starts re-check right before the UAC prompt: a VPN may have connected since the last check.
            if (automatic && await VpnIsOnAsync()) return;
            var status = await Task.Run(() => _zapret.GetStatus());
            var strategy = status.Strategies.FirstOrDefault(s => s.Equals(_settings.Current.ZapretStrategy, StringComparison.OrdinalIgnoreCase))
                           ?? status.Strategies.FirstOrDefault();
            if (strategy is null)
            {
                _navigation.NavigateTo(PageKey.Settings, "zapret");
                return;
            }

            await _zapret.StartAsync(strategy);
            _notifications.ShowSuccess("zapret started", $"Strategy {strategy}. Retry the failed downloads; if it still fails, try another strategy in Settings.");
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
            _notifications.ShowError("zapret", ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Starting zapret failed");
            _notifications.ShowError("zapret", ex.Message);
        }
    }

    /// <summary>With a VPN on, the provider can't block anything and zapret would only break the VPN.</summary>
    private async Task<bool> VpnIsOnAsync()
    {
        var adapter = await Task.Run(() => VpnDetector.FindActiveAdapter());
        lock (_logLock)
        {
            // Log only when it changes, not on every failed download.
            if (adapter != _loggedVpn)
            {
                if (adapter is not null) _logger.LogInformation("A VPN is on ({Adapter}); zapret is not needed", adapter);
                else if (_loggedVpn is not null) _logger.LogInformation("The VPN ({Adapter}) is off", _loggedVpn);
                _loggedVpn = adapter;
            }
        }

        return adapter is not null;
    }

    public async Task AutoStartAsync()
    {
        if (!_settings.Current.ZapretAutoStart || _autoStartAttempted) return;
        var status = await Task.Run(() => _zapret.GetStatus());
        if (!status.Installed || status.Running) return;
        if (await VpnIsOnAsync()) return;
        _logger.LogInformation("Auto-starting zapret");
        _autoStartAttempted = true;
        await StartCoreAsync(automatic: true);
    }
}
