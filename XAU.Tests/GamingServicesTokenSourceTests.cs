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
    public void ParseDecryptedRecord_ParsesXboxliveXtoken()
    {
        var future = DateTimeOffset.UtcNow.AddDays(1).ToString("o");
        var parsed = GamingServicesTokenSource.ParseDecryptedRecord(Record("Xtoken", "http://xboxlive.com", "TOKENVALUE_0123456789", future, "uhsvalue", "1234567890", arrayClaims: true));

        Assert.NotNull(parsed);
        Assert.Equal("Xtoken", parsed.IdentityType);
        Assert.Equal("http://xboxlive.com", parsed.RelyingParty);
        Assert.Equal("TOKENVALUE_0123456789", parsed.Token);
        Assert.Equal("uhsvalue", parsed.Uhs);
        Assert.Equal("1234567890", parsed.Xid);
        Assert.True(parsed.ExpiresAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public void ParseDecryptedRecord_AcceptsObjectFormDisplayClaims()
    {
        var future = DateTimeOffset.UtcNow.AddDays(1).ToString("o");
        var parsed = GamingServicesTokenSource.ParseDecryptedRecord(Record("Xtoken", "http://xboxlive.com", "TOKENVALUE_0123456789", future, "uhsvalue", "1234567890", arrayClaims: false));

        Assert.NotNull(parsed);
        Assert.Equal("1234567890", parsed.Xid);
    }

    [Fact]
    public void ParseDecryptedRecord_ParsesUserTokenRecord()
    {
        // The events-token mint consumes the Utoken/http://auth.xboxlive.com records.
        var future = DateTimeOffset.UtcNow.AddDays(1).ToString("o");
        var parsed = GamingServicesTokenSource.ParseDecryptedRecord(Record("Utoken", "http://auth.xboxlive.com", "USER_TOKEN_0123456789", future, "uhsvalue", "1234567890", arrayClaims: true));

        Assert.NotNull(parsed);
        Assert.Equal("Utoken", parsed.IdentityType);
        Assert.Equal("http://auth.xboxlive.com", parsed.RelyingParty);
    }

    [Fact]
    public void ParseDecryptedRecord_RejectsMalformedRecord()
    {
        Assert.Null(GamingServicesTokenSource.ParseDecryptedRecord(System.Text.Encoding.UTF8.GetBytes("{\"IdentityType\":\"Xtoken\"}")));
        Assert.Null(GamingServicesTokenSource.ParseDecryptedRecord(System.Text.Encoding.UTF8.GetBytes("[1,2,3]")));
    }

    [Fact]
    public void ParseDecryptedRecord_KeepsExpiredTokenWithItsExpiry()
    {
        // ParseDecryptedRecord is parse-only; expiry filtering happens in the selectors.
        var past = DateTimeOffset.UtcNow.AddDays(-1).ToString("o");
        var parsed = GamingServicesTokenSource.ParseDecryptedRecord(Record("Xtoken", "http://xboxlive.com", "TOKENVALUE_0123456789", past, "uhs", "1", arrayClaims: true));

        Assert.NotNull(parsed);
        Assert.True(parsed.ExpiresAt < DateTimeOffset.UtcNow);
    }
}
