using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;

namespace CourtModerator.Api.Facts;

/// <summary>Tells whether a case's fact record is complete up to a point in time.</summary>
public static class FactRecord
{
    /// <summary>
    /// True when no Delivered message in the case created before <paramref name="before"/> still
    /// awaits extraction (messages that exhausted their retries count as done here; see
    /// <see cref="GivenUpBetweenAsync"/> for the holes they leave).
    /// </summary>
    public static async Task<bool> IsReadyAsync(AppDbContext db, Guid caseId, DateTimeOffset before, CancellationToken ct)
    {
        // SQLite cannot compare DateTimeOffset, so the time filter runs in memory.
        var pending = await db.Messages.AsNoTracking()
            .Where(m => m.CaseId == caseId && m.DeliveryState == DeliveryState.Delivered && m.FactsExtractedAt == null)
            .Select(m => m.CreatedAt)
            .ToListAsync(ct);
        return !pending.Any(createdAt => createdAt < before);
    }

    /// <summary>
    /// True when a Delivered message in the case created after <paramref name="after"/> and before
    /// <paramref name="before"/> was given up by extraction: it may have changed a fact we cannot see.
    /// </summary>
    public static async Task<bool> GivenUpBetweenAsync(AppDbContext db, Guid caseId, DateTimeOffset after,
        DateTimeOffset before, CancellationToken ct)
    {
        // SQLite cannot compare DateTimeOffset, so the time filter runs in memory.
        var givenUp = await db.Messages.AsNoTracking()
            .Where(m => m.CaseId == caseId && m.DeliveryState == DeliveryState.Delivered
                        && m.FactsAttempts >= FactWorker.MaxAttempts)
            .Select(m => m.CreatedAt)
            .ToListAsync(ct);
        return givenUp.Any(createdAt => createdAt > after && createdAt < before);
    }
}
