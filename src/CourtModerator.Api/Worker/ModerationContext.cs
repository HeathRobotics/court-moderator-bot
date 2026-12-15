using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Moderation;

namespace CourtModerator.Api.Worker;

/// <summary>
/// Builds the bounded conversation context shown to the moderator: the last
/// <see cref="MaxMessages"/> DELIVERED messages in the case (oldest first), using the text the
/// recipient actually received, each labelled by speaker relative to <paramref name="senderPartyId"/>.
/// Blocked (incl. Crisis), Held, Received and pending messages are never shown, so the other
/// party's blocked abuse cannot steer a ruling.
/// </summary>
public static class ModerationContext
{
    public const int MaxMessages = 10;

    public static async Task<IReadOnlyList<ContextMessage>> BuildAsync(
        AppDbContext db, Guid caseId, Guid excludeMessageId, Guid senderPartyId, CancellationToken ct)
    {
        // Pull to the client first so ordering works on both SQL Server and SQLite
        // (SQLite cannot ORDER BY DateTimeOffset).
        var delivered = await db.Messages
            .Where(m => m.CaseId == caseId && m.Id != excludeMessageId
                        && m.DeliveryState == DeliveryState.Delivered)
            .Select(m => new { m.CreatedAt, m.FromPartyId, m.OriginalText, m.FinalText })
            .ToListAsync(ct);

        return delivered
            .OrderByDescending(m => m.CreatedAt)
            .Take(MaxMessages)
            .OrderBy(m => m.CreatedAt)
            .Select(m => new ContextMessage(
                m.FromPartyId == senderPartyId ? Speaker.Sender : Speaker.OtherParent,
                m.FinalText ?? m.OriginalText))
            .ToList();
    }
}
