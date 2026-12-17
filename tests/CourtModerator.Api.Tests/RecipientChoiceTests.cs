using CourtModerator.Api.Inbound;

namespace CourtModerator.Api.Tests;

public sealed class RecipientChoiceTests
{
    private static readonly CaseOption Alice = new(Guid.NewGuid(), "4821", "Alice");
    private static readonly CaseOption Stephanie = new(Guid.NewGuid(), "1234", "Stephanie");
    private static readonly IReadOnlyList<CaseOption> Two = RecipientChoice.Order([Stephanie, Alice]);

    [Fact]
    public void OrderSortsByNameThenShortId()
    {
        var a2 = new CaseOption(Guid.NewGuid(), "2000", "alice");
        var ordered = RecipientChoice.Order([Stephanie, Alice, a2]);
        Assert.Equal(["2000", "4821", "1234"], ordered.Select(o => o.ShortId));
    }

    [Fact]
    public void CaseIdPrefixSelectsCase()
    {
        var m = RecipientChoice.ParsePrefix("#1234 running late", Two);
        Assert.NotNull(m);
        Assert.Equal(Stephanie, m!.Option);
        Assert.Equal("running late", m.Remainder);
        Assert.Equal("case-id", m.RoutedBy);
    }

    [Fact]
    public void CaseIdAloneHasEmptyRemainder()
    {
        var m = RecipientChoice.ParsePrefix("  #4821", Two);
        Assert.Equal(Alice, m!.Option);
        Assert.Equal("", m.Remainder);
    }

    [Fact]
    public void NamePrefixSelectsCaseIgnoringCase()
    {
        var m = RecipientChoice.ParsePrefix("alice: running late", Two);
        Assert.Equal(Alice, m!.Option);
        Assert.Equal("running late", m.Remainder);
        Assert.Equal("name", m.RoutedBy);
    }

    [Fact]
    public void UnrelatedColonPrefixIsNotStripped()
    {
        Assert.Null(RecipientChoice.ParsePrefix("Note: pickup at 5", Two));
        Assert.Null(RecipientChoice.ParsePrefix("Note: pickup at 5", [Alice]));
    }

    [Fact]
    public void NamePrefixDoesNotSpanNewline()
    {
        Assert.Null(RecipientChoice.ParsePrefix("Alice\nhello: there", Two));
    }

    [Fact]
    public void UnknownCaseIdIsNotAMatch() => Assert.Null(RecipientChoice.ParsePrefix("#9999 hi", Two));

    [Fact]
    public void FiveDigitIdIsNotAMatch() => Assert.Null(RecipientChoice.ParsePrefix("#12345 hi", Two));

    [Fact]
    public void DuplicateNamePrefixIsNotAMatch()
    {
        var a2 = new CaseOption(Guid.NewGuid(), "2000", "Alice");
        Assert.Null(RecipientChoice.ParsePrefix("Alice: hi", RecipientChoice.Order([Alice, a2])));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1)")]
    [InlineData("Alice")]
    [InlineData(" ALICE ")]
    [InlineData("1) Alice")]
    [InlineData("1 alice")]
    public void AnswersAcceptNumberNameAndBoth(string reply) =>
        Assert.Equal(Alice, RecipientChoice.MatchAnswer(reply, Two));

    [Theory]
    [InlineData("2", "Stephanie")]
    [InlineData("3", null)]
    [InlineData("Bob", null)]
    [InlineData("Alcie", null)]
    [InlineData("1) Stephanie", null)]
    [InlineData("0", null)]
    public void OtherAnswers(string reply, string? expected) =>
        Assert.Equal(expected, RecipientChoice.MatchAnswer(reply, Two)?.OtherName);

    [Fact]
    public void DuplicateNamesNeedTheNumber()
    {
        var a1 = new CaseOption(Guid.NewGuid(), "2000", "Alice");
        var a2 = new CaseOption(Guid.NewGuid(), "4821", "Alice");
        var ordered = RecipientChoice.Order([a2, a1]);
        Assert.Null(RecipientChoice.MatchAnswer("Alice", ordered));
        Assert.Equal(a2, RecipientChoice.MatchAnswer("2", ordered));
        Assert.Equal(a2, RecipientChoice.MatchAnswer("2) Alice", ordered));
    }

    [Theory]
    [InlineData("#4821")]
    [InlineData(" #4821 ")]
    [InlineData("Alice (#4821)")]
    [InlineData("alice (#4821)")]
    [InlineData("1) Alice (#4821)")]
    public void AnswersAcceptCaseIdAndNameWithCaseId(string reply) =>
        Assert.Equal(Alice, RecipientChoice.MatchAnswer(reply, Two));

    [Theory]
    [InlineData("#9999")]
    [InlineData("Stephanie (#4821)")]
    [InlineData("#48211")]
    public void MismatchedCaseIdAnswersAreNotAMatch(string reply) =>
        Assert.Null(RecipientChoice.MatchAnswer(reply, Two));

    [Fact]
    public void DuplicateNamesCanBeAnsweredWithTheCaseId()
    {
        var a1 = new CaseOption(Guid.NewGuid(), "2000", "Alice");
        var a2 = new CaseOption(Guid.NewGuid(), "4821", "Alice");
        var ordered = RecipientChoice.Order([a2, a1]);
        Assert.Equal(a2, RecipientChoice.MatchAnswer("Alice (#4821)", ordered));
        Assert.Equal(a1, RecipientChoice.MatchAnswer("#2000", ordered));
    }
}
