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
        private bool _clearingAuthUi;

        // Suppresses EventsToken_OnTextChanged while the UI writes the box programmatically
        // (SyncEventsTokenUI, the click-time clear). Without it every background token change
        // round-tripped through the box and got re-classified Unknown (manually supplied),
        // clobbering the OAuthSession/CapturedPartyVerified class the mint had just set.
        private bool _suppressEventsTokenTextChanged;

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
            };
            _tokenRefreshTimer.Start();

            // Live capture status: 1s poll while the fallback Solitaire capture runs, so its
            // countdown ("Capturing in progress...") is visible in the status line.
            _captureStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _captureStatusTimer.Tick += (_, _) =>
            {
                if (!_homeViewModel.TokenAcquisitionRunning)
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
            // Programmatic write: the TextChanged handler must not re-classify the token
            // (it would stamp Unknown over the class the mint/capture just applied).
            _suppressEventsTokenTextChanged = true;
            try
            {
                EventsTokenBox.Text = _lastKnownEventsToken ?? string.Empty;
            }
            finally
            {
                _suppressEventsTokenTextChanged = false;
            }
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
            // Programmatic UI writes (sync from background state, click-time clear) must not
            // be treated as a user paste: they would null the fresh token / stamp Unknown.
            if (_suppressEventsTokenTextChanged)
                return;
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
            _captureStatusTimer.Start();

            // Clear the token box NOW, on the UI thread, before any background work starts
            // (the Solitaire fallback can launch the game within a second): the old token must
            // not sit in the box during the capture, or it looks like the capture is using it.
            // Clearing the box fires EventsToken_OnTextChanged, which nulls the token, sets
            // class None and persists -- the same clear the VM also performs.
            EventsTokenBox.Text = string.Empty;
            UpdateEventsTokenStatus();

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
