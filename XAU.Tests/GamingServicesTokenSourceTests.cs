using Xunit;
using XAU.Services.Spoofer;

namespace XAU.Tests;

public class GamingServicesTokenSourceTests
{
    private static byte[] Record(string identityType, string relyingParty, string token, string notAfter, string uhs, string xid, bool arrayClaims) =>
        System.Text.Encoding.UTF8.GetBytes(
            $$"""
            {
              "IdentityType": "{{identityType}}",
              "RelyingParty": "{{relyingParty}}",
              "TokenData": {
                "Token": "{{token}}",
                "NotAfter": "{{notAfter}}",
                "DisplayClaims": {
                  "xui": {{(arrayClaims
                    ? $"[{{\"uhs\":\"{uhs}\",\"xid\":\"{xid}\"}}]"
                    : $"{{\"uhs\":\"{uhs}\",\"xid\":\"{xid}\"}}")}}
                }
              }
            }
            """);

    [Fact]
    public void ParseRecord_AcceptsFutureDatedXboxliveXtoken()
    {
        var future = DateTimeOffset.UtcNow.AddDays(1).ToString("o");
        var parsed = GamingServicesTokenSource.ParseRecord(Record("Xtoken", "http://xboxlive.com", "TOKENVALUE_0123456789", future, "uhsvalue", "1234567890", arrayClaims: true));

        Assert.NotNull(parsed);
        Assert.Equal("XBL3.0 x=uhsvalue;TOKENVALUE_0123456789", parsed.AuthorizationHeader);
        Assert.Equal("1234567890", parsed.Xuid);
        Assert.True(parsed.ExpiresAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public void ParseRecord_AcceptsObjectFormDisplayClaims()
    {
        var future = DateTimeOffset.UtcNow.AddDays(1).ToString("o");
        var parsed = GamingServicesTokenSource.ParseRecord(Record("Xtoken", "http://xboxlive.com", "TOKENVALUE_0123456789", future, "uhsvalue", "1234567890", arrayClaims: false));

        Assert.NotNull(parsed);
        Assert.Equal("1234567890", parsed.Xuid);
    }

    [Theory]
    [InlineData("Utoken", "http://xboxlive.com")]
    [InlineData("Xtoken", "http://events.xboxlive.com")]
    [InlineData("Ttoken", "http://auth.xboxlive.com")]
    public void ParseRecord_RejectsOtherIdentityTypesAndRelyingParties(string identityType, string relyingParty)
    {
        var future = DateTimeOffset.UtcNow.AddDays(1).ToString("o");
        Assert.Null(GamingServicesTokenSource.ParseRecord(Record(identityType, relyingParty, "TOKENVALUE_0123456789", future, "uhs", "1", arrayClaims: true)));
    }

    [Fact]
    public void ParseRecord_KeepsExpiredTokenWithItsExpiry()
    {
        // ParseRecord is parse-only; expiry filtering happens in ReadTokens/GetSpoofToken.
        var past = DateTimeOffset.UtcNow.AddDays(-1).ToString("o");
        var parsed = GamingServicesTokenSource.ParseRecord(Record("Xtoken", "http://xboxlive.com", "TOKENVALUE_0123456789", past, "uhs", "1", arrayClaims: true));

        Assert.NotNull(parsed);
        Assert.True(parsed.ExpiresAt < DateTimeOffset.UtcNow);
    }
}
