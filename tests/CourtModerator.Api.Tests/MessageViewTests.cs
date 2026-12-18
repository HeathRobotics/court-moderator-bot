using CourtModerator.Api.Domain;
using CourtModerator.Api.Portal;

namespace CourtModerator.Api.Tests;

public class MessageViewTests
{
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    private static Message Msg(Guid from, DeliveryState state, string original = "orig", string? final = null,
        Authorship authorship = Authorship.User, int? code = null) => new()
    {
        Id = Guid.NewGuid(), FromPartyId = from, ToPartyId = from == Me ? Other : Me,
        OriginalText = original, FinalText = final, Authorship = authorship, DeliveryState = state,
        CarrierErrorCode = code, CreatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public void OwnAutoAnsweredShowsAnswer()
    {
        var m = Msg(Me, DeliveryState.AutoAnswered, "What time Thursday?", "What time Thursday?", Authorship.Ai);
        m.AutoAnswerText = "She works 4:30 to 10.";
        m.AutoAnswerSource = "(from Stephanie's message on Dec 10)";
        var dto = MessageView.For(m, Me)!;
        Assert.Equal("(from Stephanie's message on Dec 10)", dto.AutoAnswerSource);
        Assert.Equal("sent", dto.Direction);
        Assert.Equal("What time Thursday?", dto.Text);
        Assert.Null(dto.DeliveredText);
        Assert.False(dto.AiVersion);
        Assert.Equal("Answered automatically", dto.Status);
        Assert.Equal("She works 4:30 to 10.", dto.AutoAnswer);
    }

    [Fact]
    public void OtherPartysAutoAnsweredIsVisibleWithAnswer()
    {
        var m = Msg(Other, DeliveryState.AutoAnswered, "What time Thursday?", "What time Thursday?");
        m.AutoAnswerText = "She works 4:30 to 10.";
        m.AutoAnswerSource = "(from Stephanie's message on Dec 10)";
        var dto = MessageView.For(m, Me)!;
        Assert.Equal("(from Stephanie's message on Dec 10)", dto.AutoAnswerSource);
        Assert.Equal("received", dto.Direction);
        Assert.Equal("What time Thursday?", dto.Text);
        Assert.Equal("Answered automatically", dto.Status);
        Assert.Equal("She works 4:30 to 10.", dto.AutoAnswer);
    }

    [Fact]
    public void OrdinaryMessagesHaveNoAutoAnswer() =>
        Assert.Null(MessageView.For(Msg(Me, DeliveryState.Delivered, "hi", "hi"), Me)!.AutoAnswer);

    [Fact]
    public void SentDeliveredShowsOriginalOnly()
    {
        var dto = MessageView.For(Msg(Me, DeliveryState.Delivered, "hi", "hi"), Me)!;
        Assert.Equal("sent", dto.Direction);
        Assert.Equal("hi", dto.Text);
        Assert.Null(dto.DeliveredText);
        Assert.False(dto.AiVersion);
        Assert.Equal("Delivered", dto.Status);
    }

    [Fact]
    public void SentEditedShowsDeliveredText()
    {
        var dto = MessageView.For(Msg(Me, DeliveryState.Delivered, "you idiot", "Please call me", Authorship.Ai), Me)!;
        Assert.Equal("you idiot", dto.Text);
        Assert.Equal("Please call me", dto.DeliveredText);
        Assert.True(dto.AiVersion);
    }

    [Fact]
    public void HeldRewriteIsNotShownAsDelivered()
    {
        var dto = MessageView.For(Msg(Me, DeliveryState.Held, "raw", "rewrite", Authorship.Ai), Me)!;
        Assert.Null(dto.DeliveredText);
        Assert.False(dto.AiVersion);
    }

    [Fact]
    public void SentUndeliveredExplainsProblem()
    {
        var dto = MessageView.For(Msg(Me, DeliveryState.Undelivered, final: "x", code: 30003), Me)!;
        Assert.Equal("Not delivered: " + CourtModerator.Api.Worker.SmsCopy.DeliveryProblem(30003), dto.Status);
    }

    [Theory]
    [InlineData(DeliveryState.Blocked, "Blocked")]
    [InlineData(DeliveryState.PendingRephrase, "Waiting for your choice")]
    [InlineData(DeliveryState.Held, "Held for review")]
    [InlineData(DeliveryState.Received, "Sending")]
    public void SentStatusLabels(DeliveryState state, string expected) =>
        Assert.Equal(expected, MessageView.For(Msg(Me, state), Me)!.Status);

    [Fact]
    public void OwnBlockedMessageShowsOriginal()
    {
        var dto = MessageView.For(Msg(Me, DeliveryState.Blocked, "nasty"), Me)!;
        Assert.Equal("nasty", dto.Text);
        Assert.Null(dto.DeliveredText);
    }

    [Fact]
    public void ReceivedDeliveredShowsFinalText()
    {
        var dto = MessageView.For(Msg(Other, DeliveryState.Delivered, "raw", "clean", Authorship.Ai), Me)!;
        Assert.Equal("received", dto.Direction);
        Assert.Equal("clean", dto.Text);
        Assert.Null(dto.DeliveredText);
        Assert.Equal("Delivered", dto.Status);
    }

    [Fact]
    public void ReceivedUndeliveredSaysSo()
    {
        var dto = MessageView.For(Msg(Other, DeliveryState.Undelivered, "raw", "clean"), Me)!;
        Assert.Equal("Not delivered to your phone", dto.Status);
    }

    [Fact]
    public void OtherPartysAiVersionShowsNoLabel() =>
        Assert.False(MessageView.For(Msg(Other, DeliveryState.Delivered, "raw", "clean", Authorship.Ai), Me)!.AiVersion);

    [Theory]
    [InlineData(DeliveryState.Blocked)]
    [InlineData(DeliveryState.Held)]
    [InlineData(DeliveryState.PendingRephrase)]
    [InlineData(DeliveryState.Received)]
    public void OtherPartysUndeliveredStatesAreHidden(DeliveryState state) =>
        Assert.Null(MessageView.For(Msg(Other, state), Me));

    [Fact]
    public void OtherPartysBlockedMessageIsHidden() =>
        Assert.Null(MessageView.For(Msg(Other, DeliveryState.Blocked, "threat"), Me));
}
