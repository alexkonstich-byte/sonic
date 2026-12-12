using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Sonic;

/// <summary>
/// Custom entry point: enforces a single running instance (the database and download queue are
/// owned by one process) and forwards later launches to the existing window.
/// </summary>
public static class Program
{
    private const string InstanceKey = "Sonic.MainInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        // Velopack install/update/uninstall hooks run (and exit) here before anything else starts.
        Velopack.VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => RemoveSystemIntegration())
            .Run();

        WinRT.ComWrappersSupport.InitializeComWrappers();

        if (RedirectToExistingInstance()) return 0;

        Application.Start(static _ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
        return 0;
    }

    /// <summary>On uninstall: remove the per-user registrations Sonic made (sign-in launch, sonic:// links).</summary>
    private static void RemoveSystemIntegration()
    {
        try
        {
            using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
                if (run?.GetValue("Sonic") is not null) run.DeleteValue("Sonic");
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\sonic", throwOnMissingSubKey: false);
            Services.ShareIntegrationService.RemoveRegistration();
        }
        catch (Exception)
        {
            // Never block the uninstaller.
        }
    }

    private static bool RedirectToExistingInstance()
    {
        var mainInstance = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (mainInstance.IsCurrent)
        {
            // A second launch (or a sonic:// link, or a toast) is forwarded here.
            mainInstance.Activated += (_, e) => App.OnRedirectedActivation(e);
            return false;
        }

        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        try
        {
            // Redirect on a worker thread: blocking the STA thread on this call can deadlock COM.
            if (!Task.Run(() => mainInstance.RedirectActivationToAsync(activation).AsTask()).Wait(TimeSpan.FromSeconds(10)))
                LogRedirectProblem("Forwarding to the running Sonic timed out after 10 s; the link was not delivered", null);
        }
        catch (Exception ex)
        {
            LogRedirectProblem("Forwarding to the running Sonic failed; the link was not delivered", ex);
        }

        return true;
    }

    /// <summary>
    /// This second process has no logger, and the main instance holds sonic-*.log open, so the problem goes to a
    /// small file of its own next to it. Never throws.
    /// </summary>
    private static void LogRedirectProblem(string message, Exception? ex)
    {
        try
        {
            var args = string.Join(' ', Environment.GetCommandLineArgs().Skip(1));
            var logs = new Sonic.Core.Services.AppPaths().LogsDirectory;
            File.AppendAllText(Path.Combine(logs, "redirect.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [WRN] {message}. Arguments: {args}{(ex is null ? string.Empty : Environment.NewLine + ex)}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // Nothing else can be done from here.
        }
    }
}
