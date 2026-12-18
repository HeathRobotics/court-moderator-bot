using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Inbound;

/// <summary>
/// Resolves a recipient question with a conditional update, so two requests acting on the same
/// question (an answer and a newer text, or two deliveries of one answer) cannot both act on it.
/// </summary>
internal static class PendingRoutingResolution
{
    /// <summary>
    /// Sets the resolution only while the question is still open
    /// (<c>WHERE Id = held.Id AND ResolvedAt IS NULL</c>). Returns false when another request
    /// resolved it first: the caller then treats it as already handled (no relay, no notice).
    /// The tracked <paramref name="held"/> is reloaded either way, so a later SaveChanges never
    /// writes stale values back. Runs in the caller's transaction when there is one.
    /// </summary>
    public static async Task<bool> TryResolveAsync(
        AppDbContext db, PendingRouting held, string resolution, DateTimeOffset now, Guid? routedCaseId, CancellationToken ct)
    {
        var rows = await db.PendingRoutings
            .Where(p => p.Id == held.Id && p.ResolvedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.ResolvedAt, now)
                .SetProperty(p => p.Resolution, resolution)
                .SetProperty(p => p.RoutedCaseId, routedCaseId), ct);
        await db.Entry(held).ReloadAsync(ct);
        return rows == 1;
    }
}
