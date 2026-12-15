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

    // I7: the rubric must describe what the system actually does.
    private static readonly string[] Tiers = ["Clean", "Heated", "Abusive", "OffTopic", "Crisis"];

    private static string Normalized(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");

    /// <summary>The (whitespace-normalized) definition text of one tier in the rubric.</summary>
    private static string TierLine(string tier)
    {
        var prompt = Normalized(ModerationPrompt.System);
        var start = prompt.IndexOf(tier + " \u2013", StringComparison.Ordinal);
        Assert.True(start >= 0, $"tier {tier} not defined");
        var end = Tiers.Where(t => t != tier)
            .Select(t => prompt.IndexOf(t + " \u2013", start + 1, StringComparison.Ordinal))
            .Append(prompt.IndexOf("##", start, StringComparison.Ordinal))
            .Where(i => i > start).DefaultIfEmpty(prompt.Length).Min();
        return prompt[start..end];
    }

    [Fact]
    public void PromptHasNoUntrueOutcomes()
    {
        Assert.DoesNotContain("human review", ModerationPrompt.System, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("deliver the rewrite", ModerationPrompt.System, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TierDescriptionsMatchTheFlow()
    {
        Assert.Contains("delivered", TierLine("Clean"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("as written", TierLine("Heated"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blocked", TierLine("Abusive"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blocked", TierLine("OffTopic"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blocked", TierLine("Crisis"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("safety resources", ModerationPrompt.System, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PromptAsksForRewriteOnHeatedAbusiveOffTopicNeverCrisis()
    {
        var prompt = Normalized(ModerationPrompt.System);
        Assert.Contains("Provide suggested_rewrite for Heated, Abusive and OffTopic", prompt);
        Assert.Contains("Never provide suggested_rewrite for Crisis", prompt);

        using var schema = System.Text.Json.JsonDocument.Parse(AnthropicInvoker.RulingSchemaJson);
        var description = schema.RootElement.GetProperty("properties").GetProperty("suggested_rewrite")
            .GetProperty("description").GetString()!;
        Assert.Contains("Heated, Abusive and OffTopic", description);
        Assert.Contains("never for Crisis", description, StringComparison.OrdinalIgnoreCase);
    }
}
