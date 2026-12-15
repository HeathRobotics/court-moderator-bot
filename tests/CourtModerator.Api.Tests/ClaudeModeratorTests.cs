using CourtModerator.Api.Domain;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Tests.Fakes;

namespace CourtModerator.Api.Tests;

public sealed class ClaudeModeratorTests
{
    // Test 1: FakeAnthropicInvoker returns canned JSON → ClaudeModerator maps it correctly.
    [Fact]
    public async Task ParsesToolRulingIntoResult()
    {
        const string cannedJson =
            """{"tier":"Abusive","relevant":false,"rationale":"Personal attack","suggested_rewrite":null}""";

        var invoker = new FakeAnthropicInvoker(cannedJson);
        var moderator = new ClaudeModerator(invoker);

        var result = await moderator.ModerateAsync(
            new ModerationRequest("You are worthless", Array.Empty<string>()),
            CancellationToken.None);

        Assert.Equal(MessageTier.Abusive, result.Tier);
        Assert.False(result.Relevant);
        Assert.Equal("Personal attack", result.Rationale);
        Assert.Null(result.SuggestedRewrite);
    }

    // Test 2: ModerationPrompt.System contains the relevance scope and the past-fact rule.
    [Fact]
    public void PromptContainsRelevanceRule()
    {
        var prompt = ModerationPrompt.System;

        // Relevance scope
        Assert.Contains("support", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("alimony", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("children", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("logistics", prompt, StringComparison.OrdinalIgnoreCase);

        // Past-fact-vs-past-wrong rule
        Assert.Contains("past", prompt, StringComparison.OrdinalIgnoreCase);
    }

    // Test 3: When IAnthropicInvoker throws, ModerateAsync propagates the exception.
    [Fact]
    public async Task ThrowsWhenInvokerThrows()
    {
        var invoker = new FakeAnthropicInvoker(new InvalidOperationException("API unavailable"));
        var moderator = new ClaudeModerator(invoker);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            moderator.ModerateAsync(
                new ModerationRequest("hello", Array.Empty<string>()),
                CancellationToken.None));
    }
}
