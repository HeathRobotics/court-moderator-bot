using CourtModerator.Api.Worker;

namespace CourtModerator.Api.Tests;

public sealed class SmsCopyTests
{
    [Fact]
    public void RelayPrefixesTheSenderName() =>
        Assert.Equal("Stephanie: Can we switch pickup to 5:30?", SmsCopy.Relay("Stephanie", "Can we switch pickup to 5:30?"));

    [Fact]
    public void HeatedOfferWithRewriteListsAllThreeOptions()
    {
        var body = SmsCopy.RephraseOffer("Calmer version");
        Assert.Contains("Calmer version", body);
        Assert.Contains(
            "Reply 1 to write your own message, 2 to send the suggested version, or 3 to send yours as written.",
            body);
    }

    [Fact]
    public void HeatedOfferWithoutRewriteOffersOneOrThreeNeverTwo()
    {
        var body = SmsCopy.RephraseOffer(null);
        Assert.Contains("Reply 1 to write your own message, or 3 to send yours as written.", body);
        Assert.DoesNotContain("2", body);
    }

    [Theory]
    [InlineData("Calmer version")]
    [InlineData(null)]
    public void HeatedOfferDoesNotClaimItWillBeForwarded(string? rewrite)
    {
        var body = SmsCopy.RephraseOffer(rewrite);
        Assert.DoesNotContain("before it is forwarded", body);
        Assert.Contains("has not been sent", body);
    }

    [Fact]
    public void BlockedOfferKeepsOneOrTwoOnly()
    {
        var body = SmsCopy.BlockedRephrase("Neutral version");
        Assert.Contains(SmsCopy.RephraseOptions, body);
        Assert.Equal("Reply 1 to write your own message, or 2 to send the suggested version.", SmsCopy.RephraseOptions);
        Assert.DoesNotContain("3", body);
    }
}
