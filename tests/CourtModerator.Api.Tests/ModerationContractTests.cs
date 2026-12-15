using CourtModerator.Api.Domain;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Tests.Fakes;

namespace CourtModerator.Api.Tests;

public sealed class ModerationContractTests
{
    [Fact]
    public async Task FakeReturnsScriptedResult()
    {
        // Arrange
        var expectedResult = new ModerationResult(
            Tier: MessageTier.Crisis,
            Relevant: false,
            Rationale: "Threat detected",
            SuggestedRewrite: null
        );

        var fake = new FakeModerator(request => expectedResult);

        var request = new ModerationRequest(
            Text: "I'll hurt you",
            RecentContext: new[]
            {
                new ContextMessage(Speaker.Sender, "previous message 1"),
                new ContextMessage(Speaker.OtherParent, "previous message 2"),
            }
        );

        // Act
        var result = await fake.ModerateAsync(request, CancellationToken.None);

        // Assert
        Assert.Equal(expectedResult.Tier, result.Tier);
        Assert.Equal(expectedResult.Relevant, result.Relevant);
        Assert.Equal(expectedResult.Rationale, result.Rationale);
        Assert.Equal(expectedResult.SuggestedRewrite, result.SuggestedRewrite);
    }
}
