using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Sms;
using CourtModerator.Api.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Inbound;

/// <summary>
/// "Newest question wins": a user has at most one open question. When the worker is about to send
/// a rephrase offer, an open recipient question of the same user is abandoned first, so a reply of
/// "1", "2" or "3" can only mean the offer.
/// </summary>
public static class OpenRoutingQuestion
{
    /// <summary>
    /// Abandons the user's unresolved recipient questions (RoutingLog <c>routing.abandoned</c>,
    /// reason <c>rephrase-offer</c>) and tells the sender with <see cref="SmsCopy.RoutingAbandoned"/>.
    /// Call before sending the offer. No-op for a party without a user or with no open question.
    /// </summary>
    public static async Task AbandonForRephraseOfferAsync(
        AppDbContext db,
        ISmsSender smsSender,
        TimeProvider clock,
        ILogger logger,
        Guid? userId,
        string fallbackFromNumber,
        string senderPhone,
        CancellationToken ct)
    {
        if (userId is not { } uid) return;

        var open = await db.PendingRoutings
            .Where(p => p.UserId == uid && p.ResolvedAt == null)
            .ToListAsync(ct);
        if (open.Count == 0) return;

        var now = clock.GetUtcNow();
        // A question another request resolved meanwhile (e.g. an answer routed it) is left alone.
        var abandoned = new List<PendingRouting>();
        foreach (var held in open)
        {
            if (await PendingRoutingResolution.TryResolveAsync(db, held, "abandoned", now, null, ct))
                abandoned.Add(held);
        }
        if (abandoned.Count == 0) return;
        open = abandoned;

        foreach (var held in open)
        {
            await RoutingLog.AppendAsync(db, clock, uid, "routing.abandoned",
                new { pendingRoutingId = held.Id, reason = "rephrase-offer" }, ct);
        }

        // Sent from the number the held text was sent to (the platform number).
        var from = open.Select(p => p.ToE164).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? fallbackFromNumber;
        try
        {
            await smsSender.SendAsync(from, senderPhone, SmsCopy.RoutingAbandoned, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to send routing-abandoned notice to user {UserId}", uid);
        }
    }
}
