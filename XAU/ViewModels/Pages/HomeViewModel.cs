using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using XAU.Util.Etw;
using XAU.Util.Logging;
using XAU.Util.Diagnostics;
using XAU.Services.Spoofer;
using System.Windows.Media;
using Wpf.Ui.Controls;
using System.Net.Http;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using System.Net;
using System.Collections.ObjectModel;
using System.IO.Compression;
using Wpf.Ui.Common;
using Wpf.Ui.Contracts;
using XboxAuthNet.OAuth;
using XboxAuthNet.OAuth.CodeFlow;
using XboxAuthNet.XboxLive;
using XboxAuthNet.XboxLive.Requests;
using XboxAuthNet.XboxLive.Responses;

namespace XAU.ViewModels.Pages
{
    public partial class ImageItem : ObservableObject
    {
        [ObservableProperty]
        private string _imageUrl;
    }

    public partial class HomeViewModel : ObservableObject, INavigationAware
    {
        public static string ToolVersion = "26.12.27.1";
        public static string EventsVersion = "1.0";

        //attach vars
        [ObservableProperty] private string _attached = "Not Attached";
        [ObservableProperty] private Brush _attachedColor = new SolidColorBrush(Colors.Red);
        [ObservableProperty] private string _loggedIn = "Not Logged In";
        [ObservableProperty] private Brush _loggedInColor = new SolidColorBrush(Colors.Red);

        //profile vars
        [ObservableProperty] private string? _gamerPic = "pack://application:,,,/Assets/cirno.png";
        [ObservableProperty] private string? _gamerTag = "Gamertag: Unknown   ";
        [ObservableProperty] private string? _xuid = "XUID: Unknown";
        [ObservableProperty] private string? _gamerScore = "Gamerscore: Unknown";
        [ObservableProperty] private string? _profileRep = "Reputation: Unknown";
        [ObservableProperty] private string? _accountTier = "Tier: Unknown";
        [ObservableProperty] private string? _currentlyPlaying = "Currently Playing: Unknown";
        [ObservableProperty] private string? _activeDevice = "Active Device: Unknown";
        [ObservableProperty] private string? _isVerified = "Verified: Unknown";
        [ObservableProperty] private string? _location = "Location: Unknown";
        [ObservableProperty] private string? _tenure = "Tenure: Unknown";
        [ObservableProperty] private string? _following = "Following: Unknown";
        [ObservableProperty] private string? _followers = "Followers: Unknown";
        [ObservableProperty] private string? _gamepass = "Gamepass: Unknown";
        [ObservableProperty] private string? _bio = "Bio: Unknown";
        [ObservableProperty] private string _loginText = "Login";
        [ObservableProperty] public static bool _isLoggedIn = false;
        [ObservableProperty] public static bool _updateAvaliable = false;
        [ObservableProperty] private ObservableCollection<ImageItem> _watermarks = new ObservableCollection<ImageItem>();

        private readonly Lazy<XboxRestAPI> _xboxRestAPI;
        private readonly Lazy<GithubRestApi> _gitHubRestAPI = new Lazy<GithubRestApi>();

        public static int SpoofingStatus = 0; //0 = NotSpoofing, 1 = Spoofing, 2 = AutoSpoofing
        public static string SpoofedTitleID = "0";
        public static string AutoSpoofedTitleID = "0";

        //SnackBar
        public HomeViewModel(ISnackbarService snackbarService, IContentDialogService contentDialogService)
        {
            // Singleton in DI (App.xaml.cs) -- publish the one instance so background consumers
            // (heartbeat loops, HTTP-server routes) can reach instance methods like auth recovery.
            Instance = this;
            _snackbarService = snackbarService;
            _contentDialogService = contentDialogService;

            // Assume XAUTH and System Language are set by the time this is actually instantiated
            _xboxRestAPI = new Lazy<XboxRestAPI>(() => new XboxRestAPI(XAUTH));
        }
        private readonly ISnackbarService _snackbarService;
        private TimeSpan _snackbarDuration = TimeSpan.FromSeconds(2);
        private readonly IContentDialogService _contentDialogService;

        [RelayCommand]
        private void RefreshProfile()
        {
            GrabProfile(force: true);
        }

        [RelayCommand]
        private void OpenXboxStatusPage()
        {
            try
            {
                var p = new Process();
                p.StartInfo = new ProcessStartInfo
                {
                    UseShellExecute = true,
                    FileName = "https://support.xbox.com/en-US/xbox-live-status"
                };
                p.Start();
            }
            catch (Exception ex)
            {
                EventsLog($"[XBLSTATUS] could not open status page: {ex.GetType().Name}: {ex.Message}");
            }
        }

        public BackgroundWorker XauthWorker = new BackgroundWorker();
        public BackgroundWorker EventsTokenWorker = new BackgroundWorker();
        bool GrabbedProfile = false;
        bool _grabProfileInFlight = false;
        public static bool XAUTHTested = false;
        public static string XAUTH = "";
        public static string XUIDOnly;
        public static bool InitComplete = false;

        // The single DI-registered HomeViewModel instance (see ctor). Static state like XAUTH lives
        // on this class; instance entry points (TryRecoverAuthAsync) are reached through this.
        public static HomeViewModel? Instance;

        // How often the logged-in probe re-validates a HELD token. Without this an OAuth/SISU XBL3.0
        // token that expires hours into a session is never detected: TestXAUTH used to run only while
        // signed OUT, so the first sign of expiry was every other API call 401-ing at once.
        private static readonly TimeSpan LoggedInProbeInterval = TimeSpan.FromMinutes(15);

        // Re-test cadence: the test gets its own bounded re-arm clock plus an in-flight lock -- at most
        // one attempt per interval, no overlap, and it keeps retrying the token we hold so a token that
        // merely wasn't ready yet (fresh launch) still logs in.
        private static DateTime _lastXauthTestUtc = DateTime.MinValue;
        private bool _xauthTestInFlight = false;
        private readonly object _authStateLock = new object();
        private int _authGeneration;
        private CancellationTokenSource _eventsCaptureCts = new CancellationTokenSource();

        private bool IsCurrentAuthGeneration(int generation) =>
            Volatile.Read(ref _authGeneration) == generation;

        private bool _isInitialized = false;
        private bool _isInitializing = false;
        string SettingsFilePath = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU"), "settings.json");
        string EventsMetaFilePath = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU"), "Events", "meta.json");
        string AuthFilePath = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU"), "auth.json");
        public CodeFlowAuthenticator oauth;
        public XboxAuthClient xboxAuthClient;
        public XboxSignedClient xboxSignedClient;

        public async void OnNavigatedTo()
        {
            // InitializeViewModel awaits network calls (update checks) before it flips
            // _isInitialized, so a quick navigate-away-and-back could re-enter it and call
            // XauthWorker.RunWorkerAsync() a second time -> "BackgroundWorker is currently
            // busy". Gate on an in-progress flag as well, not just the completed flag.
            if (!ShouldBeginInitialization(_isInitialized, _isInitializing))
                return;

            _isInitializing = true;
            try
            {
                await InitializeViewModel();
            }
            finally
            {
                _isInitializing = false;
            }
        }
        public void OnNavigatedFrom() { }

        /// <summary>
        /// True only when InitializeViewModel should run: it has neither completed nor is
        /// already in progress. Prevents re-entrant navigation from double-running init
        /// (which used to double-start the BackgroundWorkers and crash).
        /// </summary>
        public static bool ShouldBeginInitialization(bool initialized, bool initializing)
            => !initialized && !initializing;

        /// <summary>
        /// True when a BackgroundWorker may be (re)started. Starting an already-busy worker
        /// throws InvalidOperationException; this guard (plus the catch in StartWorker) keeps
        /// the "currently busy" crash from reaching the unhandled-exception dialog.
        /// </summary>
        public static bool ShouldStartWorker(bool isBusy) => !isBusy;

        private void StartWorker(BackgroundWorker worker)
        {
            if (!ShouldStartWorker(worker.IsBusy))
                return;
            try
            {
                worker.RunWorkerAsync();
            }
            catch (InvalidOperationException)
            {
                // Worker was started on another thread between the IsBusy check and the call.
            }
        }

        #region Update
        private async Task CheckForToolUpdates()
        {
            if (ToolVersion == "EmptyDevToolVersion")
                return;

            if (ToolVersion.Contains("DEV"))
            {
                var jsonResponse = await _gitHubRestAPI.Value.GetDevToolVersionAsync();

                // Same semantic compare as the stable branch: only prompt when the Pre-Release build
                // is strictly NEWER than the running DEV build, never offer a downgrade.
                var latestDevTag = "DEV-" + jsonResponse.LatestBuildVersion?.ToString();
                System.Version devReleaseVersion = null;
                System.Version.TryParse(jsonResponse.LatestBuildVersion?.ToString(), out devReleaseVersion);
                System.Version devLocalVersion = null;
                System.Version.TryParse(ToolVersion.Replace("DEV-", ""), out devLocalVersion);
                // Prompt only when the Pre-Release build is strictly NEWER. If the local DEV version
                // can't be parsed, fall back to plain inequality (original behavior).
                if (devReleaseVersion != null && devLocalVersion != null
                        ? devReleaseVersion > devLocalVersion
                        : latestDevTag != ToolVersion)
                {
                    var result = await _contentDialogService.ShowSimpleDialogAsync(
                        new SimpleContentDialogCreateOptions()
                        {
                            Title = $"Version {jsonResponse.LatestBuildVersion.ToString()} available to download",
                            Content = "Would you like to update to this version?",
                            PrimaryButtonText = "Update",
                            CloseButtonText = "Cancel"
                        }
                    );
                    if (result == ContentDialogResult.Primary)
                    {
                        _snackbarService.Show("Downloading update...", "Please wait", ControlAppearance.Info, new SymbolIcon(SymbolRegular.Checkmark24), _snackbarDuration);
                        string sourceFile = jsonResponse.DownloadURL.ToString();
                        string destFile = @"XAU-new.exe";
                        var fileDownloader = new FileDownloader();
                        await fileDownloader.DownloadFileAsync(new Uri(sourceFile).ToString(), destFile, UpdateTool);
                    }
                }
            }
            else
            {
                var jsonResponse = await _gitHubRestAPI.Value.GetReleaseVersionAsync();

                if (jsonResponse.Count == 0)
                    return;

                // Semantic compare: only prompt when the release is strictly NEWER than the running
                // build. A plain string inequality also fires when the local build is newer than the
                // latest release (dev builds bumping past 26.11.10), offering a bogus downgrade.
                var latestTag = jsonResponse[0].tag_name.ToString();
                System.Version releaseVersion = null;
                System.Version.TryParse(latestTag, out releaseVersion);
                System.Version localVersion = null;
                System.Version.TryParse(ToolVersion, out localVersion);
                // Unparseable release tag (or, defensively, local version) -> do not prompt.
                if (releaseVersion == null || (localVersion != null && releaseVersion > localVersion))
                {
                    var result = await _contentDialogService.ShowSimpleDialogAsync(
                        new SimpleContentDialogCreateOptions()
                        {
                            Title = $"Version {jsonResponse[0].tag_name.ToString()} available to download",
                            Content = "Would you like to update to this version?",
                            PrimaryButtonText = "Update",
                            CloseButtonText = "Cancel"
                        }
                    );
                    if (result == ContentDialogResult.Primary)
                    {
                        _snackbarService.Show("Downloading update...", "Please wait", ControlAppearance.Info, new SymbolIcon(SymbolRegular.Checkmark24), _snackbarDuration);
                        string sourceFile = jsonResponse[0].assets[0].browser_download_url.ToString();
                        string destFile = @"XAU-new.exe";
                        var fileDownloader = new FileDownloader();
                        await fileDownloader.DownloadFileAsync(sourceFile, destFile, UpdateTool);
                    }
                }
            }

        }
        private async void CheckForEventUpdates()
        {
            try
            {
                if (EventsVersion == "EmptyDevEventsVersion")
                    return;
                var response = await _gitHubRestAPI.Value.CheckForEventUpdatesAsync();
                var EventsTimestamp = 0;
                if (File.Exists(EventsMetaFilePath))
                {
                    var metaJson = File.ReadAllText(EventsMetaFilePath);
                    var meta = JsonConvert.DeserializeObject<EventsUpdateResponse>(metaJson);
                    EventsTimestamp = meta.Timestamp;
                }

                if (response.Timestamp > EventsTimestamp && response.DataVersion == EventsVersion)
                {
                    _snackbarService.Show("Downloading Events Update...", "Please wait", ControlAppearance.Info, new SymbolIcon(SymbolRegular.Checkmark24), _snackbarDuration);
                    DiagLog.Write($"[EVENTS] update check: local ts={EventsTimestamp} < remote ts={response.Timestamp}; downloading");
                    UpdateEvents();
                }
                else
                {
                    DiagLog.Write($"[EVENTS] update check: local ts={EventsTimestamp}, remote ts={response.Timestamp}, remote version={response.DataVersion} (local {EventsVersion}) -- no download");
                }
            }
            catch (Exception ex)
            {
                _snackbarService.Show("Events Update Check Failed", $"Could not check for event updates: {ex.Message}",
                    ControlAppearance.Caution, new SymbolIcon(SymbolRegular.Warning24), _snackbarDuration);
            }
        }

