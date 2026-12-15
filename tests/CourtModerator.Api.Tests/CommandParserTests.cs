using CourtModerator.Api.Inbound;

namespace CourtModerator.Api.Tests;

public sealed class CommandParserTests
{
    [Theory]
    [InlineData("HELP")]
    [InlineData("help")]
    [InlineData("STOP")]
    [InlineData("  Stop ")]
    public void ReservedKeywordsAreCommands(string body)
    {
        Assert.Equal(InboundKind.Command, CommandParser.Classify(body, hasPendingForSender: false));
        Assert.Equal(InboundKind.Command, CommandParser.Classify(body, hasPendingForSender: true));
    }

    [Fact]
    public void ReplyWithPendingIsRephraseReply()
        => Assert.Equal(InboundKind.RephraseReply, CommandParser.Classify("2", hasPendingForSender: true));

    [Fact]
    public void ReplyWithoutPendingIsNewMessage()
        => Assert.Equal(InboundKind.NewMessage, CommandParser.Classify("2", hasPendingForSender: false));

    [Fact]
    public void PlainTextWithoutPendingIsNewMessage()
        => Assert.Equal(InboundKind.NewMessage,
            CommandParser.Classify("can we talk about pickup", hasPendingForSender: false));
}
