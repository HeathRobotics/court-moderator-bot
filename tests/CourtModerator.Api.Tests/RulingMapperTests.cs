using CourtModerator.Api.Domain;
using CourtModerator.Api.Moderation;

namespace CourtModerator.Api.Tests;

/// <summary>
/// Unit tests for the pure static RulingMapper. Each known tier is tested,
/// plus the null/empty suggested_rewrite handling.
/// </summary>
public sealed class RulingMapperTests
{
    [Theory]
    [InlineData("Clean",    true)]
    [InlineData("Heated",   true)]
    [InlineData("Abusive",  false)]
    [InlineData("OffTopic", false)]
    [InlineData("Crisis",   false)]
    public void MapsAllTiers(string tierStr, bool relevant)
    {
        var json = $$"""{"tier":"{{tierStr}}","relevant":{{(relevant ? "true" : "false")}},"rationale":"test","suggested_rewrite":null}""";

        var result = RulingMapper.Map(json);

        Assert.Equal(Enum.Parse<MessageTier>(tierStr), result.Tier);
        Assert.Equal(relevant, result.Relevant);
        Assert.Equal("test", result.Rationale);
        Assert.Null(result.SuggestedRewrite);
    }

    [Fact]
    public void MapsNonNullSuggestedRewrite()
    {
        const string json =
            """{"tier":"Heated","relevant":true,"rationale":"tone","suggested_rewrite":"Please schedule pick-up at 3 PM."}""";

        var result = RulingMapper.Map(json);

        Assert.Equal(MessageTier.Heated, result.Tier);
        Assert.Equal("Please schedule pick-up at 3 PM.", result.SuggestedRewrite);
    }

    [Fact]
    public void MapsEmptySuggestedRewriteToNull()
    {
        const string json =
            """{"tier":"Clean","relevant":true,"rationale":"ok","suggested_rewrite":""}""";

        var result = RulingMapper.Map(json);

        Assert.Null(result.SuggestedRewrite);
    }

    [Fact]
    public void ThrowsOnUnrecognisedTier()
    {
        const string json =
            """{"tier":"Unknown","relevant":true,"rationale":"?","suggested_rewrite":null}""";

        Assert.Throws<InvalidOperationException>(() => RulingMapper.Map(json));
    }

    [Theory]
    [InlineData("Clean")]
    [InlineData("Heated")]
    public void IrrelevantCleanOrHeatedBecomesOffTopic(string tierStr)
    {
        var json = $$"""{"tier":"{{tierStr}}","relevant":false,"rationale":"about the new boyfriend","suggested_rewrite":"x"}""";

        var result = RulingMapper.Map(json);

        Assert.Equal(MessageTier.OffTopic, result.Tier);
        Assert.False(result.Relevant);
    }

    [Theory]
    [InlineData("Abusive")]
    [InlineData("Crisis")]
    [InlineData("OffTopic")]
    public void IrrelevantSevereTiersAreKept(string tierStr)
    {
        var json = $$"""{"tier":"{{tierStr}}","relevant":false,"rationale":"r"}""";

        Assert.Equal(Enum.Parse<MessageTier>(tierStr), RulingMapper.Map(json).Tier);
    }

    [Fact]
    public void CrisisRewriteIsDiscarded()
    {
        const string json = """{"tier":"Crisis","relevant":true,"rationale":"danger","suggested_rewrite":"softened"}""";

        Assert.Null(RulingMapper.Map(json).SuggestedRewrite);
    }
}
