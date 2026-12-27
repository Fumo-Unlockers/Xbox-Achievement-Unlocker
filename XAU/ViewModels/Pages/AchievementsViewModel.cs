using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows.Data;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Wpf.Ui.Controls;
using Wpf.Ui.Common;
using Wpf.Ui.Contracts;
using Wpf.Ui.Services;
using XAU.Util.Diagnostics;
using XAU.Util.Logging;
using XAU.Services.Spoofer;
using XAU.Views.Pages;

namespace XAU.ViewModels.Pages
{
    public partial class AchievementsViewModel : ObservableObject, INavigationAware
    {
        [ObservableProperty] private bool _isInitialized = false;
        [ObservableProperty] private string _titleIDOverride = "0";
        [ObservableProperty] private bool _unlockable = false;
        [ObservableProperty] private bool _titleIDEnabled = false;
        [ObservableProperty] private ObservableCollection<OneCoreAchievementResponse> _achievements = new ObservableCollection<OneCoreAchievementResponse>();
        [ObservableProperty] private ObservableCollection<DGAchievement> _dGAchievements = new ObservableCollection<DGAchievement>();
        [ObservableProperty] public string _gameInfo = "";
        [ObservableProperty] private string _gameName = "";
        [ObservableProperty] private bool _isUnlockAllEnabled = false;
        [ObservableProperty] private string _searchText = "";
        public static string TitleID = "0";
        private bool IsTitleIDValid = false;
        public static bool NewGame = false;
        public static bool IsSelectedGame360;
        private AchievementsResponse AchievementResponse = new AchievementsResponse();
        private Xbox360AchievementResponse Xbox360AchievementResponse = new Xbox360AchievementResponse();
        private Dictionary<int, DGAchievement> _unlockedAchievements = new Dictionary<int, DGAchievement>();

        private GameTitle GameInfoResponse = new GameTitle();
        private string SpoofedGameName => GetFirstTitleName(GameInfoResponse) ?? GameName;

        /// <summary>
        /// Reads the first spoofed title's name without blindly indexing the list. A blind
        /// <c>Titles[0]</c> is what threw ArgumentOutOfRangeException when the shared response
        /// was (re)assigned to an empty <c>GameTitle</c> while SpoofGame's spoof poll was in
        /// flight. Returns null instead of throwing when there is no title to read.
        /// </summary>
        public static string? GetFirstTitleName(GameTitle? response)
        {
            if (response?.Titles == null || response.Titles.Count == 0)
                return null;
            return response.Titles[0]?.Name;
        }
        // TODO: this needs to be updated if language changes
        private Lazy<XboxRestAPI> _xboxRestAPI = new Lazy<XboxRestAPI>(() => new XboxRestAPI(HomeViewModel.XAUTH));

        public static bool SpoofingUpdate = false;
        private CancellationTokenSource? _autoSpoofCts;
        internal Func<TimeSpan, CancellationToken, Task> AutoSpoofDelayAsync { get; set; } = Task.Delay;
        internal Func<Task<bool>> RecoverAuthAsync { get; set; } = () =>
            HomeViewModel.Instance?.TryRecoverAuthAsync() ?? Task.FromResult(false);
        internal Func<TimeSpan, CancellationToken, Task> AuthRecoveryDelayAsync { get; set; } = Task.Delay;
        internal TimeSpan AuthRecoveryTimeout { get; set; } = TimeSpan.FromSeconds(60);

        // Store-app token watch (the 403 recovery). Probes the Gaming Services auth cache the
        // same way the heartbeat's own fallback does; seams keep tests off the real cache.
        internal Func<string, GamingServicesTokenSource.CachedToken?> CacheTokenProbe { get; set; } =
            xuid => GamingServicesTokenSource.GetSpoofToken(xuid);
        internal Func<TimeSpan, CancellationToken, Task> CacheWatchDelayAsync { get; set; } = Task.Delay;

        /// <summary>
        /// Polls the Gaming Services cache until a usable store-app token for this account
        /// appears. Waits `firstDelay` before the first probe (rate-limit 429s masquerade as
        /// 403s; without the settle delay the loop hammers the endpoint), then 30s per poll.
        /// True when one was found; false only when the run ended.
        /// </summary>
        private async Task<bool> WatchForStoreTokenAsync(string xuid, CancellationTokenSource run, Action<string> progress, TimeSpan firstDelay)
        {
            await CacheWatchDelayAsync(firstDelay, run.Token);
            while (IsAutoRun(run))
            {
                GamingServicesTokenSource.CachedToken? probe = null;
                try
                {
                    probe = await Task.Run(() => CacheTokenProbe(xuid), run.Token);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    DiagLog.Write($"[SPOOF] auto-spoof cache watch probe failed: {ex.GetType().Name}: {ex.Message}");
                }
                if (probe != null)
                    return true;
                progress("no usable Xbox store token in the Gaming Services cache yet. Open the Xbox app and make sure your account is signed in. Checking again in 30 seconds...");
                await CacheWatchDelayAsync(TimeSpan.FromSeconds(30), run.Token);
            }
            return false;
        }
        private bool IsFiltered = false;
        private bool IsEventBased = false;
        private dynamic EventsData = (dynamic)(new JObject());
        public static string? EventsToken;

        public AchievementsViewModel(ISnackbarService snackbarService, IContentDialogService contentDialogService, INavigationService navigationService)
        {
            _snackbarService = snackbarService;
            _contentDialogService = contentDialogService;
            _navigationService = navigationService;
        }

        private readonly IContentDialogService _contentDialogService;
        private readonly ISnackbarService _snackbarService;
        private readonly INavigationService _navigationService;
        private TimeSpan _snackbarDuration = TimeSpan.FromSeconds(2);

