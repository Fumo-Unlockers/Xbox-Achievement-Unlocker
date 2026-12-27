using XAU.ViewModels.Pages;
using Xunit;

namespace XAU.Tests;

public class EventsTokenTests : IDisposable
{
    public void Dispose()
    {
        AchievementsViewModel.EventsToken = null;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("x:XBL3.0 x=short")]
    [InlineData("XBL3.0 x=1234567890;missing-the-x-prefix-entirely")]
    public void IsEventsTokenValid_ReturnsFalse_ForInvalidTokens(string? token)
    {
        AchievementsViewModel.EventsToken = token;

        Assert.False(HomeViewModel.IsEventsTokenValid());
    }

    [Fact]
    public void IsEventsTokenValid_ReturnsTrue_ForWellFormedToken()
    {
        AchievementsViewModel.EventsToken = "x:XBL3.0 x=1234567890;" + new string('a', 40);

        Assert.True(HomeViewModel.IsEventsTokenValid());
    }

    [Fact]
    public void IsEventsTokenExpired_ReturnsFalse_WhenNoTimestampRecorded()
    {
        Assert.False(HomeViewModel.IsEventsTokenExpired());
    }

    [Theory]
    [InlineData("XBL3.0 x=1234567890;bare-captured-token", "x:XBL3.0 x=1234567890;bare-captured-token")]
    [InlineData("x:XBL3.0 x=1234567890;already-prefixed", "x:XBL3.0 x=1234567890;already-prefixed")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void NormalizeEventsToken_AddsMissingX_Prefix(string? input, string? expected)
    {
        Assert.Equal(expected, HomeViewModel.NormalizeEventsToken(input!));
    }

    [Fact]
    public void NormalizeEventsToken_SanitizesWellFormedTokensWithoutChange()
    {
        // 5 base64url segments separated by dots, the real token shape: sanitization must
        // be a no-op (mints and party-verified captures pass through here).
        string jwe = string.Join('.', new[] { "eyJhbGciOiJSU0EtT0FFUCIsImVuYyI6IkExMjhDQkMtSFMyNTYiLCJ4NXQiOiJUajBH", "abc", "def", "ghi", "0pDr1gBq0F-w" });
        string token = "x:XBL3.0 x=1234567890;" + jwe;
        Assert.Equal(token, HomeViewModel.NormalizeEventsToken(token));
    }

    [Fact]
    public void NormalizeEventsToken_StripsTrailingHeaderTextMergedIntoTheTag()
    {
        // Field report: "Content_Type" appended after the JWE. Every character of it is a
        // legal base64url character, so it merges into segment 5; the header-name marker cut
        // is what removes it.
        string token = "x:XBL3.0 x=1234567890;eyJhbGciOiJSU0EtT0FFUCIsImVuYyI6IkExMjhDQkMtSFMyNTYiLCJ4NXQiOiJUajBH.abc.def.ghi.0pDr1gBq0F-wContent-Type";
        Assert.Equal(
            "x:XBL3.0 x=1234567890;eyJhbGciOiJSU0EtT0FFUCIsImVuYyI6IkExMjhDQkMtSFMyNTYiLCJ4NXQiOiJUajBH.abc.def.ghi.0pDr1gBq0F-w",
            HomeViewModel.NormalizeEventsToken(token));
    }

    [Fact]
    public void NormalizeEventsToken_DropsSegmentsBeyondTheFifth()
    {
        string token = "x:XBL3.0 x=1234567890;eyJhbGciOiJSU0EtT0FFUCIsImVuYyI6IkExMjhDQkMtSFMyNTYiLCJ4NXQiOiJUajBH.abc.def.ghi.0pDr1gBq0F-w.junkseg";
        Assert.Equal(
            "x:XBL3.0 x=1234567890;eyJhbGciOiJSU0EtT0FFUCIsImVuYyI6IkExMjhDQkMtSFMyNTYiLCJ4NXQiOiJUajBH.abc.def.ghi.0pDr1gBq0F-w",
            HomeViewModel.NormalizeEventsToken(token));
    }

    [Fact]
    public void NormalizeEventsToken_RemovesCommasFromTheUserHashSlot()
    {
        // Field report: a stray comma after "x:XBL3.0 x=" from JSON capture context.
        string token = "x:XBL3.0 x=,1234567890;eyJhbGciOiJSU0EtT0FFUCIsImVuYyI6IkExMjhDQkMtSFMyNTYiLCJ4NXQiOiJUajBH.abc.def.ghi.0pDr1gBq0F-w";
        Assert.Equal(
            "x:XBL3.0 x=1234567890;eyJhbGciOiJSU0EtT0FFUCIsImVuYyI6IkExMjhDQkMtSFMyNTYiLCJ4NXQiOiJUajBH.abc.def.ghi.0pDr1gBq0F-w",
            HomeViewModel.NormalizeEventsToken(token));
    }

    [Fact]
    public void TryApplyCapturedEventsToken_NormalizesCapturedTicket()
    {
        string? current = null;
        var obtained = DateTime.MinValue;

        bool applied = HomeViewModel.TryApplyCapturedEventsToken(
            "XBL3.0 x=1234567890;" + new string('a', 40), ref current, ref obtained, DateTime.UtcNow);

        Assert.True(applied);
        // TryApplyCapturedEventsToken writes through its ref param (the callers pass the static
        // EventsToken), so mirror that here: assign and validate what the app would store.
        AchievementsViewModel.EventsToken = current;

        Assert.True(HomeViewModel.IsEventsTokenValid());
    }

    [Fact]
    public void ShouldBlockEventFire_BlocksOnlyCapturedGameSessionTokens()
    {
        // Captured game-session tickets are accepted by the events endpoint with 200/acc:1 but
        // silently dropped (never credited), so that class must be blocked from firing.
        Assert.True(HomeViewModel.ShouldBlockEventFire(HomeViewModel.EventsTokenClass.CapturedGameSession));
        // The Gaming Services cache exchange mints the same accepted-but-dropped behavior
        // (proven ~600 accepted fires, zero credits), so it is blocked like a capture.
        Assert.True(HomeViewModel.ShouldBlockEventFire(HomeViewModel.EventsTokenClass.CacheExchange));
        // The proven OAuth-session exchange path must never be blocked.
        Assert.False(HomeViewModel.ShouldBlockEventFire(HomeViewModel.EventsTokenClass.OAuthSession));
        // Manually pasted tokens and legacy settings files have an unknown origin: allowed.
        Assert.False(HomeViewModel.ShouldBlockEventFire(HomeViewModel.EventsTokenClass.Unknown));
        Assert.False(HomeViewModel.ShouldBlockEventFire(HomeViewModel.EventsTokenClass.None));
    }

    [Theory]
    [InlineData(HomeViewModel.EventsTokenClass.CapturedGameSession, false)]
    [InlineData(HomeViewModel.EventsTokenClass.CacheExchange, false)]
    [InlineData(HomeViewModel.EventsTokenClass.OAuthSession, true)]
    [InlineData(HomeViewModel.EventsTokenClass.Unknown, true)]
    [InlineData(HomeViewModel.EventsTokenClass.None, true)]
    public void EventFiresAllowedFor_MatchesTheBlockedFirePolicy(HomeViewModel.EventsTokenClass cls, bool allowed)
    {
        Assert.Equal(allowed, !HomeViewModel.ShouldBlockEventFire(cls));
    }

    [Theory]
    [InlineData(true, "1234567890", false, true)]
    [InlineData(false, "1234567890", false, false)]
    [InlineData(true, "", false, false)]
    [InlineData(true, "   ", false, false)]
    [InlineData(true, null, false, false)]
    [InlineData(true, "1234567890", true, false)]
    public void IsTokenAcquisitionAvailable_RequiresLoginKnownXuidAndIdle(
        bool loggedIn, string? xuid, bool acquisitionRunning, bool expected)
    {
        Assert.Equal(expected, HomeViewModel.IsTokenAcquisitionAvailable(loggedIn, xuid, acquisitionRunning));
    }

    [Fact]
    public void ShouldBlockEventFire_AllowsAPartyVerifiedCapture()
    {
        // A capture verified against a freshly minted events-party reference credits (the
        // November behavior restored); only unverified captured classes stay blocked.
        Assert.False(HomeViewModel.ShouldBlockEventFire(HomeViewModel.EventsTokenClass.CapturedPartyVerified));
    }

    [Theory]
    [InlineData(HomeViewModel.EventsTokenClass.OAuthSession, "OAuthSession")]
    [InlineData(HomeViewModel.EventsTokenClass.CapturedPartyVerified, "CapturedPartyVerified")]
    [InlineData(HomeViewModel.EventsTokenClass.CapturedGameSession, "CapturedGameSession")]
    [InlineData(HomeViewModel.EventsTokenClass.CacheExchange, "CacheExchange")]
    [InlineData(HomeViewModel.EventsTokenClass.Unknown, "Unknown (manually supplied)")]
    [InlineData(HomeViewModel.EventsTokenClass.None, "None")]
    public void DescribeEventsTokenClass_NamesTheClassNeatly(
        HomeViewModel.EventsTokenClass cls, string expected)
    {
        Assert.Equal(expected, HomeViewModel.DescribeEventsTokenClass(cls));
    }

    [Fact]
    public void DescribeEventFirePolicy_BlockedClassesStateBlocked()
    {
        Assert.Contains("BLOCKED", HomeViewModel.DescribeEventFirePolicy(HomeViewModel.EventsTokenClass.CacheExchange));
        Assert.Contains("BLOCKED", HomeViewModel.DescribeEventFirePolicy(HomeViewModel.EventsTokenClass.CapturedGameSession));
        Assert.Contains("allowed", HomeViewModel.DescribeEventFirePolicy(HomeViewModel.EventsTokenClass.OAuthSession));
    }

    [Fact]
    public void FormatGrantExpiry_FutureGrantShowsExpiry_PastOrMissingShowsFallback()
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        Assert.StartsWith("expires ", HomeViewModel.FormatGrantExpiry(now.AddHours(1), now));
        Assert.Equal("expires: unknown/expired", HomeViewModel.FormatGrantExpiry(now.AddHours(-1), now));
        Assert.Equal("expires: unknown/expired", HomeViewModel.FormatGrantExpiry(null, now));
    }

