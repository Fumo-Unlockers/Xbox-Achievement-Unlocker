using System.Collections.ObjectModel;
using Wpf.Ui.Common;
using Wpf.Ui.Contracts;
using Wpf.Ui.Controls;
using XAU.ViewModels.Pages;

namespace XAU.ViewModels.Windows
{
    public partial class MainWindowViewModel : ObservableObject
    {
        private readonly IContentDialogService _contentDialogService;
        DateTime startTime = DateTime.Now;

        private static bool IsElevated()
        {
            try
            {
                return new System.Security.Principal.WindowsPrincipal(
                    System.Security.Principal.WindowsIdentity.GetCurrent())
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
        public MainWindowViewModel(IContentDialogService contentDialogService)
        {
            _contentDialogService = contentDialogService;
        }

        public async Task ShowErrorDialog(Exception exception)
        {
            TimeSpan uptime = DateTime.Now - startTime;
            // Crash reports go straight to GitHub/Discord, so they carry the same environment
            // facts as the DiagLog startup block -- versions, elevation, and the Xbox app build
            // -- without any account data. The Store package version is only shown when the
            // startup query already returned (never block the error dialog on a PowerShell spawn).
            string xboxAppVersion = HomeViewModel.XboxAppVersion();
            string? storeVersion = HomeViewModel.PeekXboxAppStoreVersion();
            string OutputString = $"Information\n" +
                                  $"=================================\n" +
                                  $"Tool Version: {System.Reflection.Assembly.GetExecutingAssembly().GetName().Version}\n" +
                                  $"System Version: {Environment.OSVersion.VersionString}\n" +
                                  $".NET Runtime: {Environment.Version}\n" +
                                  $"Elevated: {IsElevated()}; x64: {Environment.Is64BitProcess}\n" +
                                  $"Install Path: {Environment.ProcessPath}\n" +
                                  $"Xbox App: {(string.IsNullOrEmpty(xboxAppVersion) ? "not running" : xboxAppVersion)}" +
                                  $"{(storeVersion != null ? $" (store {storeVersion})" : "")}\n" +
                                  $"Tool Uptime: {uptime.ToString()}\n" +
                                  $"=================================\n" +
                                  $"Exception\n" +
                                  $"=================================\n" +
                                  $"```\n{exception.ToString()}\n```";

            ContentDialogResult result = await _contentDialogService.ShowSimpleDialogAsync(
                new SimpleContentDialogCreateOptions()
                {
                    Title = "Oopsie Woopsy Fucky Wucky",
                    Content = "Something has went terribly wrong.\nPress the Copy Error button and post the message as a github issue or in the support channel on discord",
                    PrimaryButtonText = "Copy Error",
                    CloseButtonText = "Close",
                });

            switch (result)
            {
                case ContentDialogResult.Primary:
                    Clipboard.SetDataObject(OutputString);
                    break;
            }
        }
        [ObservableProperty]
        private string _applicationTitle = "Xbox Achievement Unlocker";

        [ObservableProperty]
        private ObservableCollection<object> _menuItems = new()
        {
            new NavigationViewItem()
            {
                Content = "Home",
                Icon = new SymbolIcon { Symbol = SymbolRegular.Home24 },
                TargetPageType = typeof(Views.Pages.HomePage)
            },
            new NavigationViewItem()
            {
                Content = "Games",
                Icon = new SymbolIcon { Symbol = SymbolRegular.Games24 },
                TargetPageType = typeof(Views.Pages.GamesPage)
            },
            new NavigationViewItem()
            {
                Content = "Achievements",
                Icon = new SymbolIcon { Symbol = SymbolRegular.Trophy24 },
                TargetPageType = typeof(Views.Pages.AchievementsPage)
            },
            /*new NavigationViewItem()
            {
                Content = "Stats",
                Icon = new SymbolIcon { Symbol = SymbolRegular.DataHistogram24 },
                TargetPageType = typeof(Views.Pages.StatsPage)
            },*/
            new NavigationViewItem()
            {
                Content = "Misc",
                Icon = new SymbolIcon { Symbol = SymbolRegular.MoreCircle24 },
                TargetPageType = typeof(Views.Pages.MiscPage)
            }
            #if DEBUG
            ,
            new NavigationViewItem()
            {
                Content = "Debug",
                Icon = new SymbolIcon { Symbol = SymbolRegular.Bug24 },
                TargetPageType = typeof(Views.Pages.DebugPage)
            }
            #endif


        };

        [ObservableProperty]
        private ObservableCollection<object> _footerMenuItems = new()
        {
            new NavigationViewItem()
            {
                Content = "Settings",
                Icon = new SymbolIcon { Symbol = SymbolRegular.Settings24 },
                TargetPageType = typeof(Views.Pages.SettingsPage)
            },
            new NavigationViewItem()
            {
                Content = "Info",
                Icon = new SymbolIcon { Symbol = SymbolRegular.Info24 },
                TargetPageType = typeof(Views.Pages.InfoPage)
            }
        };

        [ObservableProperty]
        private ObservableCollection<MenuItem> _trayMenuItems = new()
        {
            new MenuItem { Header = "Home", Tag = "tray_home" }
        };
    }
}