        private void UpdateTool(object sender, AsyncCompletedEventArgs e)
        {
            var path = Environment.ProcessPath.ToString();
            string[] splitpath = path.Split("\\");
            using (StreamWriter writer = new StreamWriter("XAU-Updater.bat"))
            {
                writer.WriteLine("@echo off");
                writer.WriteLine("timeout 1 > nul");
                writer.WriteLine("del \"" + Environment.ProcessPath + "\" ");
                writer.WriteLine("del \"" + splitpath[splitpath.Count() - 1] + "\" ");
                writer.WriteLine("ren XAU-new.exe \"" + splitpath[splitpath.Count() - 1] + "\" ");
                writer.WriteLine("start \"\" " + "\"" + splitpath[splitpath.Count() - 1] + "\"");
                writer.WriteLine("goto 2 > nul & del \"%~f0\"");
            }
            Process proc = new Process();
            proc.StartInfo.FileName = "XAU-Updater.bat";
            proc.StartInfo.WorkingDirectory = Environment.CurrentDirectory;
            proc.Start();
            Environment.Exit(0);
        }

        private async void UpdateEvents()
        {
            try
            {
                string XAUPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU");
                string eventsFolderPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU", "Events");

                // Stage both downloads to temp paths first and validate the zip BEFORE moving
                // anything: a failed or corrupt download must leave the current events set in
                // place (a failed download used to strand the folder empty and crash the next
                // unlock with a missing-Data.json error).
                string stagedZipPath = Path.Combine(XAUPath, "Events.staging.zip");
                string stagedMetaPath = Path.Combine(XAUPath, "meta.staging.json");
                try { File.Delete(stagedZipPath); } catch { }
                try { File.Delete(stagedMetaPath); } catch { }

                using (var client = new FileDownloader())
                {
                    await client.DownloadFileAsync(EventsUrls.Zip, stagedZipPath);
                }
                DiagLog.Write($"[EVENTS] update: Events.zip downloaded ({new FileInfo(stagedZipPath).Length} bytes); validating");
                EventsUpdateService.ValidateZip(stagedZipPath);

                using (var client = new FileDownloader())
                {
                    await client.DownloadFileAsync(EventsUrls.MetaUrl, stagedMetaPath);
                }

                EventsUpdateService.SwapEventsFolder(eventsFolderPath, XAUPath, stagedZipPath, stagedMetaPath);
                File.Delete(stagedZipPath);
                DiagLog.Write("[EVENTS] update complete: Events data + meta.json written");
                _snackbarService.Show("Events Update Complete", "Events have been updated to the latest version.", ControlAppearance.Success, new SymbolIcon(SymbolRegular.Checkmark24), _snackbarDuration);
            }
            catch (Exception ex)
            {
                // async void: without this handler a failed events download crashes the app
                // (it used to surface as the global error dialog on every launch).
                DiagLog.Write($"[EVENTS] update FAILED: {ex.GetType().Name}: {ex.Message}");
                _snackbarService.Show("Events Update Failed", $"{ex.GetType().Name}: {ex.Message}", ControlAppearance.Danger, new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
            }
        }

        private async void CheckForXboxGamesDatabaseUpdate()
        {
            try
            {
                var fileInfo = await _gitHubRestAPI.Value.GetXboxGamesDatabaseInfoAsync();
                if (fileInfo == null)
                {
                    _snackbarService.Show("Error", "Could not check for database updates.", ControlAppearance.Danger, new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                    return;
                }

                string titleSearchPath = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU"), "TitleSearch");
                string shaFilePath = Path.Combine(titleSearchPath, "xbox_games_sha.txt");
                string dbFilePath = Path.Combine(titleSearchPath, "xbox_games.db");

                Directory.CreateDirectory(titleSearchPath);

                string currentSha = string.Empty;
                try
                {
                    if (File.Exists(shaFilePath))
                    {
                        currentSha = (await File.ReadAllTextAsync(shaFilePath)).Trim();
                    }
                }
                catch { }

                if (string.IsNullOrEmpty(currentSha) || !currentSha.Equals(fileInfo.Sha, StringComparison.OrdinalIgnoreCase))
                {
                    _snackbarService.Show("Database Update", "New Xbox games database available. Downloading...", ControlAppearance.Info, new SymbolIcon(SymbolRegular.Checkmark24), _snackbarDuration);

                    using var client = new HttpClient();
                    var response = await client.GetAsync(fileInfo.DownloadUrl);
                    response.EnsureSuccessStatusCode();

                    var content = await response.Content.ReadAsByteArrayAsync();

                    await File.WriteAllBytesAsync(dbFilePath, content);

                    try
                    {
                        await File.WriteAllTextAsync(shaFilePath, fileInfo.Sha);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Failed to store database SHA: {ex.Message}");
                    }

                    _snackbarService.Show("Success", "Xbox games database updated successfully!", ControlAppearance.Success, new SymbolIcon(SymbolRegular.Checkmark24), _snackbarDuration);
                }
                else
                {
                    Console.WriteLine("Xbox games database is up to date.");
                }
            }
            catch (Exception ex)
            {
                _snackbarService.Show("Error", $"Database update check failed: {ex.Message}", ControlAppearance.Danger, new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
            }
        }

        #endregion

        private async Task InitializeViewModel()
        {
            try
            {
                await CheckForToolUpdates();
            }
            catch (Exception ex)
            {
                _snackbarService.Show("Update Check Failed", $"Could not check for updates: {ex.Message}",
                    ControlAppearance.Caution, new SymbolIcon(SymbolRegular.Warning24), _snackbarDuration);
            }
            XauthWorker.DoWork += XauthWorker_DoWork;
            XauthWorker.ProgressChanged += XauthWorker_ProgressChanged;
            XauthWorker.RunWorkerCompleted += XauthWorker_RunWorkerCompleted;
            XauthWorker.WorkerReportsProgress = true;
            StartWorker(XauthWorker);
            EventsTokenWorker.DoWork += EventsTokenWorker_DoWork;
            if (!File.Exists(SettingsFilePath))
            {
                if (!Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        "XAU")))
                {
                    Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU"));
                }

                if (!Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        "XAU\\Events")))
                {
                    Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU\\Events"));
                }
                var defaultSettings = new XAUSettings
                {
                    SettingsVersion = "2",
                    ToolVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(),
                    UnlockAllEnabled = false,
                    AutoSpooferEnabled = false,
                    AutoLaunchXboxAppEnabled = false,
                    FakeSignatureEnabled = false,
                    RegionOverride = false,
                    UseAcrylic = false,
                    PrivacyMode = false,
                    OAuthLogin = false
                };
                string defaultSettingsJson = JsonConvert.SerializeObject(defaultSettings, Formatting.Indented);
                using (var file = new StreamWriter(SettingsFilePath))
                {
                    file.Write(defaultSettingsJson);
                }
                // OAuth-only: even a fresh install should run the login path. Without a saved
                // session it opens the interactive sign-in instead of silently doing nothing
                // while the old memory-scanner path (removed) used to fetch a token.
                _ = OAuthLogin();
            }
            ResetStaleDocumentsForVersionChange();
            CheckForEventUpdates();
            CheckForXboxGamesDatabaseUpdate();
            LoadSettings();
            LogStartupEnvironment();
            // OAuth-only: OAuthLogin() restores the saved session silently and only opens the
            // interactive login when there is no valid saved session. The memory-scanner fallback
            // that used to serve OAuthLogin=false users is gone, so there is no token without it.
            _ = OAuthLogin();
            _isInitialized = true;
            if (Settings.AutoLaunchXboxAppEnabled && XboxAppPid() == 0)
            {
                var p = new Process();
                var startInfo = new ProcessStartInfo
                {
                    UseShellExecute = true,
                    FileName = @"shell:appsFolder\Microsoft.GamingApp_8wekyb3d8bbwe!Microsoft.Xbox.App"
                };

                if (Settings.LaunchHidden)
                {
                    startInfo.WindowStyle = ProcessWindowStyle.Hidden;
                }
                p.StartInfo = startInfo;
                p.Start();
            }
        }

        public async Task<bool> IsCurrentlyPlayingTitleAsync(string titleId)
        {
            if (string.IsNullOrWhiteSpace(XUIDOnly))
                return false;

            var profile = await _xboxRestAPI.Value.GetProfileAsync(XUIDOnly);

            var presence = profile?.People?
                .FirstOrDefault()?
                .PresenceDetails;

            return presence?.Any(p =>
                string.Equals(
                    p?.TitleId,
                    titleId,
                    StringComparison.OrdinalIgnoreCase
                )) == true;
        }

        #region Xauth
        // The Xbox app (2612.x) runs as XboxPcAppFT.exe. Only used for the Auto-launch toggle and
        // the status text -- tokens are never taken from the app's process memory.
        private static int XboxAppPid()
        {
            foreach (var name in new[] { ProcessNames.XboxPcApp, ProcessNames.XboxPcAppFt })
            {
                foreach (var proc in Process.GetProcessesByName(name))
                    return proc.Id;
            }
            return 0;
        }

        /// <summary>
        /// File version of the installed/running Xbox app, read from its process's exe. Logged
        /// next to spoof/token diagnostics so version-specific behaviours (token shapes, 403
        /// gating) can be correlated with the user's app build in a support trace. Returns an
        /// empty string when the app is not running or the path cannot be read.
        /// </summary>
        public static string XboxAppVersion()
        {
            try
            {
                foreach (var name in new[] { ProcessNames.XboxPcApp, ProcessNames.XboxPcAppFt })
                {
                    foreach (var proc in Process.GetProcessesByName(name))
                    {
                        string? exePath;
                        try { exePath = proc.MainModule?.FileName; }
                        finally { proc.Dispose(); }
                        if (string.IsNullOrEmpty(exePath))
                            continue;
                        return FileVersionInfo.GetVersionInfo(exePath).FileVersion ?? "";
                    }
                }
            }
            catch { }
            return "";
        }

        private static string? _xboxAppStoreVersionCache;

        /// <summary>
        /// Store package version of the Xbox app (Get-AppxPackage), which can differ from the
        /// exe file version. Shells out to PowerShell once and caches the answer; safe to call
        /// repeatedly. "not installed" / "unknown" on failure -- never an exception.
        /// </summary>
        public static async Task<string> QueryXboxAppStoreVersionAsync()
        {
            if (_xboxAppStoreVersionCache != null)
                return _xboxAppStoreVersionCache;
            try
            {
                var startInfo = new ProcessStartInfo(
                    "powershell",
                    "-NoProfile -NonInteractive -Command (Get-AppxPackage Microsoft.GamingApp -ErrorAction SilentlyContinue).Version")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using var process = Process.Start(startInfo);
                if (process != null)
                {
                    string output = await process.StandardOutput.ReadToEndAsync();
                    if (!process.WaitForExit(15000))
                        process.Kill();
                    string version = output.Trim();
                    _xboxAppStoreVersionCache = string.IsNullOrEmpty(version) ? "not installed" : version;
                }
                else
                {
                    _xboxAppStoreVersionCache = "unknown";
                }
            }
            catch
            {
                _xboxAppStoreVersionCache = "unknown";
            }
            return _xboxAppStoreVersionCache;
        }

