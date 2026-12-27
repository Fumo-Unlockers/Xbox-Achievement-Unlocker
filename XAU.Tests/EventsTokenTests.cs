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
        // silently dropped (never credited), so only that class must be blocked from firing.
        Assert.True(HomeViewModel.ShouldBlockEventFire(HomeViewModel.EventsTokenClass.CapturedGameSession));
        // The proven OAuth-session exchange path must never be blocked.
        Assert.False(HomeViewModel.ShouldBlockEventFire(HomeViewModel.EventsTokenClass.OAuthSession));
        // Manually pasted tokens and legacy settings files have an unknown origin: allowed.
        Assert.False(HomeViewModel.ShouldBlockEventFire(HomeViewModel.EventsTokenClass.Unknown));
        Assert.False(HomeViewModel.ShouldBlockEventFire(HomeViewModel.EventsTokenClass.None));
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
