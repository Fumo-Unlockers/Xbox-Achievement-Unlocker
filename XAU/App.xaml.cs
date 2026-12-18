using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using Wpf.Ui.Contracts;
using Wpf.Ui.Services;
using XAU.Services;
using XAU.ViewModels.Pages;
using XAU.ViewModels.Windows;
using XAU.Views.Pages;
using XAU.Views.Windows;

namespace XAU;

public partial class App
{
    private static readonly IHost Host = Microsoft.Extensions.Hosting.Host
        .CreateDefaultBuilder()
        .ConfigureServices((_, services) =>
        {
            services.AddHostedService<ApplicationHostService>();

            services.AddSingleton<MainWindow>();
            services.AddSingleton<MainWindowViewModel>();
            services.AddSingleton<INavigationService, NavigationService>();
            services.AddSingleton<ISnackbarService, SnackbarService>();
            services.AddSingleton<IContentDialogService, ContentDialogService>();

            services.AddSingleton<HomePage>();
            services.AddSingleton<HomeViewModel>();
            services.AddSingleton<SettingsPage>();
            services.AddSingleton<SettingsViewModel>();
            services.AddSingleton<GamesPage>();
            services.AddSingleton<GamesViewModel>();
            services.AddSingleton<AchievementsPage>();
            services.AddSingleton<AchievementsViewModel>();
            services.AddSingleton<PlaceholderPage>();
            services.AddSingleton<StatsPage>();
            services.AddSingleton<StatsViewModel>();
            services.AddSingleton<MiscPage>();
            services.AddSingleton<MiscViewModel>();
            services.AddSingleton<InfoPage>();
            services.AddSingleton<InfoViewModel>();
            services.AddSingleton<DebugPage>();
            services.AddSingleton<DebugViewModel>();
        }).Build();

    private static T? GetService<T>() where T : class
    {
        return Host.Services.GetService(typeof(T)) as T;
    }

    private void OnStartup(object sender, StartupEventArgs e)
    {
        TrySelfElevate(e.Args);
        Host.Start();
        SetupExceptionHandling();
    }

    /// <summary>
    /// Relaunches the app elevated (UAC prompt) when the user enabled the self-elevate setting
    /// and the current process is not already running as administrator. The "--elevated" marker
    /// argument stops the relaunched child from relaunching again. If the user declines the UAC
    /// prompt the app continues unelevated instead of exiting.
    /// </summary>
    private void TrySelfElevate(string[] args)
    {
        try
        {
            if (args.Contains("--elevated"))
                return;
            bool alreadyElevated = new WindowsPrincipal(WindowsIdentity.GetCurrent())
                .IsInRole(WindowsBuiltInRole.Administrator);
            if (alreadyElevated)
                return;

            bool selfElevate = false;
            string settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU", "settings.json");
            if (File.Exists(settingsPath))
            {
                try
                {
                    selfElevate = JsonConvert.DeserializeObject<XAUSettings>(File.ReadAllText(settingsPath))
                        ?.SelfElevateEnabled == true;
                }
                catch
                {
                    // Unreadable settings must not block startup; run unelevated.
                }
            }
            if (!selfElevate)
                return;

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
                return;

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas",
                Arguments = "--elevated",
                WorkingDirectory = AppContext.BaseDirectory
            };
            if (Process.Start(startInfo) != null)
            {
                // The elevated child owns the UI now; exit this process quietly.
                Environment.Exit(0);
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // UAC prompt declined or elevation unavailable: keep running unelevated.
        }
        catch (Exception)
        {
            // Any other failure must not prevent the app from starting unelevated.
        }
    }

    private async void OnExit(object sender, ExitEventArgs e)
    {
        await Host.StopAsync();
        Host.Dispose();
    }

    private void SetupExceptionHandling()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            ReportException((Exception)e.ExceptionObject);
        };

        DispatcherUnhandledException += (_, e) =>
        {
            ReportException(e.Exception);
            e.Handled = true;
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ReportException(e.Exception);
            e.SetObserved();
        };
    }
    private static void ReportException(Exception exception)
    {
        var mainWindowViewModel = GetService<MainWindowViewModel>();
        mainWindowViewModel?.ShowErrorDialog(exception);
    }
}
