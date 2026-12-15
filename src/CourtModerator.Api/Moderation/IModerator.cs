using System.Threading;
using System.Threading.Tasks;

namespace CourtModerator.Api.Moderation;

public interface IModerator
{
    Task<ModerationResult> ModerateAsync(ModerationRequest request, CancellationToken ct);
}
