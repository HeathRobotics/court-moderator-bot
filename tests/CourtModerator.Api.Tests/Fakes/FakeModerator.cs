using System.Threading;
using System.Threading.Tasks;
using CourtModerator.Api.Moderation;

namespace CourtModerator.Api.Tests.Fakes;

public sealed class FakeModerator : IModerator
{
    private readonly Func<ModerationRequest, ModerationResult> _scriptedOutcome;

    public FakeModerator(Func<ModerationRequest, ModerationResult>? scriptedOutcome = null)
    {
        _scriptedOutcome = scriptedOutcome ?? DefaultOutcome;
    }

    public Task<ModerationResult> ModerateAsync(ModerationRequest request, CancellationToken ct)
    {
        var result = _scriptedOutcome(request);
        return Task.FromResult(result);
    }

    private static ModerationResult DefaultOutcome(ModerationRequest request)
    {
        return new ModerationResult(
            Tier: Domain.MessageTier.Clean,
            Relevant: true,
            Rationale: "Default clean result",
            SuggestedRewrite: null
        );
    }
}
