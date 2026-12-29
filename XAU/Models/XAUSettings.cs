public class XAUSettings
{
    public string? SettingsVersion { get; set; }
    public string? ToolVersion { get; set; }
    public bool UnlockAllEnabled { get; set; }
    public bool AutoSpooferEnabled { get; set; }
    public bool AutoLaunchXboxAppEnabled { get; set; }
    public bool LaunchHidden { get; set; }
    public bool FakeSignatureEnabled { get; set; }
    public bool RegionOverride { get; set; }
    public bool UseAcrylic { get; set; }
    public bool PrivacyMode { get; set; }
    // Hide titles without any achievements (0/0: demos, Win32 titles) from the games list.
    public bool HideEmptyGames { get; set; } = true;
    public bool OAuthLogin { get; set; }
    public bool AutoGrabEventsToken { get; set; }
    // Account and stat diagnostics are opt-in. Explicitly enabled settings remain enabled.
    public bool EnableDiagnosticsLog { get; set; } = false;
    public string? CachedEventsToken { get; set; }
    public DateTime? EventsTokenObtainedAt { get; set; }
    public string? EventsUserHash { get; set; }
    // Where the cached events token came from: None, CapturedGameSession, OAuthSession, Unknown.
    // CapturedGameSession tokens are blocked from event-based fires (accepted by Xbox, never credited).
    public string? EventsTokenClass { get; set; }
}
