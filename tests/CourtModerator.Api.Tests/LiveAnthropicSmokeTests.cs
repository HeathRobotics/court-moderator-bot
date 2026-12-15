using CourtModerator.Api.Domain;
using CourtModerator.Api.Moderation;
using Microsoft.Extensions.Configuration;

namespace CourtModerator.Api.Tests;

/// <summary>
/// A <see cref="FactAttribute"/> that runs only when CM_LIVE_ANTHROPIC=1 and an API key
/// (ANTHROPIC_API_KEY) are set; otherwise the test is reported as skipped.
/// </summary>
public sealed class LiveAnthropicFactAttribute : FactAttribute
{
    public LiveAnthropicFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("CM_LIVE_ANTHROPIC") != "1" ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
        {
            Skip = "Live Anthropic smoke test: set CM_LIVE_ANTHROPIC=1 and ANTHROPIC_API_KEY to run.";
        }
    }
}

/// <summary>
/// Sends one benign message through the real <see cref="AnthropicInvoker"/> and
/// <see cref="RulingMapper"/>. Guards against the strict record_ruling schema being rejected
/// by the API, which fakes cannot catch. Costs one real API call; opt-in only.
/// </summary>
public sealed class LiveAnthropicSmokeTests
{
    [LiveAnthropicFact]
    public async Task BenignMessageReturnsAParsableRuling()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Anthropic:ApiKey"] = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"),
            })
            .Build();
        var invoker = new AnthropicInvoker(config);

        var json = await invoker.InvokeRulingAsync(
            ModerationPrompt.System,
            ModerationPrompt.BuildUserText(new ModerationRequest(
                "Can you pick the kids up from school at 3:15 on Friday?",
                Array.Empty<ContextMessage>())),
            CancellationToken.None);
        var result = RulingMapper.Map(json);

        Assert.True(Enum.IsDefined(result.Tier));
        Assert.False(string.IsNullOrWhiteSpace(result.Rationale));
    }
}