        /// <summary>
        /// Cache peek for contexts that must not spawn PowerShell (e.g. the error dialog):
        /// returns the already-queried Store package version, or null when the background
        /// startup query has not completed yet.
        /// </summary>
        public static string? PeekXboxAppStoreVersion() => _xboxAppStoreVersionCache;

        /// <summary>
        /// Writes the support-trace environment block to the diagnostics log: tool and assembly
        /// versions, .NET runtime, OS build, elevation, process bitness, install path, and the
        /// running Xbox app's exe version (Store package version follows asynchronously). No
        /// account data is included -- versions and paths only.
        /// </summary>
        private void LogStartupEnvironment()
        {
            try
            {
                string assemblyVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "";
                bool elevated = false;
                try
                {
                    elevated = new System.Security.Principal.WindowsPrincipal(
                        System.Security.Principal.WindowsIdentity.GetCurrent())
                        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
                catch { }

                string appVersion = XboxAppVersion();
                DiagLog.Write($"[STARTUP] tool {ToolVersion}; assembly {assemblyVersion}; .net {Environment.Version}; " +
                    $"os {Environment.OSVersion.VersionString}; admin {elevated}; x64 {Environment.Is64BitProcess}; " +
                    $"path {Environment.ProcessPath}");
                DiagLog.Write($"[STARTUP] xbox app exe: {(string.IsNullOrEmpty(appVersion) ? "not running" : appVersion)}");
                _ = Task.Run(async () =>
                {
                    string storeVersion = await QueryXboxAppStoreVersionAsync();
                    DiagLog.Write($"[STARTUP] xbox app store package: {storeVersion}");
                });
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[STARTUP] environment log failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        public void XauthWorker_DoWork(object sender, DoWorkEventArgs e)
        {
            // OAuth-only: the token comes from SISU, not the Xbox app's memory, so there is nothing to
            // attach/scan. Stay ALIVE (idle tick) so ProgressChanged keeps firing: it drives the periodic
            // logged-in probe that detects an expired XBL3.0 token and triggers silent recovery. The old
            // `while (!Settings.OAuthLogin)` exit made this worker die forever on OAuth login, which is
            // why a token expiring hours later was never detected or refreshed.
            Thread.Sleep(15000);
            XauthWorker.ReportProgress(0);
        }
        public void XauthWorker_ProgressChanged(object sender, ProgressChangedEventArgs e)
        {
            if (XAUTH.Length > 0)
            {
                Attached = $"Xbox session active ({XboxAppPid().ToString()})";
                AttachedColor = new SolidColorBrush(Colors.Green);
                if (IsLoggedIn)
                {
                    if (!GrabbedProfile)
                        GrabProfile();
                    LoggedIn = "Logged In";
                    LoggedInColor = new SolidColorBrush(Colors.Green);
                }
                else
                {
                    LoggedIn = "Not Logged In";
                    LoggedInColor = new SolidColorBrush(Colors.Red);
                }

                // Periodically re-validate the token even while logged in, so an expiry mid-session
                // (typical after hours of spoofing) is caught here and recovered, instead of surfacing
                // as random 401s from every consumer at once.
                if (XAUTH.Length > 0 &&
                    ShouldTestXauth(_xauthTestInFlight, _lastXauthTestUtc, DateTime.UtcNow, LoggedInProbeInterval))
                {
                    _xauthTestInFlight = true;
                    _lastXauthTestUtc = DateTime.UtcNow;
                    TestXAUTH();
                }
            }
            else
            {
                Attached = "Not Attached";
                AttachedColor = new SolidColorBrush(Colors.Red);
            }
        }
        public void XauthWorker_RunWorkerCompleted(object sender, RunWorkerCompletedEventArgs e)
        {
            StartWorker(XauthWorker);
        }
        /// <summary>
        /// True when a TestXAUTH attempt may run: never overlapping (inFlight) and at most one per
        /// <paramref name="interval"/>. Deliberately does NOT consult XAUTHTested -- a token that 401'd once
        /// must still be retried, because it can become valid (Xbox app still authenticating after launch)
        /// or the failure may have been transient. Keying the retry off XAUTHTested as a permanent latch was
        /// what caused "not logging in on a fresh launch."
        /// </summary>
        public static bool ShouldTestXauth(bool inFlight, DateTime lastTestUtc, DateTime nowUtc, TimeSpan interval)
        {
            if (inFlight)
                return false;
            if (lastTestUtc == DateTime.MinValue)
                return true;
            return (nowUtc - lastTestUtc) >= interval;
        }

        private async void TestXAUTH()
        {
            int generation = Volatile.Read(ref _authGeneration);
            string testedToken = XAUTH;
            DiagLog.Write($"[XAUTHDBG] TestXAUTH: verifying token (len={testedToken.Length}) via GetBasicProfileAsync...");
            try
            {
                var response = await _xboxRestAPI.Value.GetBasicProfileAsync();
                var user = response?.ProfileUsers?.FirstOrDefault();
                if (user == null || string.IsNullOrWhiteSpace(user.Id))
                    return;
                lock (_authStateLock)
                {
                    if (!IsCurrentAuthGeneration(generation) || XAUTH != testedToken)
                        return;
                    if (Settings.PrivacyMode)
                    {
                        GamerTag = "Gamertag: Hidden";
                        Xuid = "XUID: Hidden";
                    }
                    else
                    {
                        GamerTag = $"Gamertag: {user.Settings?.FirstOrDefault()?.Value}";
                        Xuid = $"XUID: {user.Id}";
                    }
                    XUIDOnly = user.Id;
                    IsLoggedIn = true;
                    XAUTHTested = true;
                    InitComplete = true;
                }
                StartWorker(EventsTokenWorker);
            }
            catch (HttpRequestException ex)
            {
                if (ex.StatusCode == HttpStatusCode.Unauthorized)
                {
                    lock (_authStateLock)
                    {
                        if (!IsCurrentAuthGeneration(generation) || XAUTH != testedToken)
                            return;
                        IsLoggedIn = false;
                        XAUTHTested = true;
                    }
                    DiagLog.Write("[XAUTHDBG] TestXAUTH: 401 Unauthorized -- token held is stale/expired; attempting silent re-acquisition...");
                    await TryRecoverAuthAsync();
                }
                else
                {
                    // Previously this non-401 case fell through silently and left the app stuck signed-out
                    // with no clue; surface the real status code. NOTE: HttpRequestException.StatusCode is
                    // NULLABLE -- it is null for connection-level failures (no HTTP response at all:
                    // socket reset, DNS failure, etc.). Casting it non-conditionally threw
                    // InvalidOperationException from inside this catch and crashed the app
                    // (async void + unhandled = crash dialog after ~9h of uptime).
                    DiagLog.Write($"[XAUTHDBG] TestXAUTH: HttpRequestException {(int?)ex.StatusCode ?? 0} {ex.StatusCode?.ToString() ?? "<no HTTP status - connection-level failure>"} (not 401) -- staying signed-out, will retry.");
                }
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[XAUTHDBG] TestXAUTH: threw {ex.GetType().Name}: {ex.Message} (swallowed; will retry on next cadence).");
            }
            finally
            {
                // Release the re-test lock so the next bounded attempt can run.
                _xauthTestInFlight = false;
            }
        }
        #endregion

        #region AuthRecovery
        // Central 401 recovery. Before this existed, an XBL3.0 token expiring mid-session (typical
        // after 24h of spoofing) left the app signed out forever. Every 401 consumer now funnels
        // through here; recovery always runs the silent OAuth refresh path.
        private int _authRecoveryInFlight = 0;
        private DateTime _lastAuthRecoveryUtc = DateTime.MinValue;
        private static readonly TimeSpan AuthRecoveryCooldown = TimeSpan.FromMinutes(2);

        // A heartbeat 401 can arrive before the periodic profile probe marks the held token
        // invalid. Discard the rejected session so a waiting spoofer does not resume with it.
        internal void MarkSessionRejected()
        {
            lock (_authStateLock)
            {
                // An earlier profile probe can still be in flight for the rejected token.
                // Discard its result instead of letting it mark that token logged in again.
                Interlocked.Increment(ref _authGeneration);
                IsLoggedIn = false;
                XAUTHTested = false;
                _lastXauthTestUtc = DateTime.MinValue;
            }
        }

        /// <summary>
        /// Attempts silent token re-acquisition after a 401. Returns true only after SISU has issued
        /// a new XAUTH; endpoint-specific authorization is still checked separately. Returns false
        /// and the caller stays signed-out until the user logs in again.
        /// Fire-and-forget callers use StartAuthRecovery().
        /// </summary>
        public async Task<bool> TryRecoverAuthAsync()
        {
            if (Interlocked.CompareExchange(ref _authRecoveryInFlight, 1, 0) != 0)
                return false;
            try
            {
                var now = DateTime.UtcNow;
                if (_lastAuthRecoveryUtc != DateTime.MinValue && now - _lastAuthRecoveryUtc < AuthRecoveryCooldown)
                    return false;
                _lastAuthRecoveryUtc = now;

                ShowSnackbar("Refreshing authentication...",
                    "Your session token was rejected -- XAU is re-authenticating in the background.",
                    ControlAppearance.Info, SymbolRegular.ArrowClockwise24);

                MarkSessionRejected();
                return await TryRecoverOAuthAsync();
            }
            finally
            {
                Interlocked.Exchange(ref _authRecoveryInFlight, 0);
            }
        }

        private async Task<bool> TryRecoverOAuthAsync()
        {
            int generation = Volatile.Read(ref _authGeneration);
            EnsureOAuthInitialized();

            MicrosoftOAuthResponse? saved = null;
            try
            {
                if (File.Exists(AuthFilePath))
                    saved = readSession();
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[AUTHRECOVERY] could not read saved session: {ex.GetType().Name}: {ex.Message}");
            }

            if (!IsCurrentAuthGeneration(generation))
                return false;
            if (saved == null || !saved.Validate() || string.IsNullOrEmpty(saved.RefreshToken))
            {
                DiagLog.Write("[AUTHRECOVERY] no usable saved OAuth session -- user must log in again");
                IsLoggedIn = false;
                return false;
            }

            try
            {
                var fresh = await oauth.AuthenticateSilently(saved.RefreshToken!);
                if (!IsCurrentAuthGeneration(generation))
                    return false;
                // Do not report an Xbox token until the SISU exchange finishes.
                bool recovered = await CompleteLoginAsync(fresh, generation);
                if (recovered && IsCurrentAuthGeneration(generation))
                    ShowSnackbar("Authentication refreshed", "A new Xbox session token was acquired.",
                        ControlAppearance.Success, SymbolRegular.Checkmark24);
                return recovered;
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[AUTHRECOVERY] silent OAuth refresh failed: {ex.GetType().Name}");
                if (IsCurrentAuthGeneration(generation))
                {
                    IsLoggedIn = false;
                    ShowSnackbar("Re-authentication failed", "Please log in again from the Home page.",
                        ControlAppearance.Danger, SymbolRegular.ErrorCircle24);
                }
                return false;
            }
        }

        /// <summary>
        /// Builds the OAuth/SISU clients on demand. OAuthLogin() and silent recovery share this so
        /// recovery works even if the interactive login flow never ran in this process.
        /// </summary>
        private void EnsureOAuthInitialized()
        {
            if (oauth != null)
                return;
            var OAuthhttpClient = new HttpClient();
            var apiClient = new CodeFlowLiveApiClient(XboxGameTitles.XboxAppPC, XboxAuthConstants.XboxScope, OAuthhttpClient);
            xboxAuthClient = new XboxAuthClient(OAuthhttpClient);
            xboxSignedClient = new XboxSignedClient(OAuthhttpClient);
            oauth = new CodeFlowBuilder(apiClient)
                .WithUIParent(this)
                .Build();
        }

        /// <summary>
        /// Thread-safe snackbar for background callers (auth recovery fires from heartbeat loops and
        /// the HTTP server, not just the UI thread). Wpf.Ui's SnackbarService is UI-bound, so marshal
        /// through the dispatcher when we're not already on it.
        /// </summary>
        private void ShowSnackbar(string title, string message, ControlAppearance appearance, SymbolRegular symbol)
        {
            void Show() => _snackbarService.Show(title, message, appearance, new SymbolIcon(symbol), _snackbarDuration);
            // Fully qualified: this project uses both WPF and WinForms, so the bare "Application"
            // name is ambiguous (CS0104).
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
                Show();
            else
                dispatcher.Invoke(Show);
        }

        /// <summary>Fire-and-forget entry point for background consumers (heartbeat loops, API routes).</summary>
        public void StartAuthRecovery()
        {
            _ = TryRecoverAuthAsync();
        }

        #endregion

        #region EventsToken

        private static readonly TimeSpan EventsTokenCheckInterval = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan EventsTokenMaxAge = TimeSpan.FromHours(23);

        // Active capture window for the Solitaire grab: the user plays during these seconds.
        private const int EventsCaptureSeconds = 15;

        // Live capture status, read by the Settings page's UI timer and mirrored to the events log.
        // A static volatile string polled by the UI (rather than an observable property raised from
        // the capture's background thread) keeps the cross-thread marshalling in one place.
        private static volatile string _eventsCaptureStatus = "";
        public static string EventsCaptureStatus => _eventsCaptureStatus;

        internal static void SetEventsCaptureStatus(string status)
        {
            _eventsCaptureStatus = status;
            EventsLog(status);
        }

        private static DateTime _eventsTokenObtainedAt = DateTime.MinValue;
        private static string _eventsUserHash = null;

        // Real expiry of the current events grant when it was minted from the Gaming Services
        // cache (the grant carries its own NotAfter). DateTime.MinValue = unknown (persisted or
        // captured token), in which case only the 23h age rule drives the refresh.
        private static DateTime _eventsGrantExpiresAt = DateTime.MinValue;

        /// <summary>
        /// Where the current events token came from. Captured game-session tickets (the
        /// Solitaire ETW grab) are minted for the game's relying party: the events endpoint
        /// accepts them with 200/acc:1 but the pipeline silently drops them, so achievements
        /// never credit. Only the OAuth-session exchange (EventTokenExchange) mints a token
        /// class the events pipeline credits.
        /// </summary>
        public enum EventsTokenClass { None, CapturedGameSession, CapturedPartyVerified, CacheExchange, OAuthSession, Unknown }

        private static EventsTokenClass _eventsTokenClass = EventsTokenClass.None;
        public static EventsTokenClass CurrentEventsTokenClass => _eventsTokenClass;

        public static void SetEventsTokenClass(EventsTokenClass cls)
        {
            _eventsTokenClass = cls;
        }

        // Pure policy seam: event-based fires must not run on a token class Xbox accepts with
        // 200/acc:1 but silently drops (never credits): captured game-session tickets AND the
        // Gaming Services cache exchange (its Utoken carries no events-party provenance). Only
        // the OAuth-session exchange (EventTokenExchange) and a capture whose JWE party was
        // verified against a freshly minted reference grant (CapturedPartyVerified) credit.
        // Unknown (manually pasted or restored from older settings files) stays allowed so
        // proven flows don't regress.
        internal static bool ShouldBlockEventFire(EventsTokenClass cls)
            => cls is EventsTokenClass.CapturedGameSession or EventsTokenClass.CacheExchange;

        /// <summary>
        /// Whether the Settings token-acquisition buttons may start: signed in with a known
        /// XUID and no acquisition already running.
        /// </summary>
        public static bool IsTokenAcquisitionAvailable(bool loggedIn, string? xuid, bool acquisitionRunning) =>
            loggedIn && !string.IsNullOrWhiteSpace(xuid) && !acquisitionRunning;

        /// <summary>Human description of an events token class for the Settings status line.</summary>
        internal static string DescribeEventsTokenClass(EventsTokenClass cls) => cls switch
        {
            EventsTokenClass.OAuthSession => "OAuthSession (credits reliably)",
            EventsTokenClass.CapturedPartyVerified => "CapturedPartyVerified (credits reliably)",
            EventsTokenClass.CapturedGameSession => "CapturedGameSession (accepted, silently dropped)",
            EventsTokenClass.CacheExchange => "CacheExchange (accepted, often silently dropped)",
            EventsTokenClass.Unknown => "Unknown (manually supplied)",
            _ => "None",
        };

        /// <summary>What the current token class will be used for (the event-fire policy).</summary>
        internal static string DescribeEventFirePolicy(EventsTokenClass cls) =>
            ShouldBlockEventFire(cls)
                ? "event fires BLOCKED (Xbox accepts but never credits)"
                : "event fires allowed";

        /// <summary>
        /// Formats a grant expiry for the status line; an absent or already-passed expiry
        /// shows the fallback text instead of a stale time.
        /// </summary>
        internal static string FormatGrantExpiry(DateTime? expiryUtc, DateTime nowUtc) =>
            expiryUtc is { } expiry && expiry > nowUtc
                ? $"expires {expiry.ToLocalTime():g}"
                : "expires: unknown/expired";

        /// <summary>
        /// The one-line status shown next to the acquisition buttons: token class, expiry and
        /// whether event fires will use it. Pure so the composition itself is testable.
        /// </summary>
        internal static string ComposeEventsTokenClassStatus(
            EventsTokenClass cls, bool hasToken, DateTime? grantExpiryUtc, DateTime nowUtc) =>
            !hasToken
                ? "No events token -- use a button above to acquire one."
                : $"{DescribeEventsTokenClass(cls)} | {FormatGrantExpiry(grantExpiryUtc, nowUtc)} | {DescribeEventFirePolicy(cls)}";

        internal static bool TryApplyCapturedEventsToken(string? captured, ref string? current,
            ref DateTime obtainedAtUtc, DateTime nowUtc)
        {
            if (string.IsNullOrWhiteSpace(captured))
                return false;
            current = NormalizeEventsToken(captured);
            obtainedAtUtc = nowUtc;
            return true;
        }

        private static readonly string EventsLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU", "events_debug.log");

        public static void EventsLog(string msg)
        {
            var line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(EventsLogPath)!);
                File.AppendAllText(EventsLogPath, line + Environment.NewLine);
            }
            catch { }
        }


        public static readonly object SettingsWriteLock = new object();

        public bool PersistEventsToken()
        {
            try
            {
                lock (SettingsWriteLock)
                {
                    Settings.CachedEventsToken = AchievementsViewModel.EventsToken;
                    Settings.EventsTokenObtainedAt = _eventsTokenObtainedAt;
                    Settings.EventsUserHash = _eventsUserHash;
                    Settings.EventsTokenClass = _eventsTokenClass.ToString();
                    File.WriteAllText(SettingsFilePath, JsonConvert.SerializeObject(Settings));
                }
                return true;
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[SETTINGS] failed to persist settings: {ex.GetType().Name}");
                return false;
            }
        }

        public void EventsTokenWorker_DoWork(object sender, DoWorkEventArgs e)
        {
            try
            {
                EventsTokenWorkerLoop();
            }
            catch (Exception ex)
            {
                EventsLog($"Worker crashed: {ex.Message}");
            }
        }

        private void EventsTokenWorkerLoop()
        {
            EventsLog("Worker started");
            // Wait for login before scanning
            while (!IsLoggedIn)
            {
                Thread.Sleep(2000);
            }
            EventsLog("Logged in, entering refresh loop");

            // If a token already exists (e.g. from OAuth or cache), mark it as fresh
            if (!string.IsNullOrEmpty(AchievementsViewModel.EventsToken) && _eventsTokenObtainedAt == DateTime.MinValue)
                _eventsTokenObtainedAt = DateTime.UtcNow;

            while (true)
            {
                if (!Settings.AutoGrabEventsToken || !IsLoggedIn)
                {
                    Thread.Sleep(5000);
                    continue;
                }

                var currentToken = AchievementsViewModel.EventsToken;
                bool isEmpty = string.IsNullOrEmpty(currentToken);
                bool isValid = !isEmpty && IsEventsTokenValid();

                // A cached/captured token is bound to the Xbox account that produced it (the user hash
                // inside "x:XBL3.0 x={hash};..."). If the signed-in account changed since capture, the
                // token is useless even though it is still structurally "valid" -- discard it so the
                // loop re-captures for the CURRENT account instead of sending another account's ticket.
                if (!isEmpty && isValid &&
                    !string.IsNullOrEmpty(_eventsUserHash) &&
                    !string.IsNullOrEmpty(HomeViewModel.XUIDOnly) &&
                    _eventsUserHash != HomeViewModel.XUIDOnly)
                {
                    EventsLog("Cached events token belongs to a different account -- discarding and re-grabbing.");
                    AchievementsViewModel.EventsToken = null;
                    _eventsTokenObtainedAt = DateTime.MinValue;
                    _eventsGrantExpiresAt = DateTime.MinValue;
                    _eventsTokenClass = EventsTokenClass.None;
                    PersistEventsToken();
                    continue;
                }

                var tokenAge = DateTime.UtcNow - _eventsTokenObtainedAt;
                bool isExpired = !isEmpty && isValid && tokenAge > EventsTokenMaxAge;

                // The cache-minted grant carries its own short NotAfter; refresh BEFORE it dies
                // instead of letting a heartbeat hit a dead grant for up to one check interval.
                bool grantNearExpiry = !isEmpty && isValid &&
                    _eventsGrantExpiresAt != DateTime.MinValue &&
                    DateTime.UtcNow > _eventsGrantExpiresAt.Subtract(EventsTokenCheckInterval + TimeSpan.FromMinutes(2));

                EventsLog($"Check: empty={isEmpty}, valid={isValid}, age={tokenAge.TotalMinutes:F0}m, expired={isExpired}, grantNearExpiry={grantNearExpiry}");

                if (isEmpty || !isValid || isExpired || grantNearExpiry)
                {
                    if (isExpired)
                        EventsLog($"Token expired (age: {tokenAge.TotalMinutes:F0}m > {EventsTokenMaxAge.TotalMinutes:F0}m), refreshing...");
                    else if (grantNearExpiry)
                        EventsLog($"Grant expires {_eventsGrantExpiresAt:HH:mm:ss} (within the check interval), refreshing early...");
                    else
                        EventsLog("Token missing/invalid, refreshing...");

                    // PRIMARY: refresh the saved Microsoft session and exchange its access token
                    // into an XSTS ticket for http://events.xboxlive.com (see
                    // TryExchangeEventsTokenFromMicrosoftAsync for why the relying party matters).
                    bool exchangedFromMicrosoft = false;
                    try
                    {
                        // Sync-over-async inside the dedicated worker thread (this loop is a
                        // blocking void); the worker owns its thread, nothing else awaits on it.
                        exchangedFromMicrosoft = TryExchangeEventsTokenFromMicrosoftAsync(
                            Volatile.Read(ref _authGeneration)).GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        EventsLog($"Events exchange failed ({ex.GetType().Name}: {ex.Message}); falling back to the capture flow.");
                    }

                    if (exchangedFromMicrosoft)
                    {
                        EventsLog($"Sleeping {EventsTokenCheckInterval.TotalMinutes:F0}m...");
                        Thread.Sleep(EventsTokenCheckInterval);
                        continue;
                    }

                    // FALLBACK: the Solitaire ETW capture (the November flow). It yields the same
                    // game-session token class the guide uses. The Gaming Services cache mint is
                    // gone: its Utoken carries no xid and the events pipeline silently drops it
                    // (200/acc:1, no crediting).

                    // Keep capturing until we get a token or settings change. Take the shared ETW gate
                    // (with a timeout so we can't wedge behind a long manual grab) so the auto worker and
                    // the manual button never drive the process-wide trace / Solitaire at the same time.
                    while (Settings.AutoGrabEventsToken && IsLoggedIn)
                    {
                        if (!_etwGate.Wait(TimeSpan.FromSeconds(2)))
                        {
                            EventsLog("ETW busy (manual grab in progress?), deferring capture...");
                            Thread.Sleep(1000);
                            continue;
                        }
                        try
                        {
                            // Drive the FULL capture flow (launch Solitaire if needed -> capture its
                            // telemetry burst -> extract -> close it). The old code called
                            // EtwTokenCapture.Capture(20) directly, which only listens to network
                            // traffic: with no game emitting telemetry it captured silence forever and
                            // the auto refresh never recovered an expired token. This is the exact
                            // flow the manual button uses, and it is safe under _etwGate (single
                            // consumer by construction).
                            int generation = Volatile.Read(ref _authGeneration);
                            using var capture = CancellationTokenSource.CreateLinkedTokenSource(_eventsCaptureCts.Token);
                            capture.CancelAfter(TimeSpan.FromMinutes(2));
                            string? captured = GrabEventsTokenFromSolitaire(capture.Token);
                            // Party-verify before applying (1d9de75 fix): mismatched candidates
                            // are rejected and the loop keeps capturing instead of applying
                            // some other game's/account's token.
                            EventsTokenClass? applied = TryApplyValidatedCapturedEventsTokenAsync(captured, generation)
                                .GetAwaiter().GetResult();
                            if (!IsCurrentAuthGeneration(generation))
                                continue;
                            if (applied != null)
                            {
                                EventsLog($"Auto capture success (Solitaire telemetry burst, class {applied}).");
                                break;
                            }
                        }
                        finally
                        {
                            _etwGate.Release();
                        }
                        EventsLog("Auto capture found no token, retrying in 30s...");
                        Thread.Sleep(30000);
                    }
                }

                EventsLog($"Sleeping {EventsTokenCheckInterval.TotalMinutes:F0}m...");
                Thread.Sleep(EventsTokenCheckInterval);
            }
        }

        /// <summary>
        /// Launches Solitaire (if needed), then continuously captures ETW network traffic
        /// and scans for the events token until one is found or Solitaire exits.
        /// </summary>
        private string? GrabEventsTokenFromSolitaire(CancellationToken cancellationToken)
        {
            bool alreadyRunning = Process.GetProcessesByName(ProcessNames.Solitaire).Length > 0;
            bool launchedByUs = false;
            string? method = null;
            bool traceRunning = false;
            EventsLog($"Solitaire already running: {alreadyRunning}");
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Start tracing before launching Solitaire so its initial telemetry is captured.
                SetEventsCaptureStatus("Starting network capture...");
                EtwTokenCapture.Cleanup();
                method = EtwTokenCapture.Start();
                if (method == null)
                {
                    SetEventsCaptureStatus("Failed to start ETW trace (not running as admin?)");
                    return null;
                }
                traceRunning = true;
                if (!alreadyRunning)
                {
                    SetEventsCaptureStatus("Preparing token capture...");
                    var p = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            UseShellExecute = true,
                            FileName = AppLaunchUris.Solitaire
                        }
                    };
                    p.Start();
                    launchedByUs = true;
                    for (int i = 0; i < 15 && Process.GetProcessesByName(ProcessNames.Solitaire).Length == 0; i++)
                        if (cancellationToken.WaitHandle.WaitOne(1000))
                            return null;
                    if (Process.GetProcessesByName(ProcessNames.Solitaire).Length == 0)
                    {
                        SetEventsCaptureStatus("Token capture window did not start");
                        return null;
                    }
                }

