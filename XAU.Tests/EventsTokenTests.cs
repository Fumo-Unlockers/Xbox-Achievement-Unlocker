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
}
