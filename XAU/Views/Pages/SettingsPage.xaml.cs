using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Wpf.Ui.Common;
using Wpf.Ui.Contracts;
using Wpf.Ui.Controls;
using XAU.ViewModels.Pages;

namespace XAU.Views.Pages
{
    public partial class SettingsPage : INavigableView<SettingsViewModel>
    {
        public SettingsViewModel ViewModel { get; }
        private readonly ISnackbarService _snackbarService;
        private readonly HomeViewModel _homeViewModel;
        private readonly DispatcherTimer _tokenRefreshTimer;
        private readonly DispatcherTimer _captureStatusTimer;
        private string _lastKnownEventsToken;
        private bool _manualScanInProgress;
        private bool _clearingAuthUi;

        public SettingsPage(SettingsViewModel viewModel, ISnackbarService snackbarService, HomeViewModel homeViewModel)
        {
            ViewModel = viewModel;
            _snackbarService = snackbarService;
            _homeViewModel = homeViewModel;
            DataContext = this;

            ViewModel.OnNavigatedToEvent += (_, _) =>
            {
                XauthTextBox.Text = HomeViewModel.XAUTH;
                SyncEventsTokenUI();
            };

            // Poll for background token changes every 3 seconds
            _tokenRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _tokenRefreshTimer.Tick += (_, _) =>
            {
                var current = AchievementsViewModel.EventsToken;
                if (current != _lastKnownEventsToken)
                    SyncEventsTokenUI();

                if (_manualScanInProgress && !_homeViewModel.ManualScanRunning)
                {
                    _manualScanInProgress = false;
                    GrabEventsTokenButton.IsEnabled = true;
                    if (!string.IsNullOrEmpty(AchievementsViewModel.EventsToken))
                    {
                        _snackbarService.Show(
                            "Events Token Found",
                            "Successfully extracted events token.",
                            ControlAppearance.Success,
                            new SymbolIcon(SymbolRegular.Checkmark24));
                    }
                    else
                    {
                        _snackbarService.Show(
                            "Events Token Not Found",
                            "Could not fetch the events token. Open the Xbox app or a game, then retry.",
                            ControlAppearance.Caution,
                            new SymbolIcon(SymbolRegular.Warning24));
                    }
                }
            };
            _tokenRefreshTimer.Start();

            // Live capture status: 1s poll while a manual grab runs, so the countdown
            // ("Capturing in progress - open the Xbox app if this persists... 12s...")
            // is visible in the status line.
            _captureStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _captureStatusTimer.Tick += (_, _) =>
            {
                if (!_homeViewModel.ManualScanRunning)
                {
                    _captureStatusTimer.Stop();
                    UpdateEventsTokenStatus();
                    return;
                }
                var status = HomeViewModel.EventsCaptureStatus;
                if (string.IsNullOrEmpty(status))
                    return;
                EventsTokenStatus.Text = status;
                EventsTokenStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Orange);
            };

            InitializeComponent();
        }

        private void SyncEventsTokenUI()
        {
            _lastKnownEventsToken = AchievementsViewModel.EventsToken;
            EventsTokenBox.Text = _lastKnownEventsToken;
            UpdateEventsTokenStatus();
        }

