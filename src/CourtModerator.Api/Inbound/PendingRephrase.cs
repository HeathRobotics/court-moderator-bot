using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Inbound;

public static class PendingRephrase
{
    /// <summary>
    /// Returns the sender's most recent message in the case if it is awaiting a rephrase action:
    /// PendingRephrase or Blocked, not Crisis, has a decision with a non-empty SuggestedRewrite,
    /// and is not yet resolved. Otherwise null.
    /// </summary>
    public static async Task<Message?> FindAsync(
        AppDbContext db, Guid caseId, Guid senderPartyId, CancellationToken ct)
    {
        // Client-side ordering: SQLite cannot ORDER BY DateTimeOffset.
        var candidates = await db.Messages
            .Where(m => m.CaseId == caseId && m.FromPartyId == senderPartyId)
            .Select(m => new { m.Id, m.CreatedAt })
            .ToListAsync(ct);
        var latest = candidates.OrderByDescending(m => m.CreatedAt).FirstOrDefault();
        if (latest is null) return null;

        var message = await db.Messages.SingleAsync(m => m.Id == latest.Id, ct);
        if (message.DeliveryState is not (DeliveryState.PendingRephrase or DeliveryState.Blocked) ||
            message.Tier == MessageTier.Crisis ||
            message.RephraseResolvedAt is not null)
        {
            return null;
        }

        var hasRewrite = await db.ModerationDecisions
            .AnyAsync(d => d.MessageId == message.Id && d.SuggestedRewrite != null && d.SuggestedRewrite != "", ct);
        return hasRewrite ? message : null;
    }
}