        public class DGAchievement
        {
            public int Index { get; set; }
            public int ID { get; set; }
            public string? Name { get; set; }
            public string? Description { get; set; }
            public bool IsSecret { get; set; }
            public DateTime DateUnlocked { get; set; }
            public int Gamerscore { get; set; }
            public float RarityPercentage { get; set; }
            public string? RarityCategory { get; set; }
            public string? ProgressState { get; set; }
            public bool IsUnlockable { get; set; }
        }
        public async void OnNavigatedTo()
        {
            if (HomeViewModel.Settings.AutoSpooferEnabled)
            {

                if (!GameInfoResponse.Titles.Any() && !String.IsNullOrWhiteSpace(GameInfoResponse.Xuid))
                {
                    _snackbarService.Show("Error: Game Info Response Contained No Titles", $"There were no titles returned from the API", ControlAppearance.Danger,
                        new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                }
                else
                {
                    if (HomeViewModel.SpoofingStatus == 1 && string.IsNullOrWhiteSpace(GameInfo))
                    {
                        if (HomeViewModel.SpoofedTitleID == TitleIDOverride)
                        {
                            GameInfo = "Manually Spoofing";
                            GameName = SpoofedGameName;
                        }
                        else
                        {
                            GameInfo = "Spoofing Another Game";
                            GameName = SpoofedGameName;
                        }

                    }
                    else if (HomeViewModel.SpoofingStatus == 0 && !string.IsNullOrWhiteSpace(GameInfo))
                    {
                        SpoofGame();
                    }
                }
            }

            if (IsInitialized && NewGame)
            {
                MiscViewModel.AutoUnlock_NeedUIUpdate = true;
                await RefreshAchievements();
            }
            if (TitleID != "0")
            {
                TitleIDOverride = TitleID;
                TitleID = "0";
            }
            if (HomeViewModel.InitComplete && TitleIDOverride == "0")
                TitleIDEnabled = true;
            if (!IsInitialized && HomeViewModel.InitComplete && TitleIDOverride != "0")
                InitializeViewModel();
        }

        public void OnNavigatedFrom() { }

        private async void InitializeViewModel()
        {
            try
            {
                if (IsSelectedGame360)
                    Unlockable = false;
                await LoadGameInfo();
                await LoadAchievements();
                if (HomeViewModel.Settings.AutoSpooferEnabled)
                    SpoofGame();
                IsInitialized = true;
                NewGame = false;
            }
            catch (Exception ex)
            {
                _snackbarService.Show("Error", $"Failed to load game data: {ex.Message}", ControlAppearance.Danger,
                    new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
            }
            finally
            {
                TitleIDEnabled = true;
                MiscViewModel.AutoUnlock_NeedUIUpdate = true;
            }
        }


        private async Task LoadGameInfo()
        {
            // Check for a valid TitleID and set overrides
            if (TitleID != "0")
            {
                TitleIDOverride = TitleID;
                TitleID = "0";
            }

            GameInfo = string.Empty;

            // Fetch game information
            var gameInfoResponse = await _xboxRestAPI.Value.GetGameTitleAsync(HomeViewModel.XUIDOnly, TitleIDOverride);
            GameInfoResponse = gameInfoResponse ?? new GameTitle();

            // Handle response validation and set properties accordingly
            if (gameInfoResponse?.Titles?.Any() != true)
            {
                GameName = "Error";
                IsTitleIDValid = false;
                return;
            }

            var gameTitle = gameInfoResponse.Titles.FirstOrDefault();
            if (gameTitle != null)
            {
                IsSelectedGame360 = gameTitle.Devices.Contains("Xbox360") || gameTitle.Devices.Contains("Mobile");
                GameName = gameTitle.Name;
                IsTitleIDValid = true;
            }
        }

        // Navigation cannot await a long-lived presence loop. SpoofGameAsync catches its own
        // faults so a background heartbeat never escapes through async void into the UI dispatcher.
        private void SpoofGame() => _ = SpoofGameAsync();

        private async Task SpoofGameAsync()
        {
            try
            {
                await RunAutoSpoofAsync();
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[SPOOF] auto-spoof failed: {ex.GetType().Name}: {ex.Message}");
                if (HomeViewModel.SpoofingStatus == 2)
                {
                    _autoSpoofCts?.Cancel();
                    _autoSpoofCts = null;
                    HomeViewModel.SpoofingStatus = 0;
                    HomeViewModel.AutoSpoofedTitleID = "0";
                    GameInfo = "Auto Spoofing Stopped: unexpected error";
                }
            }
        }

        private async Task RunAutoSpoofAsync()
        {
            _autoSpoofCts?.Cancel();
            _autoSpoofCts = null;
            if (HomeViewModel.SpoofingStatus == 1)
            {
                GameInfo = HomeViewModel.SpoofedTitleID == TitleIDOverride
                    ? "Manually Spoofing" : "Spoofing Another Game";
                GameName = SpoofedGameName;
                return;
            }

            string titleId = TitleIDOverride;
            // A previous run's title may still be registered in presence (game switch, restart);
            // clear it first or presence can reject the new title's chain for minutes.
            if (!string.IsNullOrWhiteSpace(HomeViewModel.AutoSpoofedTitleID) && HomeViewModel.AutoSpoofedTitleID != "0")
                await PresenceSpoofClient.ClearBestEffortAsync(HomeViewModel.XUIDOnly);
            HomeViewModel.AutoSpoofedTitleID = titleId;
            HomeViewModel.SpoofingStatus = 2;
            GameInfo = "Auto Spoofing";
            if (GetFirstTitleName(GameInfoResponse) != null)
                GameName = SpoofedGameName;
            await Spoofing();
        }

        private bool IsAutoRun(CancellationTokenSource run) =>
            ReferenceEquals(_autoSpoofCts, run) && !run.IsCancellationRequested &&
            HomeViewModel.SpoofingStatus == 2;

        private void StopAutoSpoof(CancellationTokenSource run, string reason)
        {
            if (!IsAutoRun(run))
                return;
            run.Cancel();
            _autoSpoofCts = null;
            HomeViewModel.SpoofingStatus = 0;
            HomeViewModel.AutoSpoofedTitleID = "0";
            GameInfo = reason;
            // Match the manual spoofer's stop: clear the title from presence so it does not
            // linger server-side and reject the next run.
            _ = Task.Run(async () =>
            {
                try { await PresenceSpoofClient.ClearBestEffortAsync(HomeViewModel.XUIDOnly); }
                catch { /* best effort */ }
            });
        }

        public async Task Spoofing()
        {
            _autoSpoofCts?.Cancel();
            var run = new CancellationTokenSource();
            _autoSpoofCts = run;
            SpoofingUpdate = false;
            string titleId = HomeViewModel.AutoSpoofedTitleID;
            string xuid = HomeViewModel.XUIDOnly;
            bool attemptedAuthRecovery = false;
            int seconds = 300;
            int watchRetries = 0;
            // True elapsed run time for the status timer; `seconds` is the heartbeat counter
            // and resets to 0 at every heartbeat, which would restart the displayed timer.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                while (IsAutoRun(run) && !SpoofingUpdate)
                {
                    if (HomeViewModel.XUIDOnly != xuid)
                    {
                        StopAutoSpoof(run, "Auto Spoofing Stopped: signed-in account changed");
                        break;
                    }
                    if (seconds >= 300)
                    {
                        seconds = 0;
                        try
                        {
                            // The heartbeat can block for minutes inside the ETW capture fallback;
                            // surface that in the achievements page status so it never looks frozen.
                            // The display uses the STOPWATCH (true run time) -- `seconds` resets
                            // every heartbeat and would make the timer restart every 5 minutes.
                            await _xboxRestAPI.Value.SendHeartbeatAsync(xuid, titleId, run.Token,
                                p => GameInfo = $"Auto Spoofing - {watch.Elapsed:hh\\:mm\\:ss} - {p}")
                                .WaitAsync(run.Token);
                            if (attemptedAuthRecovery && IsAutoRun(run))
                                GameInfo = "Auto Spoofing";
                            watchRetries = 0;
                        }
                        catch (OperationCanceledException) when (run.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            if (!IsAutoRun(run))
                                break;
                            var status = (ex as HttpRequestException)?.StatusCode;
                            DiagLog.Write($"[SPOOF] auto-spoof heartbeat failed: {ex.GetType().Name} HTTP {(int?)status ?? 0}: {ex.Message}");
                            if (status == HttpStatusCode.Unauthorized)
                            {
                                if (attemptedAuthRecovery)
                                {
                                    StopAutoSpoof(run, "Auto Spoofing Stopped: refreshed token was also rejected (401)");
                                    break;
                                }
                                attemptedAuthRecovery = true;
                                string rejectedToken = HomeViewModel.XAUTH;
                                GameInfo = "Auto Spoofing paused: Refreshing authentication...";
                                bool refreshed = false;
                                try
                                {
                                    refreshed = await SpoofAuthRecovery.WaitForFreshTokenAsync(
                                        RecoverAuthAsync,
                                        () => HomeViewModel._isLoggedIn && HomeViewModel.XAUTHTested &&
                                            HomeViewModel.XAUTH != rejectedToken && HomeViewModel.XUIDOnly == xuid,
                                        AuthRecoveryTimeout, run.Token, AuthRecoveryDelayAsync);
                                }
                                catch (OperationCanceledException) when (run.IsCancellationRequested)
                                {
                                    break;
                                }
                                catch (Exception recoveryError)
                                {
                                    DiagLog.Write($"[SPOOF] auto-spoof auth recovery failed: {recoveryError.GetType().Name}");
                                }
                                if (!IsAutoRun(run))
                                    break;
                                if (!refreshed)
                                {
                                    StopAutoSpoof(run, "Auto Spoofing Stopped: authentication did not refresh in time");
                                    break;
                                }
                                seconds = 300; // retry immediately with the new token
                                continue;
                            }
                            if (status == HttpStatusCode.Forbidden)
                            {
                                // The API already tried the OAuth token, the cache and ETW this
                                // tick and got nothing usable. Watch the cache and resume the
                                // heartbeat when a token appears; escalating cooldown first,
                                // because rate-limit 429s masquerade as 403s.
                                DiagLog.Write("[SPOOF] auto-spoof heartbeat 403 Forbidden: entering cache watch (resumes automatically)");
                                // Clear the stale title registration before pausing: a title switch
                                // is the usual trigger, and presence rejects the resume until the
                                // old registration is gone.
                                await PresenceSpoofClient.ClearBestEffortAsync(xuid, run.Token);
                                TimeSpan watchBackoff = TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, watchRetries), 300));
                                watchRetries = Math.Min(watchRetries + 1, 4);
                                GameInfo = "Auto Spoofing paused: the Xbox presence server rejected every token XAU had. XAU keeps checking for a new store-app token and resumes by itself...";
                                bool tokenBack = await WatchForStoreTokenAsync(
                                    xuid, run, p => GameInfo = $"Auto Spoofing paused: {p}", watchBackoff);
                                if (!IsAutoRun(run) || !tokenBack)
                                    break;
                                DiagLog.Write("[SPOOF] auto-spoof store-app token available again; resuming heartbeats");
                                seconds = 300; // heartbeat immediately with the recovered token
                                GameInfo = "Auto Spoofing";
                                continue;
                            }
                            StopAutoSpoof(run, "Auto Spoofing Stopped: heartbeat failed (auth/network)");
                            break;
                        }
                    }
                    if (!IsAutoRun(run) || SpoofingUpdate)
                        break;
                    // Elapsed timer in the achievements-page status: the user can see the spoof is
                    // actually alive between heartbeats instead of a static label. True run time
                    // (the stopwatch), NOT `seconds` -- that resets to 0 at every heartbeat.
                    GameInfo = $"Auto Spoofing - {watch.Elapsed:hh\\:mm\\:ss}";
                    await AutoSpoofDelayAsync(TimeSpan.FromSeconds(1), run.Token);
                    seconds++;
                }
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested)
            {
                // Manual takeover or a new auto run.
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[SPOOF] auto-spoof loop threw {ex.GetType().Name}: {ex.Message}");
                StopAutoSpoof(run, "Auto Spoofing Stopped: unexpected error");
            }
            finally
            {
                if (ReferenceEquals(_autoSpoofCts, run))
                {
                    _autoSpoofCts = null;
                    HomeViewModel.AutoSpoofedTitleID = "0";
                    if (HomeViewModel.SpoofingStatus == 2)
                    {
                        HomeViewModel.SpoofingStatus = 0;
                        GameInfo = "Auto Spoofing Stopped";
                    }
                    else if (HomeViewModel.SpoofingStatus == 1)
                    {
                        GameInfo = HomeViewModel.SpoofedTitleID == titleId
                            ? "Manually Spoofing" : "Spoofing Another Game";
                    }
                }
            }
        }

        private async Task LoadAchievements()
        {

            Achievements.Clear();
            DGAchievements.Clear();
            // clears unlocked achievements from dictionary
            _unlockedAchievements.Clear();
            if (!IsTitleIDValid)
                return;
            if (!IsSelectedGame360)
            {
                Unlockable = true;
                AchievementResponse = await _xboxRestAPI.Value.GetAchievementsForTitleAsync(HomeViewModel.XUIDOnly, TitleIDOverride);
                try
                {
                    if (AchievementResponse.achievements[0].progression.requirements.Any())
                    {
                        if (AchievementResponse.achievements[0].progression.requirements[0].id !=
                            StringConstants.ZeroUid)
                        {
                            Unlockable = false;
                        }
                        else
                        {
                            Unlockable = true;
                        }
                    }
                }
                catch
                {
                    _snackbarService.Show("Error: No Achievements", $"There were no achievements returned from the API", ControlAppearance.Danger,
                        new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                    return;
                }
                for (int i = 0; i < AchievementResponse.achievements.Count; i++)
                {
                    //absolutely fucking dogwater event based check
                    if (AchievementResponse.achievements[i].progression.requirements.Any())
                    {
                        if (AchievementResponse.achievements[i].progression.requirements[0].id !=
                            StringConstants.ZeroUid)
                        {
                            Unlockable = false;
                            IsEventBased = true;
                        }
                        else
                        {
                            Unlockable = true;
                            IsEventBased = false;
                        }
                    }
                    var rewardnameplaceholder = "";
                    var rewarddescriptionplaceholder = "";
                    var rewardvalueplaceholder = "";
                    var rewardtypeplaceholder = "";
                    var rewardmediaAssetplaceholder = "";
                    var rewardvalueTypeplaceholder = "";
                    try
                    {
                        rewardnameplaceholder = AchievementResponse.achievements[i].rewards[0].name;
                        rewarddescriptionplaceholder = AchievementResponse.achievements[i].rewards[0].description;
                        rewardvalueplaceholder = AchievementResponse.achievements[i].rewards[0].value;
                        rewardtypeplaceholder = AchievementResponse.achievements[i].rewards[0].type;
                        //rewardmediaAssetplaceholder = AchievementResponse.achievements[i].rewards[0].mediaAsset;
                        rewardvalueTypeplaceholder = AchievementResponse.achievements[i].rewards[0].valueType;
                    }
                    catch
                    {
                        rewardnameplaceholder = "N/A";
                        rewarddescriptionplaceholder = "N/A";
                        rewardvalueplaceholder = "N/A";
                        rewardtypeplaceholder = "N/A";
                        rewardmediaAssetplaceholder = "N/A";
                        rewardvalueTypeplaceholder = "N/A";
                    }

                    var mediaAsset = new MediaAsset
                    {
                        name = AchievementResponse.achievements[i].mediaAssets[0].name,
                        type = AchievementResponse.achievements[i].mediaAssets[0].type,
                        url = AchievementResponse.achievements[i].mediaAssets[0].url
                    };
                    var titleAssociation = new TitleAssociation
                    {
                        name = AchievementResponse.achievements[i].titleAssociations[0].name,
                        id = AchievementResponse.achievements[i].titleAssociations[0].id
                    };
                    var progression = new AchievementProgression
                    {
                        timeUnlocked = AchievementResponse.achievements[i].progression.timeUnlocked
                    };
                    var rewards = new AchievementRewards
                    {
                        name = rewardnameplaceholder,
                        description = rewarddescriptionplaceholder,
                        value = rewardvalueplaceholder,
                        type = rewardtypeplaceholder,
                        mediaAsset = mediaAsset,
                        valueType = rewardvalueTypeplaceholder
                    };


                    Achievements.Add(new OneCoreAchievementResponse()
                    {
                        id = AchievementResponse.achievements[i].id,
                        serviceConfigId = AchievementResponse.achievements[i].serviceConfigId,
                        name = AchievementResponse.achievements[i].name,
                        titleAssociations = new List<TitleAssociation>() { titleAssociation },
                        progressState = AchievementResponse.achievements[i].progressState,
                        progression = progression,
                        mediaAssets = new List<MediaAsset>() { mediaAsset },
                        platforms = AchievementResponse.achievements[i].platforms,
                        isSecret = AchievementResponse.achievements[i].isSecret,
                        description = AchievementResponse.achievements[i].description,
                        lockedDescription = AchievementResponse.achievements[i].lockedDescription,
                        productId = AchievementResponse.achievements[i].productId,
                        achievementType = AchievementResponse.achievements[i].achievementType,
                        participationType = AchievementResponse.achievements[i].participationType,
                        timeWindow = AchievementResponse.achievements[i].timeWindow,
                        rewards = new List<AchievementRewards>() { rewards },
                        estimatedTime = AchievementResponse.achievements[i].estimatedTime,
                        deeplink = AchievementResponse.achievements[i].deeplink,
                        isRevoked = AchievementResponse.achievements[i].isRevoked,
                        raritycurrentCategory = AchievementResponse.achievements[i].rarity.currentCategory,
                        raritycurrentPercentage = AchievementResponse.achievements[i].rarity.currentPercentage
                    }
                    );
                }
                foreach (var achievement in Achievements)
                {
                    var gamerscore = 0;
                    if (achievement.rewards[0].type == StringConstants.Gamerscore)
                    {
                        gamerscore = int.Parse(achievement.rewards[0].value);
                    }
                    DGAchievements.Add(new DGAchievement()
                    {
                        Index = Achievements.IndexOf(achievement),
                        ID = int.Parse(achievement.id),
                        Name = achievement.name,
                        Description = achievement.description,
                        IsSecret = achievement.isSecret,
                        DateUnlocked = DateTime.Parse(achievement.progression.timeUnlocked),
                        Gamerscore = gamerscore,
                        RarityPercentage = float.Parse(achievement.raritycurrentPercentage, CultureInfo.InvariantCulture),
                        RarityCategory = achievement.raritycurrentCategory,
                        ProgressState = achievement.progressState,
                        IsUnlockable = achievement.progressState != StringConstants.Achieved && Unlockable && !IsEventBased
                    });
                }
            }
            else
            {
                Unlockable = false;
                Xbox360AchievementResponse = await _xboxRestAPI.Value.GetAchievementsFor360TitleAsync(HomeViewModel.XUIDOnly, TitleIDOverride);
                if (Xbox360AchievementResponse?.achievements.Count == 0)
                {
                    IsSelectedGame360 = false;
                    LoadAchievements();
                    return;
                }
                //cut down version of the code to display minimal information about 360 achievements
                for (int i = 0; i < Xbox360AchievementResponse?.achievements.Count; i++)
                {
                    var rewards = new AchievementRewards
                    {
                        value = Xbox360AchievementResponse.achievements[i].gamerscore.ToString(),
                        valueType = "N/a"
                    };
                    var progression = new AchievementProgression
                    {
                        timeUnlocked = Xbox360AchievementResponse.achievements[i].timeUnlocked
                    };

                    Achievements.Add(new OneCoreAchievementResponse()
                    {
                        id = Xbox360AchievementResponse.achievements[i].id.ToString(),
                        name = Xbox360AchievementResponse.achievements[i].name,
                        isSecret = Xbox360AchievementResponse.achievements[i].isSecret,
                        description = Xbox360AchievementResponse.achievements[i].description,
                        rewards = new List<AchievementRewards>() { rewards },
                        raritycurrentCategory = Xbox360AchievementResponse.achievements[i].rarity.currentCategory,
                        raritycurrentPercentage = Xbox360AchievementResponse.achievements[i].rarity.currentPercentage,
                        progression = progression
                    }
                    );
                }
                foreach (var achievement in Achievements)
                {
                    var gamerscore = 0;
                    if (achievement.rewards[0].type == "Gamerscore")
                    {
                        gamerscore = int.Parse(achievement.rewards[0].value);
                    }
                    DGAchievements.Add(new DGAchievement()
                    {
                        Index = Achievements.IndexOf(achievement),
                        ID = int.Parse(achievement.id),
                        Name = achievement.name,
                        Description = achievement.description,
                        IsSecret = achievement.isSecret,
                        DateUnlocked = DateTime.Parse(achievement.progression.timeUnlocked),
                        Gamerscore = gamerscore,
                        RarityPercentage = float.Parse(achievement.raritycurrentPercentage, CultureInfo.InvariantCulture),
                        RarityCategory = achievement.raritycurrentCategory,
                        ProgressState = achievement.progressState,
                        IsUnlockable = achievement.progressState != StringConstants.Achieved && Unlockable
                    });
                }
            }

            if (IsSelectedGame360)
            {
                _snackbarService.Show("Warning: Unsupported Game", $"This tool does not/will not support Xbox 360 titles. To unlock 360 achievements, you can try https://www.wemod.com/horizon", ControlAppearance.Caution,
                    new SymbolIcon(SymbolRegular.Warning24), _snackbarDuration);
                IsUnlockAllEnabled = false;

                return;
            }

            if (IsEventBased)
            {
                //Event based logic
                string DataPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) + "\\XAU\\Events\\Data.json";
                if (!File.Exists(DataPath))
                {
                    DiagLog.Write("[EVENTS] Data.json missing at " + DataPath + "; events update has not completed on this machine");
                    _snackbarService.Show("Events Data Missing", "The events data has not been downloaded yet. Run the events update, then re-select the title.", ControlAppearance.Caution,
                        new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                    Unlockable = false;
                    IsUnlockAllEnabled = false;
                    CollectionViewSource.GetDefaultView(DGAchievements).Refresh();
                    return;
                }
                var data = JObject.Parse(File.ReadAllText(DataPath));
                JArray SupportedGamesJ = (JArray)data["SupportedTitleIDs"];
                List<int> SupportedGames = SupportedGamesJ.ToObject<List<int>>();
                if (SupportedGames.Contains(int.Parse(TitleIDOverride)))
                {
                    Unlockable = true;
                    EventsData = (dynamic)(JObject)data[TitleIDOverride];
                    foreach (var achievement in DGAchievements)
                    {
                        if (EventsData.Achievements.ContainsKey(achievement.ID.ToString()) && achievement.ProgressState != StringConstants.Achieved)
                        {
                            achievement.IsUnlockable = true;
                        }
                    }
                }
                CollectionViewSource.GetDefaultView(DGAchievements).Refresh();
            }



            if (!Unlockable)
            {
                _snackbarService.Show("Warning: Unsupported Game", $"This tool does not support this Event Based title", ControlAppearance.Caution,
                    new SymbolIcon(SymbolRegular.Warning24), _snackbarDuration);
            }
            else if (IsEventBased && EventsData.FullySupported == false)
            {
                _snackbarService.Show("Warning: Partially Unsupported Game", $"This tool does not fully support this title. Not all achievements are unlockable", ControlAppearance.Caution,
                                       new SymbolIcon(SymbolRegular.Warning24), _snackbarDuration);
            }

            if (HomeViewModel.Settings.UnlockAllEnabled && Unlockable && !IsEventBased)
                IsUnlockAllEnabled = Unlockable;
            else
                IsUnlockAllEnabled = false;
        }

        /// <summary>
        /// Unlocks the achievement at the specified index and updates its state after the asynchronous operation completes.
        /// Returning a <see cref="Task"/> lets callers await completion instead of starting the unlock as fire-and-forget work.
        /// For event request data, <see cref="CultureInfo.InvariantCulture"/> keeps floating-point values in the expected decimal format
        /// and the timestamp in a consistent format, regardless of the user's locale. It may appear to work without it on some locales,
        /// but a locale-specific decimal separator or date format can make the server parse the value incorrectly.
        /// </summary>
        /// <param name="AchievementIndex">Index of the achievement in <see cref="DGAchievements"/>.</param>
        /// <returns>A task that completes when the unlock attempt and its state updates finish.</returns>
        public async Task UnlockAchievement(int AchievementIndex)
        {
            if (!IsEventBased)
            {
                try
                {
                    await _xboxRestAPI.Value.UnlockTitleBasedAchievementAsync(AchievementResponse.achievements[0].serviceConfigId, AchievementResponse.achievements[0].titleAssociations[0].id, HomeViewModel.XUIDOnly, DGAchievements[AchievementIndex].ID.ToString(), HomeViewModel.Settings.FakeSignatureEnabled);

                    _snackbarService.Show("Achievement Unlocked", $"{DGAchievements[AchievementIndex].Name} has been unlocked",
                        ControlAppearance.Success, new SymbolIcon(SymbolRegular.Checkmark24), _snackbarDuration);
                    DGAchievements[AchievementIndex].IsUnlockable = false;
                    DGAchievements[AchievementIndex].ProgressState = StringConstants.Achieved;
                    DGAchievements[AchievementIndex].DateUnlocked = DateTime.Now;

                    // Add achievement to the dictionary. this will fix search & filter unlockable state
                    var unlockedAchievement = DGAchievements[AchievementIndex];
                    unlockedAchievement.IsUnlockable = false;
                    unlockedAchievement.ProgressState = StringConstants.Achieved;
                    unlockedAchievement.DateUnlocked = DateTime.Now;

                    if (!_unlockedAchievements.ContainsKey(unlockedAchievement.ID))
                    {
                        _unlockedAchievements.Add(unlockedAchievement.ID, unlockedAchievement);
                    }

                    CollectionViewSource.GetDefaultView(DGAchievements).Refresh();
                }
                catch (HttpRequestException ex)
                {
                    _snackbarService.Show("Error: Achievement Not Unlocked",
                        $"{DGAchievements[AchievementIndex].Name} was not unlocked", ControlAppearance.Danger,
                        new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                }
            }
            else
            {
                if (EventsToken == null || HomeViewModel.IsEventsTokenExpired())
                {
                    ContentDialogResult result = await _contentDialogService.ShowSimpleDialogAsync(
                        new SimpleContentDialogCreateOptions()
                        {
                            Title = EventsToken == null
                                ? "Error: You have not set an events token"
                                : "Error: Your events token has expired",
                            Content = EventsToken == null
                                ? "To unlock event based games you must supply an events token. You can set one up in Settings."
                                : "Your events token has expired and needs to be refreshed before unlocking.",
                            PrimaryButtonText = "Go to Settings",
                            CloseButtonText = "Close",
                        });

                    if (result == ContentDialogResult.Primary)
                        _navigationService.Navigate(typeof(SettingsPage));

                    return;
                }

                // A token captured from a running game is minted for that game's relying party.
                // The events endpoint accepts the envelope with HTTP 200 but the pipeline silently
                // drops it, so the unlock never saves. Block the fire instead of falsely reporting
                // success; the OAuth-session exchange (EventTokenExchange) mints the class that credits.
                if (HomeViewModel.ShouldBlockEventFire(HomeViewModel.CurrentEventsTokenClass))
                {
                    HomeViewModel.EventsLog("Event fire blocked: the current events token class is accepted by Xbox but silently dropped (never credited) -- mint an OAuthSession token instead.");
                    ContentDialogResult result = await _contentDialogService.ShowSimpleDialogAsync(
                        new SimpleContentDialogCreateOptions()
                        {
                            Title = "Error: This events token will not unlock achievements",
                            Content = "This token's class is accepted by Xbox but silently dropped (a game-capture or Gaming Services cache token), so the unlock will never save. " +
                                      "Sign in with your Microsoft account to mint an events token (Settings > events token).",
                            PrimaryButtonText = "Go to Settings",
                            CloseButtonText = "Close",
                        });

                    if (result == ContentDialogResult.Primary)
                        _navigationService.Navigate(typeof(SettingsPage));

                    return;
                }

                // TODO: move this over to the rest api?
                string templatePath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) + $"\\XAU\\Events\\{TitleIDOverride}.json";
                if (!File.Exists(templatePath))
                {
                    DiagLog.Write("[EVENTS] template missing: " + templatePath);
                    _snackbarService.Show("Events Data Missing", $"The event template for this title ({TitleIDOverride}.json) is missing. Run the events update, then re-select the title.", ControlAppearance.Caution,
                        new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                    return;
                }
                var requestbody = File.ReadAllText(templatePath);
                DateTime timestamp = DateTime.UtcNow;
                foreach (var i in EventsData.Achievements[DGAchievements[AchievementIndex].ID.ToString()])
                {
                    var ReplacementData = i.Value;
                    switch (ReplacementData.ReplacementType.ToString())
                    {
                        case "Replace":
                            {
                                requestbody = requestbody.Replace(ReplacementData.Target.ToString(), ReplacementData.Replacement.ToString());
                                break;
                            }
                        case "RangeInt":
                            {
                                int min = ReplacementData.Min;
                                int max = ReplacementData.Max;
                                Random random = new Random();
                                int randomint = random.Next(min, max);
                                requestbody = requestbody.Replace(ReplacementData.Target.ToString(), randomint.ToString());
                                break;
                            }
                        case "RangeFloat":
                            {
                                float min = ReplacementData.Min;
                                float max = ReplacementData.Max;
                                Random random = new Random();
                                float randomfloat = (float)random.NextDouble() * (max - min) + min;
                                requestbody = requestbody.Replace(ReplacementData.Target.ToString(), randomfloat.ToString(CultureInfo.InvariantCulture));
                                break;
                            }
                        case "StupidFuckingLDAPTimestamp":
                            {
                                long ldapTimestamp = DateTime.Now.ToFileTime();
                                requestbody = requestbody.Replace(ReplacementData.Target.ToString(), ldapTimestamp.ToString());
                                break;
                            }
                        default:
                            {
                                _snackbarService.Show("Error: Bad Achievement Data", "Something went wrong with the achievement data", ControlAppearance.Danger,
                                                                                  new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                                return;
                            }

                    }
                }
                requestbody = requestbody.Replace("REPLACETIME", timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture));
                requestbody = requestbody.Replace("REPLACESEQ", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
                requestbody = requestbody.Replace("REPLACEXUID", HomeViewModel.XUIDOnly);
                try
                {
                    requestbody = JObject.Parse(requestbody).ToString(Formatting.None);
                }
                catch (JsonReaderException ex)
                {
                    _snackbarService.Show("Error: Invalid Event Data", ex.Message, ControlAppearance.Danger,
                        new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                    return;
                }

                var bodyconverted = new StringContent(requestbody, Encoding.UTF8, "application/x-json-stream");
                try
                {
                    await _xboxRestAPI.Value.UnlockEventBasedAchievement(EventsToken, bodyconverted);

                    // HTTP 200 from the events endpoint means "accepted", not "unlocked": the
                    // pipeline can silently drop the envelope (200/acc:1, no crediting). Report a
                    // pending state and only claim success once the achievements API confirms it.
                    _snackbarService.Show("Sent - waiting for Xbox to process...",
                        $"{DGAchievements[AchievementIndex].Name} was sent to Xbox; checking if it credits...",
                        ControlAppearance.Info, new SymbolIcon(SymbolRegular.Info24), _snackbarDuration);

                    if (await WaitForEventCreditAsync(AchievementIndex))
                    {
                        _snackbarService.Show("Achievement Unlocked", $"{DGAchievements[AchievementIndex].Name} has been unlocked",
                            ControlAppearance.Success, new SymbolIcon(SymbolRegular.Checkmark24), _snackbarDuration);
                        DGAchievements[AchievementIndex].IsUnlockable = false;
                        DGAchievements[AchievementIndex].ProgressState = "Achieved";
                        DGAchievements[AchievementIndex].DateUnlocked = DateTime.Now;
                        CollectionViewSource.GetDefaultView(DGAchievements).Refresh();
                    }
                    else
                    {
                        _snackbarService.Show("Sent but not credited - see log",
                            $"{DGAchievements[AchievementIndex].Name} was accepted by Xbox but did not credit yet. See Documents\\XAU\\events_debug.log.",
                            ControlAppearance.Caution, new SymbolIcon(SymbolRegular.Warning24), _snackbarDuration);
                    }
                }
                catch
                {
                    _snackbarService.Show("Error: Achievement Not Unlocked",
                        $"{DGAchievements[AchievementIndex].Name} was not unlocked", ControlAppearance.Danger,
                        new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                }

            }

        }

        private static readonly TimeSpan EventCreditPollInterval = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan EventCreditMaxWait = TimeSpan.FromSeconds(90);

        /// <summary>
        /// Polls the achievements API for the target achievement so an event-based fire is only
        /// reported as unlocked once Xbox has actually credited it (the events endpoint returns
        /// 200 even when it silently drops the envelope).
        /// </summary>
        private async Task<bool> WaitForEventCreditAsync(int AchievementIndex)
        {
            var achievement = DGAchievements[AchievementIndex];
            var deadline = DateTime.UtcNow + EventCreditMaxWait;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(EventCreditPollInterval);
                try
                {
                    var response = await _xboxRestAPI.Value.GetAchievementsForTitleAsync(HomeViewModel.XUIDOnly, TitleIDOverride);
                    var match = response?.achievements?.FirstOrDefault(a => a.id == achievement.ID.ToString());
                    if (match != null && string.Equals(match.progressState, StringConstants.Achieved, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (Exception ex)
                {
                    HomeViewModel.EventsLog($"Credit poll failed ({ex.GetType().Name}: {ex.Message}); retrying.");
                }
            }
            return false;
        }

        [RelayCommand]
        public async Task UnlockAll()
        {
            var lockedAchievementIds = Achievements.Where(o => o.progressState != StringConstants.Achieved).Select(o => o.id).ToList();
            try
            {
                await _xboxRestAPI.Value.UnlockTitleBasedAchievementsAsync(serviceConfigId: AchievementResponse.achievements[0].serviceConfigId,
                    titleId: AchievementResponse.achievements[0].titleAssociations[0].id, xuid: HomeViewModel.XUIDOnly, achievementIds: lockedAchievementIds, useFakeSignature: HomeViewModel.Settings.FakeSignatureEnabled);

                _snackbarService.Show("All Achievements Unlocked", $"All Achievements for this game have been unlocked",
                    ControlAppearance.Success, new SymbolIcon(SymbolRegular.Checkmark24), _snackbarDuration);
                var unlocktime = DateTime.Now;
                foreach (DGAchievement achievement in DGAchievements)
                {

                    if (achievement.ProgressState != StringConstants.Achieved)
                    {
                        achievement.IsUnlockable = false;
                        achievement.ProgressState = StringConstants.Achieved;
                        achievement.DateUnlocked = unlocktime;
                    }
                }
                CollectionViewSource.GetDefaultView(DGAchievements).Refresh();
            }
            catch (HttpRequestException hre)
            {
                _snackbarService.Show("Error: Achievements Not Unlocked",
                                        $"{hre.Message}", ControlAppearance.Danger,
                                        new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
            }
        }

        [RelayCommand]
        public async Task RefreshAchievements()
        {
            // clears unlocked achievements from dictionary
            _unlockedAchievements.Clear();

            await LoadGameInfo();
            await LoadAchievements();
            NewGame = false;
            if (HomeViewModel.Settings.AutoSpooferEnabled)
                SpoofGame();
        }

        public async Task<bool> RefreshAchievementsForAutoUnlockerAsync()
        {
            await LoadAchievements();
            return DGAchievements.Count > 0;
        }

        [RelayCommand]
        public async Task SearchAndFilterAchievements()
        {
            try
            {
                if (IsEventBased)
                {
                    string DataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU", "Events", "Data.json");
                    var data = JObject.Parse(File.ReadAllText(DataPath));
                    JArray SupportedGamesJ = (JArray)data["SupportedTitleIDs"];
                    List<int> SupportedGames = SupportedGamesJ.ToObject<List<int>>();
                    if (SupportedGames.Contains(int.Parse(TitleIDOverride)))
                    {
                        Unlockable = true;
                        EventsData = (dynamic)data[TitleIDOverride];
                    }
                }

                CollectionViewSource.GetDefaultView(DGAchievements).Refresh();

                if (string.IsNullOrWhiteSpace(SearchText) && !IsFiltered)
                {
                    _snackbarService.Show("Error", $"Please Enter Query Text", ControlAppearance.Danger, new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                    return;
                }

                DGAchievements.Clear();

                if (string.IsNullOrWhiteSpace(SearchText) && IsFiltered)
                {
                    foreach (var achievement in Achievements)
                    {
                        var gamerscore = 0;
                        if (achievement.rewards[0].type == StringConstants.Gamerscore)
                        {
                            gamerscore = int.Parse(achievement.rewards[0].value);
                        }

                        var dgAchievement = new DGAchievement()
                        {
                            Index = DGAchievements.Count,
                            ID = int.Parse(achievement.id),
                            Name = achievement.name,
                            Description = achievement.description,
                            IsSecret = achievement.isSecret,
                            DateUnlocked = DateTime.Parse(achievement.progression.timeUnlocked),
                            Gamerscore = gamerscore,
                            RarityPercentage = float.Parse(achievement.raritycurrentPercentage, CultureInfo.InvariantCulture),
                            RarityCategory = achievement.raritycurrentCategory,
                            ProgressState = achievement.progressState,
                            IsUnlockable = achievement.progressState != StringConstants.Achieved && Unlockable && !IsEventBased
                        };

                        // Override with the state from _unlockedAchievements dictionary if it exists.
                        if (_unlockedAchievements.ContainsKey(dgAchievement.ID))
                        {
                            var unlocked = _unlockedAchievements[dgAchievement.ID];
                            dgAchievement.IsUnlockable = unlocked.IsUnlockable;
                            dgAchievement.ProgressState = unlocked.ProgressState;
                            dgAchievement.DateUnlocked = unlocked.DateUnlocked;
                        }

                        DGAchievements.Add(dgAchievement);
                    }

                    if (IsEventBased && Unlockable)
                    {
                        foreach (var achievement in DGAchievements)
                        {
                            if (EventsData.Achievements.ContainsKey(achievement.ID.ToString()) && achievement.ProgressState != StringConstants.Achieved)
                            {
                                achievement.IsUnlockable = true;
                            }
                        }
                        CollectionViewSource.GetDefaultView(DGAchievements).Refresh();
                    }
                    IsFiltered = false;
                    return;
                }

                bool achievementsFound = false;

                foreach (var achievement in Achievements)
                {
                    if (achievement.name.Contains(SearchText, StringComparison.OrdinalIgnoreCase) || achievement.description.Contains(SearchText, StringComparison.OrdinalIgnoreCase))
                    {
                        var gamerscore = 0;
                        if (achievement.rewards[0].type == StringConstants.Gamerscore)
                        {
                            gamerscore = int.Parse(achievement.rewards[0].value);
                        }

                        var dgAchievement = new DGAchievement()
                        {
                            Index = DGAchievements.Count,
                            ID = int.Parse(achievement.id),
                            Name = achievement.name,
                            Description = achievement.description,
                            IsSecret = achievement.isSecret,
                            DateUnlocked = DateTime.Parse(achievement.progression.timeUnlocked),
                            Gamerscore = gamerscore,
                            RarityPercentage = float.Parse(achievement.raritycurrentPercentage, CultureInfo.InvariantCulture),
                            RarityCategory = achievement.raritycurrentCategory,
                            ProgressState = achievement.progressState,
                            IsUnlockable = achievement.progressState != StringConstants.Achieved && Unlockable && !IsEventBased
                        };

                        // Override with the state from _unlockedAchievements dictionary if it exists.
                        if (_unlockedAchievements.ContainsKey(dgAchievement.ID))
                        {
                            var unlockedAchievement = _unlockedAchievements[dgAchievement.ID];
                            dgAchievement.IsUnlockable = unlockedAchievement.IsUnlockable;
                            dgAchievement.ProgressState = unlockedAchievement.ProgressState;
                            dgAchievement.DateUnlocked = unlockedAchievement.DateUnlocked;
                        }

                        DGAchievements.Add(dgAchievement);
                        achievementsFound = true;
                    }
                }

                if (!achievementsFound)
                {
                    _snackbarService.Show("Error", $"No Achievements Found", ControlAppearance.Danger, new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                }

                if (IsEventBased && Unlockable)
                {
                    foreach (var achievement in DGAchievements)
                    {
                        if (EventsData.Achievements.ContainsKey(achievement.ID.ToString()) && achievement.ProgressState != StringConstants.Achieved)
                        {
                            achievement.IsUnlockable = true;
                        }
                    }
                    CollectionViewSource.GetDefaultView(DGAchievements).Refresh();
                }

                IsFiltered = true;
            }
            catch (Exception ex)
            {
                // Log exception (ex) if necessary
                _snackbarService.Show("Error", "An error occurred while searching. Please try again.", ControlAppearance.Danger, new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
            }

            await Task.CompletedTask;
        }
    }
}
