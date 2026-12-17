using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Inbound;

public static class PendingRephrase
{
    /// <summary>
    /// Returns the sender's most recent message in the case if it is awaiting a rephrase action,
    /// otherwise null. It must be PendingRephrase or Blocked, not Crisis, and not yet resolved.
    /// A Heated (PendingRephrase) message is pending even without a suggested rewrite, because
    /// "1" (write your own) and "3" (send as written) need none. A Blocked message is pending
    /// only when its decision has a non-empty SuggestedRewrite.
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
        return latest is null ? null : await EligibleAsync(db, latest.Id, ct);
    }

    /// <summary>
    /// Like <see cref="FindAsync"/> but across every party the user holds: the user's most recent
    /// message in any case, if it is awaiting a rephrase action.
    /// </summary>
    public static async Task<Message?> FindForUserAsync(AppDbContext db, Guid userId, CancellationToken ct)
    {
        var candidates = await db.Messages
            .Where(m => m.FromParty!.UserId == userId)
            .Select(m => new { m.Id, m.CreatedAt })
            .ToListAsync(ct);
        var latest = candidates.OrderByDescending(m => m.CreatedAt).FirstOrDefault();
        return latest is null ? null : await EligibleAsync(db, latest.Id, ct);
    }

    private static async Task<Message?> EligibleAsync(AppDbContext db, Guid messageId, CancellationToken ct)
    {
        var message = await db.Messages.SingleAsync(m => m.Id == messageId, ct);
        if (message.DeliveryState is not (DeliveryState.PendingRephrase or DeliveryState.Blocked) ||
            message.Tier == MessageTier.Crisis ||
            message.RephraseResolvedAt is not null)
        {
            return null;
        }

        if (message.DeliveryState == DeliveryState.PendingRephrase && message.Tier == MessageTier.Heated)
            return message;

        var hasRewrite = await db.ModerationDecisions
            .AnyAsync(d => d.MessageId == message.Id && d.SuggestedRewrite != null && d.SuggestedRewrite != "", ct);
        return hasRewrite ? message : null;
    }
}
