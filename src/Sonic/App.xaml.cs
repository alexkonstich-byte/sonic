using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sonic.Core;
using Sonic.Core.Abstractions;
using Sonic.Core.Data;
using Sonic.Core.Models;
using Sonic.Core.Services;
using Sonic.Services;
using Sonic.ViewModels;

namespace Sonic;

public partial class App : Application
{
    private static IHost? _host;
    private static MainWindow? _window;
    private static int _shutdownStarted;
    // Activations forwarded by a second instance (sonic:// links) before the queue is ready are kept here and
    // replayed once startup has finished.
    private static readonly Lock ActivationLock = new();
    private static readonly List<string?> PendingActivations = [];
    private static bool _servicesReady;
    // Finished downloads are announced together: one toast for "12 downloads complete", one banner for failures.
    private static readonly List<DownloadItem> CompletedBatch = [];
    private static readonly List<DownloadItem> FailedBatch = [];
    private static DispatcherQueueTimer? _finishedTimer;
    private readonly LoggingLevelSwitch _levelSwitch = new(LogEventLevel.Information);

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception (terminating: {Terminating})", e.IsTerminating);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };
    }

    public static IServiceProvider Services => _host?.Services ?? throw new InvalidOperationException("The application host is not running.");

    public static T GetService<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>True once shutdown has started (the app is about to exit).</summary>
    public static bool IsShuttingDown => Volatile.Read(ref _shutdownStarted) == 1;

    public static void BringToForeground()
    {
        if (_window is null) return;
        _window.DispatcherQueue.TryEnqueue(() => GetService<IWindowService>().BringToFront());
    }

    /// <summary>Called when another launch (e.g. a sonic:// link opened by the browser) is redirected here.</summary>
    public static void OnRedirectedActivation(Microsoft.Windows.AppLifecycle.AppActivationArguments e)
    {
        string? arguments = e.Data switch
        {
            Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch => launch.Arguments,
            Windows.ApplicationModel.Activation.IProtocolActivatedEventArgs protocol => protocol.Uri?.AbsoluteUri,
            _ => null,
        };
        lock (ActivationLock)
        {
            if (!_servicesReady)
            {
                PendingActivations.Add(arguments);
                return;
            }
        }

        DispatchActivation(arguments);
    }

    private static void DispatchActivation(string? arguments)
    {
        if (_host is null) return;
        if (arguments?.Contains("sonic:", StringComparison.OrdinalIgnoreCase) == true)
            GetService<IUiDispatcher>().Post(() => _ = HandleActivationAsync(arguments));
        else
            BringToForeground();
    }

    private static async Task HandleActivationAsync(string arguments)
    {
        try
        {
            await GetService<IActivationService>().HandleArgumentsAsync(arguments);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Handling a forwarded link failed");
        }
    }

    /// <summary>Startup is done: from now on activations are handled directly; the ones that came early are replayed.</summary>
    private static void ReplayPendingActivations()
    {
        List<string?> pending;
        lock (ActivationLock)
        {
            _servicesReady = true;
            pending = [.. PendingActivations];
            PendingActivations.Clear();
        }

        if (pending.Count > 0) Log.Information("Replaying {Count} link(s) received during startup", pending.Count);
        foreach (var arguments in pending) DispatchActivation(arguments);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var paths = new AppPaths();
            ConfigureLogging(paths);
            Log.Information("Sonic starting ({Version})", ShellViewModel.AppVersion);

            _host = BuildHost(paths);
            await _host.StartAsync();

            var settings = GetService<ISettingsService>();
            await settings.LoadAsync();
            _levelSwitch.MinimumLevel = settings.Current.VerboseLogging ? LogEventLevel.Debug : LogEventLevel.Information;
            var database = GetService<IDatabaseInitializer>();
            await database.InitializeAsync();

            // Create stores before the queue loads so they receive the initial items.
            _ = GetService<DownloadsStore>();
            _ = GetService<ToolsStore>();

            _window = new MainWindow();
            var windows = GetService<IWindowService>();
            windows.Attach(_window);
            GetService<IThemeService>().Apply(settings.Current.Theme);
            _window.NavigateToStartPage(settings.Current.StartupPage);
            _window.Activate();

            GetService<IToastService>().Initialize();
            HookDownloadNotifications();
            if (database.RecoveredBackupPath is { } backup)
            {
                GetService<IInAppNotificationService>().Show(new InAppNotification
                {
                    Title = "The library database was damaged",
                    Message = $"Sonic started with a new one; download history and playlists may be missing. The damaged file was kept as {Path.GetFileName(backup)} in the data folder.",
                    Severity = Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                });
            }

            StartDesktopIntegration(settings.Current);
            _ = StartBackgroundServicesAsync(settings.Current);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed");
            await Log.CloseAndFlushAsync();
            MessageBox(IntPtr.Zero, $"Sonic couldn't start.\n\n{ex.Message}\n\nDetails were written to the log file.", "Sonic", 0x10);
            Exit();
        }
    }

    private void ConfigureLogging(IAppPaths paths)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(_levelSwitch)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
            .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.Extensions.Http", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.File(
                Path.Combine(paths.LogsDirectory, "sonic-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                fileSizeLimitBytes: 20 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }

    private IHost BuildHost(IAppPaths paths)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory,
            DisableDefaults = true,
        });
        builder.Logging.ClearProviders();
        builder.Services.AddSerilog(dispose: false);

        var version = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        builder.Services.AddSonicCore($"Sonic/{version} (Windows)");
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(_levelSwitch);

        // UI services
        builder.Services.AddSingleton<IUiDispatcher>(new UiDispatcher(DispatcherQueue.GetForCurrentThread()));
        builder.Services.AddSingleton<IWindowService, WindowService>();
        builder.Services.AddSingleton<INavigationService, NavigationService>();
        builder.Services.AddSingleton<IDialogService, DialogService>();
        builder.Services.AddSingleton<IThemeService, ThemeService>();
        builder.Services.AddSingleton<IInAppNotificationService, InAppNotificationService>();
        builder.Services.AddSingleton<IToastService, ToastService>();
        builder.Services.AddSingleton<IStartupService, StartupService>();
        builder.Services.AddSingleton<IShellLauncher, ShellLauncher>();
        builder.Services.AddSingleton<IActivationService, ActivationService>();
        builder.Services.AddSingleton<IClipboardWatcher, ClipboardWatcher>();
        builder.Services.AddSingleton<ITrayService, TrayService>();
        builder.Services.AddSingleton<IZapretAdvisor, ZapretAdvisor>();
        builder.Services.AddSingleton<IToolSetupService, ToolSetupService>();
        builder.Services.AddSingleton<GameModeService>();
        builder.Services.AddSingleton<TaskbarProgressService>();
        builder.Services.AddSingleton<AutoRetryService>();
        builder.Services.AddSingleton<DiscordPresenceService>();
        builder.Services.AddSingleton<UpdateService>();
        builder.Services.AddSingleton<ShareIntegrationService>();
        builder.Services.AddSingleton<LikedSongsService>();

        // View models: page view models are singletons so state survives navigation.
        builder.Services.AddSingleton<DownloadsStore>();
        builder.Services.AddSingleton<ToolsStore>();
        builder.Services.AddSingleton<ShellViewModel>();
        builder.Services.AddSingleton<PlayerViewModel>();
        builder.Services.AddSingleton<HomeViewModel>();
        builder.Services.AddSingleton<DownloadsViewModel>();
        builder.Services.AddSingleton<PlaylistsViewModel>();
        builder.Services.AddSingleton<HistoryViewModel>();
        builder.Services.AddSingleton<SettingsViewModel>();
        builder.Services.AddSingleton<YouTubeViewModel>();
        builder.Services.AddTransient<PlaylistDetailViewModel>();
        builder.Services.AddTransient<SpotifyImportViewModel>();
        builder.Services.AddTransient<SourceSearchViewModel>();
        builder.Services.AddTransient<ToolInstallViewModel>();
        builder.Services.AddTransient<BatchDownloadViewModel>();
        builder.Services.AddTransient<PlaylistDownloadViewModel>();
        return builder.Build();
    }

    private static void StartDesktopIntegration(AppSettings settings)
    {
        try
        {
            var tray = GetService<ITrayService>();
            tray.Initialize();
            var store = GetService<DownloadsStore>();
            store.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DownloadsStore.ActiveCount))
                    tray.SetTooltip(store.ActiveCount == 0 ? "Sonic" : $"Sonic — {ShellViewModel.ActiveDownloadsText(store.ActiveCount)}");
            };

            GetService<IClipboardWatcher>().Start();
            GetService<TaskbarProgressService>().Start();
            GetService<AutoRetryService>().Start();
            GetService<DiscordPresenceService>().Start();
            GetService<UpdateService>().Start();
            GetService<LikedSongsService>().Start();
            ProtocolRegistration.Apply(settings.ProtocolHandler);
            var protocolHandler = settings.ProtocolHandler;
            GetService<ISettingsService>().Changed += (_, s) =>
            {
                GetService<IUiDispatcher>().Post(tray.ApplySettings);
                // Registry writes only when the option actually changed, not on every settings save.
                if (s.ProtocolHandler == protocolHandler) return;
                protocolHandler = s.ProtocolHandler;
                ProtocolRegistration.Apply(s.ProtocolHandler);
            };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Desktop integration failed to start");
        }
    }

    private static async Task StartBackgroundServicesAsync(AppSettings settings)
    {
        var logger = GetService<ILogger<App>>();
        var notifications = GetService<IInAppNotificationService>();
        var dependencies = GetService<IDependencyService>();
        try
        {
            // Find the tools locally first (fast, no network), so the queue can start right away.
            await Task.Run(() => dependencies.RefreshAsync(checkForUpdates: false));

            await Task.Run(() => GetService<IDownloadQueueService>().InitializeAsync());
            GetService<GameModeService>().Start();

            // Launched by a sonic:// link while Sonic wasn't running.
            await GetService<IActivationService>().HandleArgumentsAsync(string.Join(' ', Environment.GetCommandLineArgs().Skip(1)));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Background startup failed");
            notifications.ShowError("Startup problem", ex.Message);
        }
        finally
        {
            ReplayPendingActivations();
        }

        try
        {
            await GetService<ShareIntegrationService>().UpdateRegistrationAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Share menu registration check failed");
        }

        // Online part last, in the background: update checks, then automatic installs and zapret ("Start with
        // Sonic", or fetched only if YouTube turns out to be blocked — never while a VPN is on). Downloads that need a
        // tool being installed wait for it.
        try
        {
            if (settings.CheckForToolUpdates) await Task.Run(() => dependencies.RefreshAsync(checkForUpdates: true));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Checking for tool updates failed");
        }

        try
        {
            await GetService<IUiDispatcher>().RunAsync(() => GetService<IToolSetupService>().RunAsync());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Tool setup failed");
        }
    }

    private static void HookDownloadNotifications()
    {
        var queue = GetService<IDownloadQueueService>();
        var toast = GetService<IToastService>();
        var windows = GetService<IWindowService>();
        var notifications = GetService<IInAppNotificationService>();
        var dispatcher = GetService<IUiDispatcher>();
        _finishedTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _finishedTimer.Interval = TimeSpan.FromSeconds(3);
        _finishedTimer.IsRepeating = false;
        _finishedTimer.Tick += (_, _) => AnnounceFinished(toast, windows, notifications);
        queue.DownloadFinished += (_, item) => dispatcher.Post(() =>
        {
            switch (item.Status)
            {
                case DownloadStatus.Completed:
                    CompletedBatch.Add(item);
                    break;
                case DownloadStatus.Failed:
                    // Network-looking YouTube failures get a "Start zapret" suggestion instead of a plain error.
                    if (GetService<IZapretAdvisor>().MaybeSuggest(item.ErrorMessage, item.Url)) return;
                    FailedBatch.Add(item);
                    break;
                default:
                    return;
            }

            // Collect for 3 s after the first one, then announce them together.
            if (_finishedTimer is { IsRunning: false } timer) timer.Start();
        });
    }

    private static void AnnounceFinished(IToastService toast, IWindowService windows, IInAppNotificationService notifications)
    {
        var completed = CompletedBatch.ToList();
        var failed = FailedBatch.ToList();
        CompletedBatch.Clear();
        FailedBatch.Clear();
        var foreground = windows.IsForeground;
        static string TitleOf(DownloadItem i) => i.Title ?? i.Url;

        if (completed.Count > 0 && !foreground)
        {
            if (completed.Count == 1) toast.Show("Download complete", TitleOf(completed[0]));
            else toast.Show($"{completed.Count} downloads complete", Summarize(completed.Select(TitleOf).ToList()));
        }

        if (failed.Count == 0) return;
        var title = failed.Count == 1 ? "Download failed" : $"{failed.Count} downloads failed";
        var message = failed.Count == 1
            ? $"{TitleOf(failed[0])}: {failed[0].ErrorMessage}"
            : $"{Summarize(failed.Select(TitleOf).ToList())}. Open Downloads to see why and retry.";
        if (!foreground) toast.Show(title, message);
        else notifications.ShowError(title, message);
    }

    private static string Summarize(List<string> titles) =>
        titles.Count <= 3 ? string.Join(", ", titles) : $"{string.Join(", ", titles.Take(3))} and {titles.Count - 3} more";

    /// <summary>Stops downloads (keeping partial data for resume), flushes state and logs.</summary>
    public static async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) == 1 || _host is null) return;
        Log.Information("Sonic shutting down");
        try
        {
            await GetService<IDownloadQueueService>().ShutdownAsync();
            GetService<IToastService>().Shutdown();
            GetService<ITrayService>().Dispose();
            GetService<GameModeService>().Dispose();
            await GetService<DiscordPresenceService>().DisposeAsync();
            GetService<UpdateService>().ApplyOnExit();
            await _host.StopAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Shutdown error");
        }
        finally
        {
            _host.Dispose();
            await Log.CloseAndFlushAsync();
        }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled UI exception");
        // Keep the app alive for recoverable UI errors and tell the user instead of crashing silently.
        e.Handled = true;
        try
        {
            GetService<IInAppNotificationService>().ShowError("Something went wrong", e.Exception.Message);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not report unhandled exception");
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);
}
