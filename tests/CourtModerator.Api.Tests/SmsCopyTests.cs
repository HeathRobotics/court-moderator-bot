using CourtModerator.Api.Inbound;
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

    private static CaseOption Opt(string name, string id = "1000") => new(Guid.NewGuid(), id, name);

    [Fact]
    public void WhichPersonListsTwoOptions() =>
        Assert.Equal(
            "Do you mean to send this message to 1) Alice or 2) Stephanie? Reply with the number or name.",
            SmsCopy.WhichPerson([Opt("Alice"), Opt("Stephanie")]));

    [Fact]
    public void WhichPersonListsThreeOptions() =>
        Assert.Equal(
            "Do you mean to send this message to 1) A, 2) B or 3) C? Reply with the number or name.",
            SmsCopy.WhichPerson([Opt("A"), Opt("B"), Opt("C")]));

    [Fact]
    public void WhichPersonDisambiguatesDuplicateNames() =>
        Assert.Equal(
            "Do you mean to send this message to 1) Alice (#4821) or 2) Alice (#2000)? Reply with the number or name.",
            SmsCopy.WhichPerson([Opt("Alice", "4821"), Opt("Alice", "2000")]));

    [Fact]
    public void RoutingCopyIsExact()
    {
        Assert.Equal("Court Moderator: Bob hasn't joined yet. Your message was not sent.", SmsCopy.NotJoinedYet("Bob"));
        Assert.Equal("Court Moderator: you don't have an open case, so this message was not sent.", SmsCopy.NoOpenCase);
        Assert.Equal("Court Moderator: this number is for invited members. Learn more at portal.heathrobotics.io. Reply STOP to opt out.", SmsCopy.UnknownSender);
        Assert.Equal("Court Moderator: your earlier message wasn't sent because we didn't hear which person it was for.", SmsCopy.RoutingExpired);
        Assert.Equal("Court Moderator: your earlier message wasn't sent because you sent a new one before choosing a person.", SmsCopy.RoutingAbandoned);
        Assert.Equal("Court Moderator: your message to Bob was empty, so nothing was sent.", SmsCopy.EmptyAfterPrefix("Bob"));
        Assert.Equal(" To pick a person, start with #<case ID> or their name and a colon.", SmsCopy.HelpMultiCaseSuffix);
        Assert.Equal("Court Moderator: that join code isn't valid. Ask for a new one.", SmsCopy.JoinInvalid);
        Assert.Equal("Court Moderator: you're signed up for case messages. Msg frequency varies. Msg & data rates may apply. Reply HELP for help, STOP to opt out.", SmsCopy.OptInConfirmation);
        Assert.Equal("Court Moderator: Bob joined your case #4821.", SmsCopy.JoinedNotice("Bob", "4821"));
        Assert.Equal("Court Moderator: your sign-in code is 123456. It expires in 10 minutes. If you didn't request it, ignore this text.", SmsCopy.SignInCode("123456"));
    }
}
