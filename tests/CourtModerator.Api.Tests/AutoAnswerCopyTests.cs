using CourtModerator.Api.Domain;
using CourtModerator.Api.Facts;
using CourtModerator.Api.Moderation;

namespace CourtModerator.Api.Tests;

public sealed class AutoAnswerCopyTests
{
    private const string Zone = "America/New_York";
    private const string Answer = "Stephanie will be working 4:30 PM to 10 PM on Thursday December 17th 2026";

    private static readonly Party Todd = new() { Id = Guid.NewGuid(), DisplayName = "Todd" };
    private static readonly Party Stephanie = new() { Id = Guid.NewGuid(), DisplayName = "Stephanie" };

    // Dec 11 03:00 UTC is still Dec 10 in New York: the date is shown in the case time zone.
    private static CaseFact Source(Party subject, string topic = FactTopics.WorkSchedule) => new()
    {
        Id = Guid.NewGuid(), Topic = topic, SubjectPartyId = subject.Id,
        SourceSentAt = new DateTimeOffset(2026, 12, 11, 3, 0, 0, TimeSpan.Zero),
    };

    private static readonly FactQuestion ThursdayQuestion =
        new(FactTopics.WorkSchedule, true, new DateOnly(2026, 12, 17), null);

    [Fact]
    public void AskerCopyExact()
    {
        Assert.Equal(
            "Based on prior conversations I believe the answer to your question is that Stephanie will be working 4:30 PM to 10 PM on Thursday December 17th 2026. (From Stephanie's message on Dec 10.)",
            AutoAnswerCopy.ForAsker(Answer + ".", Todd, Source(Stephanie), Stephanie, Zone));
    }

    [Fact]
    public void AskerCopyYourMessage()
    {
        Assert.Equal(
            "Based on prior conversations I believe the answer to your question is that Todd has the children on Saturday December 19th. (From your message on Dec 10.)",
            AutoAnswerCopy.ForAsker("Todd has the children on Saturday December 19th", Todd,
                Source(Todd, FactTopics.CustodySchedule), Todd, Zone));
    }

    [Fact]
    public void OnlyOneTrailingPeriodIsStripped()
    {
        Assert.EndsWith("Dec 17th.... (From Stephanie's message on Dec 10.)",
            AutoAnswerCopy.ForAsker("Stephanie is working Dec 17th....", Todd, Source(Stephanie), Stephanie, Zone));
    }

    [Fact]
    public void OtherCopyExact()
    {
        Assert.Equal(
            "Court Moderator answered Todd's question about your Thursday schedule from your message on Dec 10: Stephanie will be working 4:30 PM to 10 PM on Thursday December 17th 2026. Reply if that's wrong.",
            AutoAnswerCopy.ForOther(Answer + ".", Todd, Stephanie, Source(Stephanie), Stephanie, ThursdayQuestion, Zone));
    }

    [Fact]
    public void OtherCopyWhenSourceIsAsker()
    {
        Assert.Equal(
            "Court Moderator answered Todd's question about your custody schedule from Todd's message on Dec 10: Todd has the children on Saturday December 19th. Reply if that's wrong.",
            AutoAnswerCopy.ForOther("Todd has the children on Saturday December 19th", Todd, Stephanie,
                Source(Todd, FactTopics.CustodySchedule), Todd,
                new FactQuestion(FactTopics.CustodySchedule, true, new DateOnly(2026, 12, 19), null), Zone));
    }

    [Fact]
    public void WorkScheduleWithoutSingleDateSaysWorkSchedule()
    {
        var range = new FactQuestion(FactTopics.WorkSchedule, true, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 18));
        Assert.Contains("about your work schedule from",
            AutoAnswerCopy.ForOther(Answer, Todd, Stephanie, Source(Stephanie), Stephanie, range, Zone));
        var none = new FactQuestion(FactTopics.WorkSchedule, true, null, null);
        Assert.Contains("about your work schedule from",
            AutoAnswerCopy.ForOther(Answer, Todd, Stephanie, Source(Stephanie), Stephanie, none, Zone));
        var same = new FactQuestion(FactTopics.WorkSchedule, true, new DateOnly(2026, 12, 17), new DateOnly(2026, 12, 17));
        Assert.Contains("about your Thursday schedule from",
            AutoAnswerCopy.ForOther(Answer, Todd, Stephanie, Source(Stephanie), Stephanie, same, Zone));
    }

    [Theory]
    [InlineData(FactTopics.CustodySchedule, "custody schedule")]
    [InlineData(FactTopics.ChildSupport, "support payment")]
    [InlineData(FactTopics.Alimony, "alimony payment")]
    public void TopicPhrases(string topic, string phrase)
    {
        var q = new FactQuestion(topic, true, null, null);
        Assert.Equal(
            $"Court Moderator answered Todd's question about your {phrase} from your message on Dec 10: Stephanie said she sent it. Reply if that's wrong.",
            AutoAnswerCopy.ForOther("Stephanie said she sent it", Todd, Stephanie, Source(Stephanie, topic), Stephanie, q, Zone));
    }
}
