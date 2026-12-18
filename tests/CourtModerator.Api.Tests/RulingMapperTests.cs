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
    public void OffTopicRulingKeepsItsToneTier(string tierStr)
    {
        // Topic no longer decides delivery: a polite off-topic message stays Clean.
        var json = $$"""{"tier":"{{tierStr}}","relevant":false,"rationale":"about the weekend","suggested_rewrite":"x"}""";

        var result = RulingMapper.Map(json);

        Assert.Equal(Enum.Parse<MessageTier>(tierStr), result.Tier);
        Assert.False(result.Relevant);
    }

    [Theory]
    [InlineData("Abusive")]
    [InlineData("Crisis")]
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

    private static string Ruling(string tier, string? questionJson) =>
        "{\"tier\":\"" + tier + "\",\"relevant\":true,\"rationale\":\"r\""
        + (questionJson is null ? "" : ",\"question\":" + questionJson) + "}";

    [Fact]
    public void MapsQuestionForCleanTier()
    {
        var r = RulingMapper.Map(Ruling("Clean",
            """{"topic":"work_schedule","about":"other_parent","from":"2026-12-24","to":"2026-12-25"}"""));

        Assert.NotNull(r.Question);
        Assert.Equal("work_schedule", r.Question!.Topic);
        Assert.True(r.Question.AboutOtherParent);
        Assert.Equal(new DateOnly(2026, 12, 24), r.Question.From);
        Assert.Equal(new DateOnly(2026, 12, 25), r.Question.To);
    }

    [Fact]
    public void QuestionWithoutDatesMapsNullDates()
    {
        var r = RulingMapper.Map(Ruling("Clean", """{"topic":"child_support","about":"other_parent"}"""));
        Assert.Null(r.Question!.From);
        Assert.Null(r.Question.To);
    }

    [Fact]
    public void QuestionIgnoredForHeated()
    {
        var r = RulingMapper.Map(Ruling("Heated", """{"topic":"alimony","about":"other_parent"}"""));
        Assert.Null(r.Question);
    }

    [Fact]
    public void MixedMessageHasNoQuestion()
    {
        Assert.Null(RulingMapper.Map(Ruling("Clean", null)).Question);
    }

    [Theory]
    [InlineData("""{"topic":"pets","about":"other_parent"}""")]
    [InlineData("""{"topic":"alimony","about":"someone"}""")]
    [InlineData("""{"topic":"alimony","about":"other_parent","from":"next thursday"}""")]
    public void BadQuestionMapsToNull(string question)
    {
        Assert.Null(RulingMapper.Map(Ruling("Clean", question)).Question);
    }

    [Fact]
    public void SelfQuestionMapsAboutOtherParentFalse()
    {
        var r = RulingMapper.Map(Ruling("Clean", """{"topic":"custody_schedule","about":"self"}"""));
        Assert.False(r.Question!.AboutOtherParent);
    }

    [Fact]
    public void ReversedQuestionDatesAreSwapped()
    {
        var r = RulingMapper.Map(Ruling("Clean",
            """{"topic":"work_schedule","about":"other_parent","from":"2026-12-25","to":"2026-12-24"}"""));
        Assert.Equal(new DateOnly(2026, 12, 24), r.Question!.From);
        Assert.Equal(new DateOnly(2026, 12, 25), r.Question.To);
    }
}
