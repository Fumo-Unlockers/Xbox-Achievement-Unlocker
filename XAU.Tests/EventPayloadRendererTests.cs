using System.Globalization;
using Newtonsoft.Json.Linq;
using XAU.Services;
using Xunit;

namespace XAU.Tests;

public class EventPayloadRendererTests
{
    private static readonly DateTime Timestamp = new(2026, 10, 28, 12, 0, 0, DateTimeKind.Utc);
    private const string Template = "{\"ver\":\"4.0\",\"name\":\"test\",\"time\":\"REPLACETIME\",\"ext\":{},\"data\":{},\"value\":VALUE,\"xuid\":\"REPLACEXUID\",\"seq\":REPLACESEQ}";

    private static JObject Replace(int value) => new()
    {
        ["Replacement1"] = new JObject
        {
            ["ReplacementType"] = "Replace", ["Target"] = "VALUE", ["Replacement"] = value
        }
    };

    [Fact]
    public void LegacyMappingRendersOneRequest()
    {
        var bodies = EventPayloadRenderer.Render(Template, Replace(17), "281474976710656", Timestamp);

        var body = JObject.Parse(Assert.Single(bodies));
        Assert.Equal(17, body.Value<int>("value"));
        Assert.Equal("281474976710656", body.Value<string>("xuid"));
        Assert.Equal(Timestamp, body.Value<DateTime>("time"));
        Assert.Equal(new DateTimeOffset(Timestamp).ToUnixTimeSeconds(), body.Value<long>("seq"));
    }

    [Fact]
    public void WrappedMappingRendersIndependentOrderedRequestsWithSharedSession()
    {
        var mapping = new JObject { ["Request1"] = Replace(1), ["Request2"] = Replace(2) };
        string template = Template.Replace("\"data\":{}", "\"data\":{\"session\":\"REPLACESESSIONGUID\"}");

        var bodies = EventPayloadRenderer.Render(template, mapping, "1", Timestamp);

        Assert.Equal(2, bodies.Count);
        var first = JObject.Parse(bodies[0]);
        var second = JObject.Parse(bodies[1]);
        Assert.Equal(1, first.Value<int>("value"));
        Assert.Equal(2, second.Value<int>("value"));
        string? session = first["data"]?.Value<string>("session");
        Assert.True(Guid.TryParse(session, out _));
        Assert.Equal(session, second["data"]?.Value<string>("session"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Request2\":{\"Replacement1\":{\"ReplacementType\":\"Replace\",\"Target\":\"VALUE\",\"Replacement\":1}}}")]
    [InlineData("{\"Request1\":{\"Replacement1\":{\"ReplacementType\":\"Replace\",\"Target\":\"VALUE\",\"Replacement\":1}},\"Name\":\"research\"}")]
    [InlineData("{\"Request2\":{\"Replacement1\":{\"ReplacementType\":\"Replace\",\"Target\":\"VALUE\",\"Replacement\":2}},\"Request1\":{\"Replacement1\":{\"ReplacementType\":\"Replace\",\"Target\":\"VALUE\",\"Replacement\":1}}}")]
    [InlineData("{\"Replacement1\":\"invalid\"}")]
    [InlineData("{\"Replacement1\":{\"ReplacementType\":\"Unknown\",\"Target\":\"VALUE\"}}")]
    public void MalformedMappingsAreRejected(string json)
    {
        Assert.ThrowsAny<Exception>(() => EventPayloadRenderer.Render(Template, JObject.Parse(json), "1", Timestamp));
    }

    [Fact]
    public void InvalidLaterRequestPreventsRenderingAnySequence()
    {
        var mapping = new JObject { ["Request1"] = Replace(1), ["Request2"] = Replace(2) };
        ((JObject)mapping["Request2"]!["Replacement1"]!)["Replacement"] = "not-json";

        Assert.ThrowsAny<Exception>(() => EventPayloadRenderer.Render(Template, mapping, "1", Timestamp));
    }

    [Fact]
    public void FloatReplacementUsesInvariantDecimalSeparator()
    {
        var prior = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var mapping = JObject.Parse("{\"Replacement1\":{\"ReplacementType\":\"RangeFloat\",\"Target\":\"VALUE\",\"Min\":1.25,\"Max\":1.25}}");

            var body = JObject.Parse(Assert.Single(EventPayloadRenderer.Render(Template, mapping, "1", Timestamp)));

            Assert.Equal(1.25, body.Value<double>("value"));
        }
        finally
        {
            CultureInfo.CurrentCulture = prior;
        }
    }
}
