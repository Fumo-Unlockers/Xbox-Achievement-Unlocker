using System.Buffers.Text;
using System.Text;
using Newtonsoft.Json.Linq;
using XAU.Services;
using Xunit;

namespace XAU.Tests;

/// <summary>
/// Party-verification for captured events tokens (the 1d9de75 regression fix): the ETW grab
/// must only accept candidates whose JWE header matches a freshly minted events-party
/// reference grant (x5t + first-segment bytes), never the old score-ranked candidates[0].
/// </summary>
public class CapturedTokenPartyValidatorTests
{
    private static string EncodeHeader(object header)
    {
        string json = JObject.FromObject(header).ToString(Newtonsoft.Json.Formatting.None);
        return Base64Url.EncodeToChars(Encoding.UTF8.GetBytes(json)).AsSpan().ToString();
    }

    private static string BuildJwe(object header, string payload = "cGF5bG9hZA", string signature = "c2ln")
        => string.Join('.', EncodeHeader(header), payload, "k1", "k2", signature);

    [Fact]
    public void ExtractJwe_TakesTheSegmentAfterTheLastSemicolon()
    {
        Assert.Equal("tok.en.1.2.3", CapturedTokenPartyValidator.ExtractJwe("x:XBL3.0 x=1234;tok.en.1.2.3"));
        Assert.Equal("tok.en.1.2.3", CapturedTokenPartyValidator.ExtractJwe("XBL3.0 x=1234;tok.en.1.2.3"));
        Assert.Null(CapturedTokenPartyValidator.ExtractJwe(""));
        Assert.Null(CapturedTokenPartyValidator.ExtractJwe(null));
        Assert.Null(CapturedTokenPartyValidator.ExtractJwe("x:XBL3.0 x=1234;"));
    }

    [Fact]
    public void ParseJwe_AcceptsAFiveSegmentJweWithX5t_AndRejectsOtherShapes()
    {
        string jwe = BuildJwe(new { alg = "ES256", x5t = "abc123" });
        var parsed = CapturedTokenPartyValidator.ParseJwe(jwe);
        Assert.NotNull(parsed);
        Assert.Equal("abc123", parsed.Value.X5t);
        Assert.Equal(Encoding.UTF8.GetBytes(jwe.Split('.')[0]), parsed.Value.FirstSegment);

        // Not a JWE: fewer segments, a missing x5t or garbage must be rejected outright --
        // this is what stops arbitrary nearby XBL3.0 strings from passing as events tokens.
        Assert.Null(CapturedTokenPartyValidator.ParseJwe("a.b.c"));
        Assert.Null(CapturedTokenPartyValidator.ParseJwe(BuildJwe(new { alg = "ES256" })));
        Assert.Null(CapturedTokenPartyValidator.ParseJwe("not-a-jwe"));
        Assert.Null(CapturedTokenPartyValidator.ParseJwe(null));
        Assert.Null(CapturedTokenPartyValidator.ParseJwe(""));
    }

    [Fact]
    public void CandidateMatchesReference_RequiresMatchingX5tAndFirstSegment()
    {
        string reference = BuildJwe(new { alg = "ES256", x5t = "thumb-A" });
        string matching = BuildJwe(new { alg = "ES256", x5t = "thumb-A" });
        string differentThumbprint = BuildJwe(new { alg = "ES256", x5t = "thumb-B" });
        string differentHeaderFields = BuildJwe(new { alg = "RS256", x5t = "thumb-A" });

        Assert.True(CapturedTokenPartyValidator.CandidateMatchesReference(matching, reference));
        // A candidate whose header differs in any way (thumbprint or other header fields)
        // must be rejected: it was minted for a different relying party / context.
        Assert.False(CapturedTokenPartyValidator.CandidateMatchesReference(differentThumbprint, reference));
        Assert.False(CapturedTokenPartyValidator.CandidateMatchesReference(differentHeaderFields, reference));
        // A candidate that is not a JWE (e.g. the Xbox app's XAUTH or a marketplace token)
        // can never match, so the grab can no longer win arbitrary nearby tokens.
        Assert.False(CapturedTokenPartyValidator.CandidateMatchesReference("garbage", reference));
        Assert.False(CapturedTokenPartyValidator.CandidateMatchesReference(matching, null));
    }
}