    [Fact]
    public void ComposeEventsTokenClassStatus_NoTokenPromptsAcquisition()
    {
        string status = HomeViewModel.ComposeEventsTokenClassStatus(
            HomeViewModel.EventsTokenClass.None, hasToken: false, null, DateTime.UtcNow);
        Assert.Contains("No events token", status);
    }

    [Fact]
    public void ComposeEventsTokenClassStatus_WithTokenShowsClassExpiryAndFirePolicy()
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        string status = HomeViewModel.ComposeEventsTokenClassStatus(
            HomeViewModel.EventsTokenClass.OAuthSession, hasToken: true, now.AddHours(1), now);

        Assert.Contains("OAuthSession", status);
        Assert.Contains("expires ", status);
        Assert.Contains("event fires allowed", status);

        string blocked = HomeViewModel.ComposeEventsTokenClassStatus(
            HomeViewModel.EventsTokenClass.CacheExchange, hasToken: true, now.AddHours(1), now);
        Assert.Contains("CacheExchange", blocked);
        Assert.Contains("BLOCKED", blocked);
    }

    [Fact]
    public void SetEventsTokenClass_UpdatesCurrentClass()
    {
        var original = HomeViewModel.CurrentEventsTokenClass;
        try
        {
            HomeViewModel.SetEventsTokenClass(HomeViewModel.EventsTokenClass.CapturedGameSession);
            Assert.Equal(HomeViewModel.EventsTokenClass.CapturedGameSession, HomeViewModel.CurrentEventsTokenClass);
        }
        finally
        {
            HomeViewModel.SetEventsTokenClass(original);
        }
    }

    [Theory]
    [InlineData("CapturedGameSession", HomeViewModel.EventsTokenClass.CapturedGameSession)]
    [InlineData("CapturedPartyVerified", HomeViewModel.EventsTokenClass.CapturedPartyVerified)]
    [InlineData("CacheExchange", HomeViewModel.EventsTokenClass.CacheExchange)]
    [InlineData("OAuthSession", HomeViewModel.EventsTokenClass.OAuthSession)]
    [InlineData("Unknown", HomeViewModel.EventsTokenClass.Unknown)]
    [InlineData("None", HomeViewModel.EventsTokenClass.None)]
    [InlineData(null, HomeViewModel.EventsTokenClass.Unknown)]
    [InlineData("NotARealClass", HomeViewModel.EventsTokenClass.Unknown)]
    public void EventsTokenClassParsing_MatchesPersistedRoundTrip(string? persisted, HomeViewModel.EventsTokenClass expected)
    {
        // Mirrors the restore logic in HomeViewModel: unknown/missing values fall back to Unknown.
        var parsed = Enum.TryParse<HomeViewModel.EventsTokenClass>(persisted, out var restored)
            ? restored
            : HomeViewModel.EventsTokenClass.Unknown;

        Assert.Equal(expected, parsed);
    }
}
