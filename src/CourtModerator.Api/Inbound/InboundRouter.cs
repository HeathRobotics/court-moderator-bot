using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Inbound;

/// <summary>
/// Resolves an inbound SMS to a case, sender, and recipient.
/// </summary>
public sealed class InboundRouter
{
    /// <summary>
    /// Route result when both case and parties are known.
    /// </summary>
    public sealed record RouteResult(Case Case, Party FromParty, Party ToParty);

    /// <summary>
    /// Resolves the route for an inbound SMS.
    /// </summary>
    /// <returns>
    /// A <see cref="RouteResult"/> when the To-number maps to a case and the From-number is a
    /// party on that case; <c>null</c> otherwise.
    /// </returns>
    /// <remarks>
    /// Per multi-case design, the From-number is ALWAYS scoped to the case identified by the
    /// To-number — a phone may appear in multiple cases.
    /// </remarks>
    public async Task<RouteResult?> ResolveAsync(
        AppDbContext db,
        string toNumberE164,
        string fromNumberE164,
        CancellationToken ct = default)
    {
        // 1. Find the case by the Twilio number
        var caseNumber = await db.CaseNumbers
            .Include(n => n.Case)
                .ThenInclude(c => c!.Parties)
            .FirstOrDefaultAsync(n => n.TwilioNumberE164 == toNumberE164, ct);

        if (caseNumber?.Case is null)
            return null;

        var @case = caseNumber.Case;

        // 2. Scope the sender lookup to this case's parties only
        var fromParty = @case.Parties
            .FirstOrDefault(p => p.PhoneE164 == fromNumberE164);

        if (fromParty is null)
            return null;

        // 3. The recipient is the other party in the case
        var toParty = @case.Parties
            .FirstOrDefault(p => p.Id != fromParty.Id);

        if (toParty is null)
            return null;

        return new RouteResult(@case, fromParty, toParty);
    }
}
