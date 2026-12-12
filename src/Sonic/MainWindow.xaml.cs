using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sonic.Core.Abstractions;
using Sonic.Core.Models;
using Sonic.Services;
using Sonic.ViewModels;

namespace Sonic;

public sealed partial class MainWindow : Window
{
    private readonly INavigationService _navigation;
    private readonly IDownloadQueueService _queue;
    private readonly ISettingsService _settings;
    private readonly IDialogService _dialogs;
    private readonly ILogger<MainWindow> _logger;
    private bool _syncingSelection;
    private bool _closeConfirmed;
    private bool _closing;
    private bool _trayHintShown;

    public MainWindow()
    {
        ViewModel = App.GetService<ShellViewModel>();
        _navigation = App.GetService<INavigationService>();
        _queue = App.GetService<IDownloadQueueService>();
        _settings = App.GetService<ISettingsService>();
        _dialogs = App.GetService<IDialogService>();
        _logger = App.GetService<ILogger<MainWindow>>();
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Sonic.ico"));
        ConfigureSize();

        _navigation.Initialize(ContentFrame);
        _navigation.Navigated += OnNavigated;
        AppWindow.Closing += OnClosing;
    }

    public ShellViewModel ViewModel { get; }

    public PlayerViewModel Player { get; } = App.GetService<PlayerViewModel>();

    public void NavigateToStartPage(StartupPage page) => _navigation.NavigateTo(page switch
    {
        StartupPage.Downloads => PageKey.Downloads,
        _ => PageKey.Home,
    });

    private void ConfigureSize()
    {
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        if (scale <= 0) scale = 1;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(720 * scale);
            presenter.PreferredMinimumHeight = (int)(520 * scale);
        }

        var saved = LoadPlacement();
        if (saved is { Width: > 0, Height: > 0 })
        {
            // Restore the last size and position, kept inside the monitor it was on (or the nearest one now).
            var rect = new Windows.Graphics.RectInt32(saved.X, saved.Y, saved.Width, saved.Height);
            var work = DisplayArea.GetFromRect(rect, DisplayAreaFallback.Nearest).WorkArea;
            var w = Math.Clamp(saved.Width, Math.Min((int)(720 * scale), work.Width), work.Width);
            var h = Math.Clamp(saved.Height, Math.Min((int)(520 * scale), work.Height), work.Height);
            var x = Math.Clamp(saved.X, work.X, work.X + work.Width - w);
            var y = Math.Clamp(saved.Y, work.Y, work.Y + work.Height - h);
            _normalBounds = new Windows.Graphics.RectInt32(x, y, w, h);
            AppWindow.MoveAndResize(_normalBounds.Value);
            _restoreMaximized = saved.Maximized;
        }
        else
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            var width = Math.Min((int)(1320 * scale), (int)(area.Width * 0.9));
            var height = Math.Min((int)(860 * scale), (int)(area.Height * 0.9));
            _normalBounds = new Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);
            AppWindow.MoveAndResize(_normalBounds.Value);
        }

        AppWindow.Changed += OnAppWindowChanged;
        Activated += OnFirstActivated;
    }

    // ---------------- Window placement (kept in window.json in the app data folder) ----------------

    private sealed record WindowPlacement(int X, int Y, int Width, int Height, bool Maximized);

    private Windows.Graphics.RectInt32? _normalBounds;
    private bool _restoreMaximized;

    private static string PlacementPath => Path.Combine(App.GetService<IAppPaths>().DataDirectory, "window.json");

    private void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        Activated -= OnFirstActivated;
        if (_restoreMaximized && AppWindow.Presenter is OverlappedPresenter p) p.Maximize();
    }

    /// <summary>Remembers the restored (not maximized/minimized) bounds, so a maximized window reopens at its normal size.</summary>
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPositionChange && !args.DidSizeChange) return;
        if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored } && sender.IsVisible)
            _normalBounds = new Windows.Graphics.RectInt32(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height);
    }

    private WindowPlacement? LoadPlacement()
    {
        try
        {
            var path = PlacementPath;
            return File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Couldn't read the saved window placement");
            return null;
        }
    }

    private void SavePlacement()
    {
        try
        {
            if (_normalBounds is not { } b) return;
            var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
            var placement = new WindowPlacement(b.X, b.Y, b.Width, b.Height, maximized);
            var path = PlacementPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(placement));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Couldn't save the window placement");
        }
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingSelection) return;
        if (args.IsSettingsSelected)
        {
            _navigation.NavigateTo(PageKey.Settings);
            return;
        }

        if (args.SelectedItemContainer?.Tag is string tag && Enum.TryParse<PageKey>(tag, out var key))
            _navigation.NavigateTo(key);
    }

    private void OnNavigated(object? sender, PageKey page)
    {
        AppTitleBar.IsBackButtonEnabled = _navigation.CanGoBack;
        var tag = page == PageKey.PlaylistDetail ? nameof(PageKey.Playlists) : page.ToString();
        _syncingSelection = true;
        try
        {
            NavView.SelectedItem = page == PageKey.Settings
                ? NavView.SettingsItem
                : NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string)i.Tag == tag);
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void OnBackRequested(TitleBar sender, object args) => _navigation.GoBack();

    private void OnPaneToggleRequested(TitleBar sender, object args) => NavView.IsPaneOpen = !NavView.IsPaneOpen;

    private void OnNotificationClosed(InfoBar sender, object args)
    {
        if (sender.DataContext is InAppNotification n) ViewModel.DismissNotificationCommand.Execute(n);
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed) return;
        args.Cancel = true;
        SavePlacement();

        // "Close to tray": keep running (downloads continue) unless Exit was chosen in the tray menu.
        var windows = App.GetService<IWindowService>();
        if (_settings.Current.MinimizeToTray && !windows.ExitRequested)
        {
            // Without a tray icon a hidden window could never be brought back: minimize instead.
            if (!App.GetService<ITrayService>().IsIconVisible)
            {
                if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Minimize();
                return;
            }

            AppWindow.Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                App.GetService<IToastService>().ShowAlways("Sonic is still running", "Downloads continue in the background. Use the tray icon to open Sonic or exit.");
            }

            return;
        }

        if (_closing) return;
        _closing = true;
        try
        {
            var running = _queue.Items.Count(i => i.Status.IsActive());
            if (running > 0 && _settings.Current.ConfirmExitWithActiveDownloads)
            {
                var quit = await _dialogs.ConfirmAsync(
                    "Downloads in progress",
                    $"{(running == 1 ? "1 download is" : $"{running} downloads are")} still running. If you quit now, they'll resume from where they stopped the next time you open Sonic.",
                    "Quit",
                    closeText: "Keep downloading");
                if (!quit) return;
            }

            await App.ShutdownAsync();
            _closeConfirmed = true;
            Close();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during shutdown");
            _closeConfirmed = true;
            Close();
        }
        finally
        {
            _closing = false;
        }
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);
}
