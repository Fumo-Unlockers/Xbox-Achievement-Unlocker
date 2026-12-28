using Wpf.Ui.Controls;
using XAU.Util.Logging;

namespace XAU.ViewModels.Pages
{
    public partial class InfoViewModel : ObservableObject, INavigationAware
    {
        private bool _isInitialized = false;
        [ObservableProperty] private string? _toolVersion;
        [ObservableProperty] private bool _isBuildingBugReport;
        [RelayCommand]
        private async Task OpenBugReportAsync()
        {
            if (IsBuildingBugReport)
                return;
            IsBuildingBugReport = true;
            try
            {
                // Probe off the UI thread: powershell.exe can take a couple of seconds.
                var env = await Task.Run(XAU.Util.BugReport.ProbeEnvironment);
                string url = XAU.Util.BugReport.BuildUrl(
                    HomeViewModel.ToolVersion,
                    env.Windows,
                    env.XboxApp,
                    env.GamingServices);
                var sInfo = new System.Diagnostics.ProcessStartInfo(url)
                {
                    UseShellExecute = true,
                };
                System.Diagnostics.Process.Start(sInfo);
                OfferDiagnosticsLog();
            }
            finally
            {
                IsBuildingBugReport = false;
            }
        }

        /// <summary>
        /// GitHub issue URLs cannot carry file attachments, so when a
        /// diagnostics log exists we ask, then open Explorer with the log
        /// selected for a drag-and-drop attach. Every line is timestamped,
        /// so the reader can tell fresh content from a stale session. The
        /// log is never attached automatically: it can hold account-specific
        /// lines, and the user reviews it before it leaves the machine.
        /// </summary>
        private void OfferDiagnosticsLog()
        {
            if (!System.IO.File.Exists(DiagLog.LogPath))
                return;
            var result = System.Windows.MessageBox.Show(
                "A diagnostics log exists on this machine. Attach it to the issue? " +
                "A file window will open with the log selected. Review it for tokens or gamertags before dragging it into the issue.",
                "Diagnostics Log",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question);
            if (result != System.Windows.MessageBoxResult.Yes)
                return;
            var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe")
            {
                Arguments = $"/select,\"{DiagLog.LogPath}\"",
                UseShellExecute = true,
            };
            System.Diagnostics.Process.Start(psi);
        }

        public void OnNavigatedTo()
        {
            if (!_isInitialized)
                InitializeViewModel();
        }
        public void OnNavigatedFrom() { }

        private void InitializeViewModel()
        {
            ToolVersion = $"Version: {HomeViewModel.ToolVersion}";
            _isInitialized = true;
        }

        [RelayCommand]
        public void OpenDiscordUrl(string url)
        {
            var destinationurl = OpenableLinks.Discord;
            var sInfo = new System.Diagnostics.ProcessStartInfo(destinationurl)
            {
                UseShellExecute = true,
            };
            System.Diagnostics.Process.Start(sInfo);
        }
        [RelayCommand]
        public void OpenGithubUserUrl(string url)
        {
            var destinationurl = OpenableLinks.GitHubUserUrl;
            var sInfo = new System.Diagnostics.ProcessStartInfo(destinationurl)
            {
                UseShellExecute = true,
            };
            System.Diagnostics.Process.Start(sInfo);
        }
    }
}