                // Active capture window: the user PLAYS during the countdown so Solitaire's
                // telemetry burst lands inside the trace. (The old flow waited passively 25s
                // for a startup burst that often fired before the trace was up.)
                for (int remaining = EventsCaptureSeconds; remaining > 0; remaining--)
                {
                    SetEventsCaptureStatus($"Capturing in progress - open the Xbox app if this persists ({remaining}s)...");
                    if (cancellationToken.WaitHandle.WaitOne(1000))
                        return null;
                }
                EtwTokenCapture.Stop(method);
                traceRunning = false;
                SetEventsCaptureStatus("Analyzing capture...");
                if (cancellationToken.WaitHandle.WaitOne(2000))
                    return null;
                string? captured = EtwTokenCapture.ExtractTokens();
                EtwTokenCapture.CleanupFiles();
                if (!string.IsNullOrWhiteSpace(captured))
                {
                    SetEventsCaptureStatus("Events token captured!");
                    return captured;
                }

                int attempt = 0;
                while (!cancellationToken.IsCancellationRequested &&
                       Process.GetProcessesByName(ProcessNames.Solitaire).Length > 0)
                {
                    attempt++;
                    SetEventsCaptureStatus($"Attempt {attempt}: play Solitaire! Capturing 20s...");
                    EventsLog($"Capture attempt {attempt}...");
                    captured = EtwTokenCapture.Capture(20);
                    if (!string.IsNullOrWhiteSpace(captured))
                    {
                        SetEventsCaptureStatus("Events token captured!");
                        return captured;
                    }
                    SetEventsCaptureStatus($"Attempt {attempt} found nothing.");
                    if (cancellationToken.WaitHandle.WaitOne(3000))
                        break;
                }
                SetEventsCaptureStatus("No token found - play a game during capture and retry.");
                return null;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                EventsLog($"ETW capture failed: {ex.GetType().Name}");
                return null;
            }
            finally
            {
                if (traceRunning && method != null)
                    EtwTokenCapture.Stop(method);
                EtwTokenCapture.CleanupFiles();
                if (launchedByUs)
                {
                    try
                    {
                        foreach (var proc in Process.GetProcessesByName(ProcessNames.Solitaire))
                            proc.Kill();
                    }
                    catch { }
                }
            }
        }

        /// <summary>
        /// Manually triggers a scan (from the "Manually Refresh Token" button).
        /// Works regardless of the auto-grab setting.
        /// </summary>
        // Serialises every ETW/Solitaire consumer (the manual grab AND the auto-grab worker).
        // GrabEventsTokenFromSolitaire drives process-wide ETW sessions, launches/kills Solitaire and
        // shares eventsTokenFound/EventsToken, so two of them at once stomp each other: one tears down
        // the trace another is extracting, or one nulls EventsToken right after the other set it.
        // That is why a burst of clicks (or manual+auto overlap) made "refresh" appear to do nothing.
        private readonly SemaphoreSlim _etwGate = new SemaphoreSlim(1, 1);

        // Backed by a volatile field: the single-flight check+set happens on the UI thread (button
        // clicks) and the clear happens on the background Task, polled by the DispatcherTimer.
        private volatile bool _manualScanRunning;
        public bool ManualScanRunning
        {
            get => _manualScanRunning;
            private set => _manualScanRunning = value;
        }

        /// <summary>
        /// Single-flight gate for the manual "Manually Refresh Token" button: a scan may start only when
        /// none is already running. Repeated clicks -- or the 3s UI poll re-enabling the button while a
        /// long Solitaire/ETW capture is still in progress -- are ignored rather than piling up
        /// concurrent grabs that cancel each other out.
        /// </summary>
        public static bool ShouldStartManualScan(bool alreadyRunning) => !alreadyRunning;

        public void ScanForEventsTokenManual()
        {
            // Synchronous single-flight on the UI thread: set true before Task.Run so an immediate
            // re-entrant click is refused, and reset in the Task's finally (exactly one owner).
            if (!ShouldStartManualScan(ManualScanRunning))
                return;
            ManualScanRunning = true;

            int generation = Volatile.Read(ref _authGeneration);
            CancellationToken sessionToken = _eventsCaptureCts.Token;
            System.Threading.Tasks.Task.Run(async () =>
            {
                bool entered = false;
                try
                {
                    // Manual and automatic captures share the same process-wide ETW trace.
                    _etwGate.Wait(sessionToken);
                    entered = true;
                    lock (_authStateLock)
                    {
                        if (!IsCurrentAuthGeneration(generation))
                            return;
                        AchievementsViewModel.EventsToken = null;
                        _eventsTokenObtainedAt = DateTime.MinValue;
                        _eventsTokenClass = EventsTokenClass.None;
                    }

                    // PRIMARY: the same Microsoft-session exchange the auto worker and the
                    // Settings button use (see TryExchangeEventsTokenFromMicrosoftAsync).
                    try
                    {
                        if (await TryExchangeEventsTokenFromMicrosoftAsync(generation))
                            return;
                        EventsLog("No saved Microsoft session; falling back to the capture flow.");
                    }
                    catch (Exception ex)
                    {
                        EventsLog($"Events exchange failed ({ex.GetType().Name}: {ex.Message}); falling back to the capture flow.");
                    }

                    using var capture = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
                    capture.CancelAfter(TimeSpan.FromMinutes(2));
                    string? captured = GrabEventsTokenFromSolitaire(capture.Token);
                    // Party-verify before applying (1d9de75 fix): mismatched candidates are
                    // rejected rather than applied from the score-ranked candidate list.
                    await TryApplyValidatedCapturedEventsTokenAsync(captured, generation);
                }
                catch (OperationCanceledException)
                {
                    // Clear Auth Cache or logout invalidated this capture.
                }
                catch (Exception ex)
                {
                    EventsLog($"Manual capture failed: {ex.GetType().Name}");
                }
                finally
                {
                    if (entered)
                        _etwGate.Release();
                    ManualScanRunning = false;
                }
            });
        }

        /// <summary>
        /// The PRIMARY events-token source, shared by the auto worker, the manual grab and the
        /// Settings "Get event token (recommended)" button: refreshes the saved Microsoft
        /// session and exchanges its access token into an XSTS ticket for
        /// http://events.xboxlive.com -- the same console/mobile app flow. That relying party
        /// is the one the events pipeline validates; a ticket for any other party is accepted
        /// by the telemetry endpoint but silently dropped. Applies the grant tagged OAuthSession.
        /// Throws when the exchange fails; returns false when no saved session exists.
        /// </summary>
        internal async Task<bool> TryExchangeEventsTokenFromMicrosoftAsync(int generation)
        {
            EnsureOAuthInitialized();
            MicrosoftOAuthResponse? savedOAuth = File.Exists(AuthFilePath) ? readSession() : null;
            if (savedOAuth == null || !savedOAuth.Validate() || string.IsNullOrEmpty(savedOAuth.RefreshToken))
            {
                EventsLog("No saved Microsoft session; the events exchange needs a login.");
                return false;
            }

            var fresh = await oauth.AuthenticateSilently(savedOAuth.RefreshToken!);
            if (!IsCurrentAuthGeneration(generation))
                throw new InvalidOperationException("auth generation changed during the Microsoft refresh.");
            writeSession(fresh);
            if (string.IsNullOrWhiteSpace(fresh.AccessToken))
                throw new InvalidOperationException("Microsoft returned no access token.");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var grant = await XAU.Services.EventTokenExchange.ExchangeAsync(http, fresh.AccessToken, XUIDOnly);
            if (!IsCurrentAuthGeneration(generation))
                throw new InvalidOperationException("auth generation changed during the Xbox exchange.");
            lock (_authStateLock)
            {
                if (TryApplyCapturedEventsToken(grant.AuthorizationHeader, ref AchievementsViewModel.EventsToken,
                        ref _eventsTokenObtainedAt, DateTime.UtcNow))
                {
                    _eventsUserHash = XUIDOnly;
                    _eventsGrantExpiresAt = grant.ExpiresAt.UtcDateTime;
                    _eventsTokenClass = EventsTokenClass.OAuthSession;
                    PersistEventsToken();
                    EventsLog($"Events token exchanged from the Microsoft session (expires {grant.ExpiresAt:HH:mm:ss}).");
                }
            }
            return true;
        }

        /// <summary>
        /// Applies a captured token with party verification (the 1d9de75 regression fix). When
        /// a reference events-party grant can be minted from the saved Microsoft session, the
        /// candidate's JWE header (x5t + first-segment bytes) must match it --
        /// reject-on-mismatch instead of the old score-ranked candidates[0], which since the
        /// x5t filter was dropped could win any XBL3.0 string near OneCollector traffic. A
        /// verified capture is applied as CapturedPartyVerified (credits); when no reference
        /// can be minted the capture is applied as CapturedGameSession, which stays blocked
        /// from event fires. Returns the applied class, or null when nothing was applied.
        /// </summary>
        internal async Task<EventsTokenClass?> TryApplyValidatedCapturedEventsTokenAsync(string? captured, int generation)
        {
            if (string.IsNullOrWhiteSpace(captured))
                return null;

            EventsTokenClass appliedClass = EventsTokenClass.CapturedGameSession;
            string? referenceJwe = await TryMintReferenceGrantAsync();
            if (referenceJwe != null)
            {
                if (!XAU.Services.CapturedTokenPartyValidator.CandidateMatchesReference(
                        XAU.Services.CapturedTokenPartyValidator.ExtractJwe(captured), referenceJwe))
                {
                    EventsLog("Captured token REJECTED: its JWE party does not match a freshly minted events-party reference (wrong relying party, another game's token or another account).");
                    return null;
                }
                appliedClass = EventsTokenClass.CapturedPartyVerified;
                EventsLog("Captured token party-verified against a freshly minted events-party reference.");
            }
            else
            {
                EventsLog("No reference events grant could be minted; the captured token cannot be party-verified and event fires stay BLOCKED for it.");
            }

            lock (_authStateLock)
            {
                if (!IsCurrentAuthGeneration(generation))
                    return null;
                if (!TryApplyCapturedEventsToken(captured, ref AchievementsViewModel.EventsToken,
                        ref _eventsTokenObtainedAt, DateTime.UtcNow))
                    return null;
                _eventsUserHash = XUIDOnly;
                _eventsGrantExpiresAt = DateTime.MinValue; // captured token: grant expiry unknown
                _eventsTokenClass = appliedClass;
                PersistEventsToken();
            }
            return appliedClass;
        }

        /// <summary>
        /// Mints a reference events-party grant from the saved Microsoft session for party
        /// verification (EventTokenExchange). Returns the reference JWE, or null when no
        /// session exists or any step failed -- never throws, so capture flows degrade to the
        /// blocked CapturedGameSession class instead of crashing.
        /// </summary>
        private async Task<string?> TryMintReferenceGrantAsync()
        {
            try
            {
                MicrosoftOAuthResponse? savedOAuth = File.Exists(AuthFilePath) ? readSession() : null;
                if (savedOAuth == null || !savedOAuth.Validate() || string.IsNullOrEmpty(savedOAuth.RefreshToken))
                {
                    EventsLog("No saved Microsoft session; cannot mint a reference events-party grant for verification.");
                    return null;
                }
                EnsureOAuthInitialized();
                var fresh = await oauth.AuthenticateSilently(savedOAuth.RefreshToken!);
                if (string.IsNullOrWhiteSpace(fresh.AccessToken))
                    return null;
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                var grant = await XAU.Services.EventTokenExchange.ExchangeAsync(http, fresh.AccessToken, XUIDOnly);
                return XAU.Services.CapturedTokenPartyValidator.ExtractJwe(grant.AuthorizationHeader);
            }
            catch (Exception ex)
            {
                EventsLog($"Reference events grant mint failed ({ex.GetType().Name}: {ex.Message}); captured tokens cannot be party-verified.");
                return null;
            }
        }

        // Single-flight for the Settings acquisition buttons. Backed by a volatile field: the
        // check+set happens on the UI thread (button clicks) and the clear in the Task's finally.
        private volatile bool _tokenAcquisitionRunning;
        public bool TokenAcquisitionRunning => _tokenAcquisitionRunning;

        /// <summary>
        /// The Settings "Get event token (recommended)" button: mints an events-party grant from
        /// the saved Microsoft session. Fully automated -- no game needs to run, nothing to grab
        /// by hand. Returns (success, user-facing message).
        /// </summary>
        public async Task<(bool Success, string Message)> AcquireEventsTokenRecommendedAsync()
        {
            if (!IsTokenAcquisitionAvailable(IsLoggedIn, XUIDOnly, _tokenAcquisitionRunning))
                return (false, TokenAcquisitionRunning
                    ? "A token acquisition is already running."
                    : "Log in on the Home page first -- the exchange needs the signed-in account.");
            _tokenAcquisitionRunning = true;
            try
            {
                int generation = Volatile.Read(ref _authGeneration);
                bool exchanged = await TryExchangeEventsTokenFromMicrosoftAsync(generation);
                if (!exchanged)
                    return (false, "No saved Microsoft session -- log in on the Home page first.");
                var expires = EventsTokenExpiresAtUtc;
                return (true, expires.HasValue
                    ? $"Events token minted from the Microsoft session (expires {expires.Value.ToLocalTime():g})."
                    : "Events token minted from the Microsoft session.");
            }
            catch (Exception ex)
            {
                EventsLog($"Recommended events exchange failed: {ex.GetType().Name}: {ex.Message}");
                return (false, $"Events exchange failed: {ex.Message}");
            }
            finally
            {
                _tokenAcquisitionRunning = false;
            }
        }

        /// <summary>
        /// The Settings "Get Solitaire token (legacy)" button: automates the existing capture
        /// flow end to end (take the shared ETW gate -> launch Solitaire if needed -> capture
        /// its telemetry burst -> extract), then applies the captured token ONLY after party
        /// verification against a freshly minted reference events-party grant (the 1d9de75
        /// fix). Verified captures are tagged CapturedPartyVerified and credit; when no
        /// reference can be minted the capture is applied as CapturedGameSession, which stays
        /// blocked from event fires. Requires admin (ETW) and the user to play during the
        /// capture window. Returns (success, user-facing message).
        /// </summary>
        public async Task<(bool Success, string Message)> AcquireEventsTokenLegacyCaptureAsync()
        {
            if (!IsTokenAcquisitionAvailable(IsLoggedIn, XUIDOnly, _tokenAcquisitionRunning))
                return (false, TokenAcquisitionRunning
                    ? "A token acquisition is already running."
                    : "Log in on the Home page first -- the capture needs the signed-in account.");
            _tokenAcquisitionRunning = true;
            bool enteredGate = false;
            try
            {
                SetEventsCaptureStatus("Preparing token capture...");
                if (!await _etwGate.WaitAsync(TimeSpan.FromSeconds(10), _eventsCaptureCts.Token))
                    return (false, "The token capture is busy (auto-grab or manual refresh running); retry in a moment.");
                enteredGate = true;

                int generation = Volatile.Read(ref _authGeneration);
                using var capture = CancellationTokenSource.CreateLinkedTokenSource(_eventsCaptureCts.Token);
                capture.CancelAfter(TimeSpan.FromMinutes(2));
                string? captured = GrabEventsTokenFromSolitaire(capture.Token);
                if (string.IsNullOrWhiteSpace(captured))
                    return (false, "No token captured. Solitaire must run and you must play during the capture window (ETW needs admin); retry.");

                EventsTokenClass? applied = await TryApplyValidatedCapturedEventsTokenAsync(captured, generation);
                if (applied == EventsTokenClass.CapturedPartyVerified)
                    return (true, "Solitaire token captured and party-verified against a freshly minted events-party reference -- this class credits.");
                if (applied == EventsTokenClass.CapturedGameSession)
                    return (true,
                        "Solitaire token captured, but no reference grant could be minted so its party could not be verified. " +
                        "Xbox will likely silently drop this class -- use the recommended button while signed in.");
                return (false,
                    "The captured token was rejected: it is not an events-party token (wrong relying party, another game's or account's token). " +
                    "Play a game during the capture window and retry.");
            }
            catch (OperationCanceledException)
            {
                return (false, "Token capture cancelled.");
            }
            catch (Exception ex)
            {
                EventsLog($"Legacy capture failed: {ex.GetType().Name}: {ex.Message}");
                return (false, $"Legacy capture failed: {ex.Message}");
            }
            finally
            {
                if (enteredGate)
                    _etwGate.Release();
                _tokenAcquisitionRunning = false;
            }
        }

        /// <summary>
        /// Returns the token in the full ticket form ("x:XBL3.0 x=<uhs>;...") that IsEventsTokenValid
        /// and the telemetry tickets header expect. Idempotent: already-prefixed tokens pass through.
        /// EtwTokenCapture.CleanToken strips the leading "x:" from captured tickets, and manually
        /// pasted tokens often arrive without it, so both entry points normalize here.
        /// </summary>
        public static string NormalizeEventsToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                return token;
            return token.StartsWith("XBL3.0 x=", StringComparison.Ordinal) ? "x:" + token : token;
        }

        /// <summary>
        /// Returns whether the current events token looks structurally valid.
        /// </summary>
        public static bool IsEventsTokenValid()
        {
            var token = AchievementsViewModel.EventsToken;
            return !string.IsNullOrWhiteSpace(token)
                && token.StartsWith("x:XBL3.0 x=")
                && token.Length > 30;
        }

        /// <summary>
        /// Returns whether the current events token has exceeded its max age.
        /// </summary>
        public static bool IsEventsTokenExpired()
        {
            if (_eventsTokenObtainedAt == DateTime.MinValue)
                return false; // no timestamp means we can't determine expiry
            return (DateTime.UtcNow - _eventsTokenObtainedAt) > EventsTokenMaxAge;
        }

        /// <summary>
        /// The UTC time the current events token was obtained.
        /// </summary>
        public static DateTime EventsTokenObtainedAtUtc => _eventsTokenObtainedAt;

        /// <summary>
        /// The UTC time the current events token is expected to expire. A minted grant carries
        /// its own short NotAfter (the Gaming Services cache exchange and the Microsoft-session
        /// exchange both), so when one is known it wins; otherwise the 23h age rule applies.
        /// </summary>
        public static DateTime? EventsTokenExpiresAtUtc =>
            _eventsGrantExpiresAt != DateTime.MinValue
                ? _eventsGrantExpiresAt
                : _eventsTokenObtainedAt == DateTime.MinValue
                    ? null
                    : _eventsTokenObtainedAt + EventsTokenMaxAge;
        #endregion

        #region OAuthLogin

        // Guards OAuthLogin() against re-entrancy: it fires from InitializeViewModel at startup AND
        // from the Login button, and two concurrent runs would race on the shared oauth clients and
        // silently double the restore/interactive attempts.
        private int _oauthLoginInFlight = 0;

        // Silent session-restore retry cadence (startup auto-login).
        private const int SilentRestoreAttempts = 3;
        private static readonly TimeSpan SilentRestoreRetryDelay = TimeSpan.FromSeconds(5);

        [RelayCommand]
        private async Task OAuthLogin()
        {
            if (Interlocked.CompareExchange(ref _oauthLoginInFlight, 1, 0) != 0)
                return;
            int generation = Volatile.Read(ref _authGeneration);
            try
            {
                EnsureOAuthInitialized();
                if (LoginText == "Logout")
                {
                    // Clear locally first even when provider signout fails or is slow.
                    bool cleared = ClearAuthCache();
                    try { await oauth.Signout(); }
                    catch (Exception ex) { DiagLog.Write($"[OAUTH] provider signout failed: {ex.GetType().Name}"); }
                    if (!cleared)
                        ShowSnackbar("Logout incomplete", "Saved authentication data could not all be cleared.",
                            ControlAppearance.Caution, SymbolRegular.Warning24);
                    return;
                }

                MicrosoftOAuthResponse? response = await TryRestoreSessionAsync(generation);
                if (response == null && IsCurrentAuthGeneration(generation))
                    await TryInteractiveLoginAsync(generation);
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[OAUTH] login failed: {ex.GetType().Name}");
                if (IsCurrentAuthGeneration(generation))
                    ShowSnackbar("Authentication failed", "Please retry Xbox sign-in.",
                        ControlAppearance.Danger, SymbolRegular.ErrorCircle24);
            }
            finally
            {
                Interlocked.Exchange(ref _oauthLoginInFlight, 0);
            }
        }

        private bool DeleteAuthFile()
        {
            try
            {
                File.Delete(AuthFilePath);
                return true;
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[AUTH] saved session could not be deleted: {ex.GetType().Name}");
                return false;
            }
        }

        /// <summary>
        /// Clears all cached authentication state (auth.json, XAUTH token, events token).
        /// The user will need to log in again after calling this.
        /// Does NOT require a reboot.
        /// </summary>
        public bool ClearAuthCache()
        {
            lock (_authStateLock)
            {
                // Discard results of token requests and scans started by the old session.
                Interlocked.Increment(ref _authGeneration);
                _eventsCaptureCts.Cancel();
                _eventsCaptureCts = new CancellationTokenSource();
                bool deleted = DeleteAuthFile();

                XAUTH = "";
                XAUTHTested = false;
                InitComplete = false;
                _lastXauthTestUtc = DateTime.MinValue;
                SettingsViewModel.ManualXauth = false;

                IsLoggedIn = false;
                ClearProfileState();
                LoginText = "Login";
                Settings.OAuthLogin = false;
                bool persisted = PersistEventsToken();
                return deleted && persisted;
            }
        }

        private async Task<bool> CompleteLoginAsync(MicrosoftOAuthResponse response, int generation,
            string? successMessage = null)
        {
            try
            {
                bool published = await AwaitAndPublishAuthAsync(GenerateXboxTokenAsync(response), generation);
                if (!published)
                    return false;

                bool sessionSaved = true;
                bool settingsSaved;
                lock (_authStateLock)
                {
                    if (!IsCurrentAuthGeneration(generation))
                        return false;
                    try
                    {
                        writeSession(response);
                    }
                    catch (Exception ex)
                    {
                        sessionSaved = false;
                        DiagLog.Write($"[OAUTH] session established but saved session failed: {ex.GetType().Name}");
                    }
                    Settings.OAuthLogin = true;
                    settingsSaved = PersistEventsToken();
                }
                void FinishUi()
                {
                    if (!IsCurrentAuthGeneration(generation))
                        return;
                    LoginText = "Logout";
                    XauthWorker_ProgressChanged(null!, null!);
                    if (IsLoggedIn && !GrabbedProfile)
                        GrabProfile(force: true);
                }
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher == null || dispatcher.CheckAccess())
                    FinishUi();
                else
                    dispatcher.Invoke(FinishUi);
                if (!IsCurrentAuthGeneration(generation))
                    return false;
                if (!sessionSaved || !settingsSaved)
                    ShowSnackbar("Session active, but not saved", "Sign-in worked, but the session or settings could not be saved for restart.",
                        ControlAppearance.Caution, SymbolRegular.Warning24);
                else if (!string.IsNullOrEmpty(successMessage))
                    ShowSnackbar("Success", successMessage, ControlAppearance.Success, SymbolRegular.Checkmark24);
                StartWorker(EventsTokenWorker);
                return true;
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[OAUTH] device token/SISU or session persistence failed: {ex.GetType().Name}");
                if (IsCurrentAuthGeneration(generation))
                    ShowSnackbar("Authentication failed", "Could not complete Xbox sign-in. Please retry.",
                        ControlAppearance.Danger, SymbolRegular.ErrorCircle24);
                return false;
            }
        }

        private async Task<(string, string, string?)> GenerateXboxTokenAsync(MicrosoftOAuthResponse response)
        {
            var deviceToken = await xboxSignedClient.RequestDeviceToken(XboxDeviceTypes.Win32, "0.0.0");
            var sisuResult = await xboxSignedClient.SisuAuth(new XboxSisuAuthRequest
            {
                AccessToken = response.AccessToken,
                ClientId = XboxGameTitles.XboxAppPC,
                DeviceToken = deviceToken.Token,
                RelyingParty = XboxAuthConstants.XboxLiveRelyingParty,
            });
            var authorization = sisuResult?.AuthorizationToken;
            var claims = authorization?.XuiClaims;
            if (claims == null || string.IsNullOrWhiteSpace(claims.UserHash) ||
                string.IsNullOrWhiteSpace(claims.XboxUserId) || string.IsNullOrWhiteSpace(authorization?.Token))
                throw new InvalidOperationException("SISU returned incomplete Xbox authorization claims.");
            string auth = $"XBL3.0 x={claims.UserHash};{authorization.Token}";
            return (auth, claims.XboxUserId, claims.Gamertag);
        }

        // Separate the asynchronous SISU result from UI/state publication. A cache clear or logout
        // increments the generation, so a late result from an earlier session cannot log in again.
        internal async Task<bool> AwaitAndPublishAuthAsync(
            Task<(string Xauth, string Xuid, string? Gamertag)> pending, int generation)
        {
            var (xauth, xuid, gamertag) = await pending;
            bool published = false;
            void Publish()
            {
                lock (_authStateLock)
                {
                    if (!IsCurrentAuthGeneration(generation) ||
                        string.IsNullOrWhiteSpace(xauth) || string.IsNullOrWhiteSpace(xuid))
                        return;
                    XAUTH = xauth;
                    XUIDOnly = xuid;
                    IsLoggedIn = true;
                    XAUTHTested = true;
                    InitComplete = true;
                    GamerTag = Settings.PrivacyMode ? "Gamertag: Hidden" : $"Gamertag: {gamertag ?? "Unknown"}";
                    Xuid = Settings.PrivacyMode ? "XUID: Hidden" : $"XUID: {xuid}";
                    published = true;
                }
            }
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
                Publish();
            else
                dispatcher.Invoke(Publish);
            return published;
        }

        // A successful OAuth refresh and a successful Xbox SISU exchange are different results.
        // If SISU fails, keep the restored OAuth response so startup does not open an
        // interactive login prompt for a still-valid saved Microsoft session.
        internal static async Task<MicrosoftOAuthResponse> RestoreOAuthSessionAsync(
            Func<Task<MicrosoftOAuthResponse>> restore,
            Func<MicrosoftOAuthResponse, Task<bool>> establishXbox)
        {
            var response = await restore();
            await establishXbox(response);
            return response;
        }

        private async Task<MicrosoftOAuthResponse?> TryRestoreSessionAsync(int generation)
        {
            if (!File.Exists(AuthFilePath))
                return null;

            MicrosoftOAuthResponse? response;
            try
            {
                response = readSession();
            }
            catch
            {
                DeleteAuthFile();
                _snackbarService.Show("Session invalid", "Saved session could not be read. Please log in again.", ControlAppearance.Danger, new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                return null;
            }

            if (response == null || !response.Validate() || string.IsNullOrEmpty(response.RefreshToken))
            {
                DeleteAuthFile();
                if (response != null && !response.Validate())
                    _snackbarService.Show("Session expired", "Your saved session has expired. Please log in again.", ControlAppearance.Danger, new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                return null;
            }

            // Silent restore can transiently fail right after app start (Wi-Fi/stack not up yet,
            // MS auth hiccup). Retry a few times before falling back to the interactive flow --
            // one unlucky request used to kill auto-login for the whole session.
            Exception? lastError = null;
            for (int attempt = 1; attempt <= SilentRestoreAttempts; attempt++)
            {
                if (!IsCurrentAuthGeneration(generation))
                    return null;
                try
                {
                    string refreshToken = response.RefreshToken!;
                    response = await RestoreOAuthSessionAsync(
                        () => oauth.AuthenticateSilently(refreshToken),
                        fresh => IsCurrentAuthGeneration(generation)
                            ? CompleteLoginAsync(fresh, generation, "Logged in with previous session")
                            : Task.FromResult(false));
                    return IsCurrentAuthGeneration(generation) ? response : null;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    DiagLog.Write($"[OAUTH] silent restore attempt {attempt}/{SilentRestoreAttempts} failed: {ex.GetType().Name}: {ex.Message}");
                    if (attempt < SilentRestoreAttempts)
                        await Task.Delay(SilentRestoreRetryDelay);
                }
            }
            if (IsCurrentAuthGeneration(generation))
                ShowSnackbar("Session invalid", $"Could not restore the saved session ({lastError?.GetType().Name}). Please log in again.",
                    ControlAppearance.Danger, SymbolRegular.ErrorCircle24);
            return null;
        }

        private async Task<MicrosoftOAuthResponse?> TryInteractiveLoginAsync(int generation)
        {
            try
            {
                var response = await oauth.AuthenticateInteractively();
                if (!IsCurrentAuthGeneration(generation))
                    return null;
                return await CompleteLoginAsync(response, generation, "Logged in") ? response : null;
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[OAUTH] interactive login failed/cancelled: {ex.GetType().Name}");
                if (IsCurrentAuthGeneration(generation))
                {
                    ShowSnackbar("Authentication failed", "Please retry Xbox sign-in.",
                        ControlAppearance.Danger, SymbolRegular.ErrorCircle24);
                    Settings.OAuthLogin = false;
                    PersistEventsToken();
                }
                return null;
            }
        }

        private void ClearProfileState()
        {
            IsLoggedIn = false;
            XAUTHTested = false;
            GrabbedProfile = false;
            XAUTH = "";
            XUIDOnly = "";
            GamerTag = "Gamertag: Unknown   ";
            Xuid = "XUID: Unknown";
            GamerPic = "pack://application:,,,/Assets/cirno.png";
            GamerScore = "Gamerscore: Unknown";
            ProfileRep = "Reputation: Unknown";
            AccountTier = "Tier: Unknown";
            CurrentlyPlaying = "Currently Playing: Unknown";
            ActiveDevice = "Active Device: Unknown";
            IsVerified = "Verified: Unknown";
            Location = "Location: Unknown";
            Tenure = "Tenure: Unknown";
            Following = "Following: Unknown";
            Followers = "Followers: Unknown";
            Gamepass = "Gamepass: Unknown";
            Bio = "Bio: Unknown";
            Watermarks.Clear();
            AchievementsViewModel.EventsToken = null;
            _eventsTokenObtainedAt = DateTime.MinValue;
            _eventsTokenClass = EventsTokenClass.None;
            _eventsUserHash = null;
            XauthWorker_ProgressChanged(null, null);
        }

        private static readonly byte[] AuthFileMagic = Encoding.ASCII.GetBytes("XAU1");
        private static readonly byte[] AuthDpapiEntropy = Encoding.UTF8.GetBytes("XAU-Auth-v1");

        private MicrosoftOAuthResponse readSession()
        {
            var raw = File.ReadAllBytes(AuthFilePath);
            string json;
            if (raw.Length >= AuthFileMagic.Length && raw.AsSpan(0, AuthFileMagic.Length).SequenceEqual(AuthFileMagic))
            {
                var encrypted = raw.AsSpan(AuthFileMagic.Length).ToArray();
                var plain = ProtectedData.Unprotect(encrypted, AuthDpapiEntropy, DataProtectionScope.CurrentUser);
                json = Encoding.UTF8.GetString(plain);
            }
            else
            {
                json = Encoding.UTF8.GetString(raw);
            }
            var response = JsonConvert.DeserializeObject<MicrosoftOAuthResponse>(json);
            return response;
        }

        private void writeSession(MicrosoftOAuthResponse response)
        {
            var json = JsonConvert.SerializeObject(response);
            var plain = Encoding.UTF8.GetBytes(json);
            var encrypted = ProtectedData.Protect(plain, AuthDpapiEntropy, DataProtectionScope.CurrentUser);
            using (var fs = new FileStream(AuthFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(AuthFileMagic, 0, AuthFileMagic.Length);
                fs.Write(encrypted, 0, encrypted.Length);
            }
        }

        #endregion
        #region Profile
        /// <summary>
        /// Decides whether a profile fetch is allowed to start. Prevents the ~1s XauthWorker
        /// progress ticks (and the login/refresh paths) from re-invoking the async-void
        /// GrabProfile while an earlier fetch is still awaiting its network calls — which used
        /// to stack a burst of "Profile information grabbed" snackbars.
        /// - Automatic callers (worker ticks / login): require a logged-in user that has not
        ///   already been grabbed, and require no fetch currently running.
        /// - Manual caller (Refresh Profile button, force=true): allow a re-grab even when
        ///   already grabbed, but still do not stack while a fetch is in-flight.
        /// </summary>
        public static bool ShouldStartProfileGrab(bool isLoggedIn, bool alreadyGrabbed, bool inFlight, bool force = false)
        {
            if (inFlight)
                return false;
            if (!isLoggedIn)
                return false;
            return force || !alreadyGrabbed;
        }

        private async void GrabProfile(bool force = false)
        {
            // The guard runs synchronously before the first await, so the ~1s progress ticks
            // delivered on the dispatcher can never slip a second concurrent fetch in while the
            // first is still pending. The in-flight flag is cleared in the finally block below.
            if (!ShouldStartProfileGrab(IsLoggedIn, GrabbedProfile, _grabProfileInFlight, force))
                return;

            _grabProfileInFlight = true;
            try
            {
                var profileResponse = await _xboxRestAPI.Value.GetProfileAsync(XUIDOnly);

                if (profileResponse?.People?.Any() != true)
                {
                    _snackbarService.Show("Error", "Failed to grab profile information.", ControlAppearance.Danger, new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                    return;
                }

                var person = profileResponse.People.FirstOrDefault();
                if (Settings.PrivacyMode)
                {
                    // Display hidden profile details for privacy mode
                    GamerTag = "Gamertag: Hidden";
                    Xuid = "XUID: Hidden";
                    GamerPic = "pack://application:,,,/Assets/cirno.png";
                    GamerScore = "Gamerscore: Hidden";
                    ProfileRep = "Reputation: Hidden";
                    AccountTier = "Tier: Hidden";
                    CurrentlyPlaying = "Currently Playing: Hidden";
                    ActiveDevice = "Active Device: Hidden";
                    IsVerified = "Verified: Hidden";
                    Location = "Location: Hidden";
                    Tenure = "Tenure: Hidden";
                    Following = "Following: Hidden";
                    Followers = "Followers: Hidden";
                    Gamepass = "Gamepass: Hidden";
                    Bio = "Bio: Hidden";
                }
                else
                {
                    // Populate user profile details
                    GamerTag = $"Gamertag: {person?.Gamertag ?? "Unknown"}";
                    Xuid = $"XUID: {person?.Xuid ?? "Unknown"}";
                    GamerPic = (person?.DisplayPicRaw?.Replace("&mode=Padding", "")) ?? "pack://application:,,,/Assets/default.png";
                    GamerScore = $"Gamerscore: {person?.GamerScore ?? "Unknown"}";
                    ProfileRep = $"Reputation: {person?.XboxOneRep ?? "Unknown"}";
                    AccountTier = $"Tier: {person?.Detail?.AccountTier ?? "Unknown"}";

                    // Currently playing information
                    var presence = person?.PresenceDetails?.FirstOrDefault();
                    if (presence?.TitleId == null)
                    {
                        CurrentlyPlaying = "Currently Playing: Unknown (No Presence)";
                    }
                    else
                    {
                        var gameTitle = await _xboxRestAPI.Value.GetGameTitleAsync(XUIDOnly, presence.TitleId);
                        CurrentlyPlaying = gameTitle?.Titles?.FirstOrDefault()?.Name ?? $"Currently Playing: Unknown ({presence.TitleId})";
                    }

                    // Retrieve Gamepass Membership Information
                    try
                    {
                        var gpuResponse = await _xboxRestAPI.Value.GetGamepassMembershipAsync(XUIDOnly);
                        Gamepass = $"Gamepass: {gpuResponse?.GamepassMembership ?? gpuResponse?.Data?.GamepassMembership ?? "Unknown"}";
                    }
                    catch
                    {
                        Gamepass = "Gamepass: Unknown";
                    }

                    // Active Device Information
                    ActiveDevice = $"Active Device: {presence?.Device ?? "Unknown"}";

                    // Detailed profile information
                    if (person?.Detail != null)
                    {
                        IsVerified = $"Verified: {person.Detail.IsVerified}";
                        Location = $"Location: {person.Detail.Location ?? "Unknown"}";
                        Tenure = $"Tenure: {person.Detail.Tenure ?? "Unknown"}";
                        Following = $"Following: {person.Detail.FollowingCount}";
                        Followers = $"Followers: {person.Detail.FollowerCount}";
                        Bio = $"Bio: {person.Detail.Bio ?? "No Bio"}";

                        // Handle Watermarks
                        Watermarks.Clear();

                        // Parse Tenure Badge
                        if (int.TryParse(person.Detail.Tenure, out int tenureInt))
                        {
                            string tenureBadge = tenureInt.ToString("D2");
                            Watermarks.Add(new ImageItem { ImageUrl = $@"{BasicXboxAPIUris.WatermarksUrl}tenure/{tenureBadge}.png" });
                        }
                        else
                        {
                            Console.WriteLine("The tenure string is not a valid integer.");
                        }

                        // Add Launch Watermarks
                        if (person.Detail.Watermarks != null)
                        {
                            foreach (var watermark in person.Detail.Watermarks)
                            {
                                Watermarks.Add(new ImageItem { ImageUrl = $@"{BasicXboxAPIUris.WatermarksUrl}launch/{watermark.ToLower()}.png" });
                            }
                        }
                    }
                }

                GrabbedProfile = true;
                _snackbarService.Show("Success", "Profile information grabbed.", ControlAppearance.Success, new SymbolIcon(SymbolRegular.Checkmark24), _snackbarDuration);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                IsLoggedIn = false;
                XAUTHTested = true;
                _snackbarService.Show("401 Unauthorized", "Session expired -- attempting to re-authenticate...", ControlAppearance.Danger, new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
                await TryRecoverAuthAsync();
            }
            catch (Exception ex)
            {
                _snackbarService.Show("Error", "Failed to grab profile information. " + ex.Message, ControlAppearance.Danger, new SymbolIcon(SymbolRegular.ErrorCircle24), _snackbarDuration);
            }
            finally
            {
                _grabProfileInFlight = false;
            }
        }
        #endregion

        /// <summary>
        /// Resets stale Documents\XAU artifacts when the app version changed since the last run.
        /// Runs BEFORE the events/database update checks so their missing state files (meta.json,
        /// xbox_games_sha.txt) make those checks immediately re-download fresh data. Regenerable
        /// caches and logs (events data, title-search database, debug logs) are deleted;
        /// settings.json's other fields and auth.json are NEVER touched -- deleting auth.json
        /// would force every user through an interactive login after each update. The stored
        /// ToolVersion is updated so the reset only happens once per release.
        /// </summary>
        private void ResetStaleDocumentsForVersionChange()
        {
            try
            {
                string currentVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "";
                if (string.IsNullOrEmpty(currentVersion))
                    return;

                // Settings are not loaded yet, so read the stored version straight from the file.
                XAUSettings? stored = null;
                if (File.Exists(SettingsFilePath))
                {
                    try
                    {
                        stored = JsonConvert.DeserializeObject<XAUSettings>(File.ReadAllText(SettingsFilePath));
                    }
                    catch (Exception ex)
                    {
                        DiagLog.Write($"[RESET] could not read stored ToolVersion: {ex.GetType().Name}: {ex.Message}");
                    }
                }
                // The reset runs BEFORE LoadSettings enables DiagLog, so enable it from the
                // stored settings here or the [RESET] decision lines never reach the log.
                if (stored != null)
                    DiagLog.Enabled = stored.EnableDiagnosticsLog;
                string? storedVersion = stored?.ToolVersion;
                if (StoredVersionMatchesCurrent(storedVersion, currentVersion))
                    return;

                string xauPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XAU");
                var stalePaths = new List<string>
                {
                    Path.Combine(xauPath, "events_debug.log"),
                    Path.Combine(xauPath, "Events.zip"),
                    Path.Combine(xauPath, "Events.staging.zip"),
                    Path.Combine(xauPath, "meta.staging.json"),
                    Path.Combine(xauPath, "Events"),
                    Path.Combine(xauPath, "TitleSearch"),
                };

                foreach (string stalePath in stalePaths)
                {
                    try
                    {
                        if (Directory.Exists(stalePath))
                            Directory.Delete(stalePath, recursive: true);
                        else if (File.Exists(stalePath))
                            File.Delete(stalePath);
                    }
                    catch (Exception ex)
                    {
                        DiagLog.Write($"[RESET] could not remove {Path.GetFileName(stalePath)}: {ex.GetType().Name}: {ex.Message}");
                    }
                }

                // Stamp the new version into settings.json (preserving every other field) so the
                // reset fires only once per release, and mirror it into the live Settings object.
                if (File.Exists(SettingsFilePath))
                {
                    lock (SettingsWriteLock)
                    {
                        if (stored != null)
                        {
                            stored.ToolVersion = currentVersion;
                            File.WriteAllText(SettingsFilePath, JsonConvert.SerializeObject(stored));
                        }
                    }
                }
                Settings.ToolVersion = currentVersion;
                DiagLog.Write($"[RESET] Documents\\XAU caches reset for version change {storedVersion} -> {currentVersion}");
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[RESET] version-change reset failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// Version match for the cache reset. Old builds wrote display strings ("XAU - 26.12.18.0")
        /// into settings.json, so find the version token on each side and compare major.minor.build
        /// (the ".0" revision padding must not mismatch). No parsable version on either side falls
        /// back to an exact string compare.
        /// </summary>
        internal static bool StoredVersionMatchesCurrent(string? stored, string current)
        {
            var storedV = ExtractVersion(stored);
            var currentV = ExtractVersion(current);
            if (storedV == null || currentV == null)
                return string.Equals(stored?.Trim(), current.Trim(), StringComparison.Ordinal);
            return storedV.Major == currentV.Major
                && storedV.Minor == currentV.Minor
                && storedV.Build == currentV.Build;

            static System.Version? ExtractVersion(string? text)
            {
                if (string.IsNullOrWhiteSpace(text))
                    return null;
                foreach (string part in text.Split(' ', '-', '—'))
                {
                    string candidate = part.Trim();
                    if (candidate.Length > 0 && char.IsDigit(candidate[0]) &&
                        System.Version.TryParse(candidate, out var parsed) && parsed.Major >= 20)
                        return parsed; // XAU versions are YY.MM.DD; reject stray small numbers
                }
                return null;
            }
        }

        #region Settings

        public static XAUSettings Settings = new();

        private void LoadSettings()
        {
            // A corrupt/truncated settings.json (or a lock from a parallel write) used to crash
            // startup right here. Degrade to defaults instead; the user can still save over it.
            string? settingsJson;
            XAUSettings? settings;
            try
            {
                settingsJson = File.ReadAllText(SettingsFilePath);
                settings = JsonConvert.DeserializeObject<XAUSettings>(settingsJson);
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[SETTINGS] failed to read/deserialise {SettingsFilePath}: {ex.GetType().Name}: {ex.Message} -- continuing with in-memory defaults.");
                _snackbarService.Show(
                    "Settings load failed",
                    "settings.json could not be read; defaults are in use. Saving settings will overwrite the bad file.",
                    ControlAppearance.Caution, new SymbolIcon(SymbolRegular.Warning24), _snackbarDuration);
                return;
            }
            if (settings == null)
            {
                _snackbarService.Show(
                    "Error",
                    "Couldn't load settings.",
                    ControlAppearance.Danger,
                    new SymbolIcon(SymbolRegular.ErrorCircle24)
                );
                return;
            }

            Settings.SettingsVersion = settings.SettingsVersion;
            Settings.ToolVersion = settings.ToolVersion;
            Settings.UnlockAllEnabled = settings.UnlockAllEnabled;
            Settings.AutoSpooferEnabled = settings.AutoSpooferEnabled;
            Settings.AutoLaunchXboxAppEnabled = settings.AutoLaunchXboxAppEnabled;
            Settings.LaunchHidden = settings.LaunchHidden;
            Settings.FakeSignatureEnabled = settings.FakeSignatureEnabled;
            Settings.RegionOverride = settings.RegionOverride;
            Settings.UseAcrylic = settings.UseAcrylic;
            Settings.PrivacyMode = settings.PrivacyMode;
            Settings.OAuthLogin = settings.OAuthLogin;
            Settings.EnableDiagnosticsLog = settings.EnableDiagnosticsLog;
            DiagLog.Enabled = Settings.EnableDiagnosticsLog;
            Settings.AutoGrabEventsToken = settings.AutoGrabEventsToken;
            Settings.CachedEventsToken = settings.CachedEventsToken;
            Settings.EventsTokenObtainedAt = settings.EventsTokenObtainedAt;
            Settings.EventsUserHash = settings.EventsUserHash;
            _eventsUserHash = settings.EventsUserHash;

            // Restore the token class alongside the token: a persisted captured-class token must
            // stay blocked after a restart. Legacy files without the field classify as Unknown.
            _eventsTokenClass = Enum.TryParse<EventsTokenClass>(settings.EventsTokenClass, out var restoredClass)
                ? restoredClass : EventsTokenClass.Unknown;

            // Restore cached events token if it's still fresh
            if (!string.IsNullOrEmpty(settings.CachedEventsToken) && settings.EventsTokenObtainedAt.HasValue)
            {
                var age = DateTime.UtcNow - settings.EventsTokenObtainedAt.Value;
                if (age < EventsTokenMaxAge)
                {
                    AchievementsViewModel.EventsToken = NormalizeEventsToken(settings.CachedEventsToken!);
                    _eventsTokenObtainedAt = settings.EventsTokenObtainedAt.Value;
                    EventsLog($"Restored cached events token (age: {age.TotalHours:F1}h, class: {_eventsTokenClass})");
                }
                else
                {
                    EventsLog($"Cached events token expired (age: {age.TotalHours:F1}h), will re-grab");
                }
            }
        }

        #endregion
    }
}