        private void XauthTextBox_OnTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_clearingAuthUi)
                return;
            if (string.IsNullOrWhiteSpace(XauthTextBox.Text) || string.IsNullOrEmpty(XauthTextBox.Text))
            {
                _snackbarService.Show(
                    "Error",
                    "XAuth Token cannot be empty/whitespace",
                    ControlAppearance.Danger,
                    new SymbolIcon(SymbolRegular.ErrorCircle24)
                );
                return;
            }

            HomeViewModel.XAUTH = XauthTextBox.Text;
            SettingsViewModel.ManualXauth = true;
            HomeViewModel.XAUTHTested = false;
        }

        private void EventsToken_OnTextChanged(object sender, TextChangedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(EventsTokenBox.Text))
            {
                AchievementsViewModel.EventsToken = null;
                HomeViewModel.SetEventsTokenClass(HomeViewModel.EventsTokenClass.None);
                _homeViewModel.PersistEventsToken();
                UpdateEventsTokenStatus();
                return;
            }

            // A manually pasted token has an unknown origin: the user may have pasted either a
            // game-captured ticket or one minted elsewhere. It stays allowed (Unknown) so the
            // proven flows are not blocked, but it is not trusted as an events-grant token.
            AchievementsViewModel.EventsToken = HomeViewModel.NormalizeEventsToken(EventsTokenBox.Text);
            HomeViewModel.SetEventsTokenClass(HomeViewModel.EventsTokenClass.Unknown);
            _homeViewModel.PersistEventsToken();
            UpdateEventsTokenStatus();
        }

        private void XAuthBox_OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            XauthTextBox.MaxWidth = e.NewSize.Width / 3;
        }

        private void GrabEventsToken_OnClick(object sender, RoutedEventArgs e)
        {
            if (!HomeViewModel._isLoggedIn)
            {
                _snackbarService.Show(
                    "Not Logged In",
                    "You must be logged in before scanning for an events token.",
                    ControlAppearance.Danger,
                    new SymbolIcon(SymbolRegular.ErrorCircle24)
                );
                return;
            }

            // Belt-and-suspenders against rapid clicks: the button self-disables on click, but guard on
            // the VM's own single-flight flag too so a same-tick double-fire can't launch a second grab
            // (and can't fire a duplicate "Scanning..." toast).
            if (_homeViewModel.ManualScanRunning)
                return;

            _manualScanInProgress = true;
            GrabEventsTokenButton.IsEnabled = false;
            _captureStatusTimer.Start();

            _snackbarService.Show(
                "Scanning...",
                "Fetching the events token (cache first, then a short network capture).",
                ControlAppearance.Info,
                new SymbolIcon(SymbolRegular.Search24)
            );

            _homeViewModel.ScanForEventsTokenManual();
        }

        private async void GetEventsTokenRecommended_OnClick(object sender, RoutedEventArgs e) =>
            await RunTokenAcquisitionAsync(_homeViewModel.AcquireEventsTokenRecommendedAsync);

        private async void GetEventsTokenLegacy_OnClick(object sender, RoutedEventArgs e) =>
            await RunTokenAcquisitionAsync(_homeViewModel.AcquireEventsTokenLegacyCaptureAsync);

        /// <summary>
        /// Shared runner for both acquisition buttons: single-flight (the VM also guards), both
        /// buttons disabled while running, and the result reported as a snackbar plus a status
        /// line refresh. The VM method owns the actual acquire/apply/persist logic.
        /// </summary>
        private async Task RunTokenAcquisitionAsync(
            Func<Task<(bool Success, string Message)>> acquire)
        {
            if (!HomeViewModel._isLoggedIn)
            {
                _snackbarService.Show(
                    "Not Logged In",
                    "You must be logged in before acquiring an events token.",
                    ControlAppearance.Danger,
                    new SymbolIcon(SymbolRegular.ErrorCircle24));
                return;
            }
            if (_homeViewModel.TokenAcquisitionRunning)
                return;

            GetEventsTokenRecommendedButton.IsEnabled = false;
            GetEventsTokenLegacyButton.IsEnabled = false;
            EventsTokenClassStatus.Text = "Acquiring events token...";
            EventsTokenClassStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Orange);
            try
            {
                var (success, message) = await acquire();
                _snackbarService.Show(
                    success ? "Events Token Acquired" : "Events Token Not Acquired",
                    message,
                    success ? ControlAppearance.Success : ControlAppearance.Caution,
                    new SymbolIcon(success ? SymbolRegular.Checkmark24 : SymbolRegular.Warning24));
            }
            catch (Exception ex)
            {
                _snackbarService.Show(
                    "Events Token Error",
                    $"{ex.GetType().Name}: {ex.Message}",
                    ControlAppearance.Danger,
                    new SymbolIcon(SymbolRegular.ErrorCircle24));
            }
            finally
            {
                GetEventsTokenRecommendedButton.IsEnabled = true;
                GetEventsTokenLegacyButton.IsEnabled = true;
                UpdateEventsTokenStatus();
            }
        }

        private void UpdateEventsTokenStatus()
        {
            if (HomeViewModel.IsEventsTokenValid())
            {
                if (HomeViewModel.IsEventsTokenExpired())
                {
                    EventsTokenStatus.Text = "Expired";
                    EventsTokenStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Red);
                }
                else
                {
                    EventsTokenStatus.Text = "Valid Token";
                    EventsTokenStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Green);
                }
            }
            else if (!string.IsNullOrEmpty(AchievementsViewModel.EventsToken))
            {
                EventsTokenStatus.Text = "Invalid Format";
                EventsTokenStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Orange);
            }
            else
            {
                EventsTokenStatus.Text = "No Token";
                EventsTokenStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Red);
            }

            UpdateEventsTokenTimestamps();
            UpdateEventsTokenClassStatus();
        }

        /// <summary>
        /// The class/expiry/fire-policy line next to the acquisition buttons.
        /// </summary>
        private void UpdateEventsTokenClassStatus()
        {
            EventsTokenClassStatus.Text = HomeViewModel.ComposeEventsTokenClassStatus(
                HomeViewModel.CurrentEventsTokenClass,
                !string.IsNullOrEmpty(AchievementsViewModel.EventsToken),
                HomeViewModel.EventsTokenExpiresAtUtc,
                DateTime.UtcNow);
        }

        private void UpdateEventsTokenTimestamps()
        {
            var obtained = HomeViewModel.EventsTokenObtainedAtUtc;
            var expires = HomeViewModel.EventsTokenExpiresAtUtc;

            if (obtained == DateTime.MinValue || string.IsNullOrEmpty(AchievementsViewModel.EventsToken))
            {
                EventsTokenCreated.Text = "N/A";
                EventsTokenCreated.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Gray);
                EventsTokenExpires.Text = "N/A";
                EventsTokenExpires.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Gray);
                return;
            }

            EventsTokenCreated.Text = obtained.ToLocalTime().ToString("g");
            EventsTokenCreated.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White);

            if (expires.HasValue)
            {
                var expiresLocal = expires.Value.ToLocalTime();
                EventsTokenExpires.Text = expiresLocal.ToString("g");
                EventsTokenExpires.Foreground = expires.Value < DateTime.UtcNow
                    ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Red)
                    : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White);
            }
            else
            {
                EventsTokenExpires.Text = "N/A";
                EventsTokenExpires.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Gray);
            }
        }

        private void EventsBoxGrid_OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            EventsTokenBox.MaxWidth = e.NewSize.Width / 3;
        }

        private void ClearAuthCacheButton_OnClick(object sender, RoutedEventArgs e)
        {
            bool cleared = _homeViewModel.ClearAuthCache();
            // Clearing auth changes HomeViewModel.Settings while this page remains open. Refresh
            // the bound settings so another toggle cannot save the old OAuthLogin = true value.
            ViewModel.RefreshAfterAuthCacheCleared();

            _clearingAuthUi = true;
            try
            {
                XauthTextBox.Text = string.Empty;
                SyncEventsTokenUI();
            }
            finally
            {
                _clearingAuthUi = false;
            }

            _snackbarService.Show(
                cleared ? "Auth Cache Cleared" : "Auth Cache Not Fully Cleared",
                cleared
                    ? "All tokens have been deleted. Log in again from the Home page."
                    : "Some cached authentication data could not be deleted or saved. Check file permissions and try again.",
                cleared ? ControlAppearance.Success : ControlAppearance.Caution,
                new SymbolIcon(cleared ? SymbolRegular.Checkmark24 : SymbolRegular.Warning24));
        }
    }
}
