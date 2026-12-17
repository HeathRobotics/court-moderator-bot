using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Inbound;

/// <summary>Outcome of routing an inbound text from a known user.</summary>
public abstract record RouteDecision
{
    public sealed record Routed(Case Case, Party From, Party To, string Body, string RoutedBy) : RouteDecision;
    public sealed record Ask(User User, IReadOnlyList<CaseOption> Options) : RouteDecision;
    public sealed record EmptyAfterPrefix(User User, string OtherName) : RouteDecision;
    public sealed record OnlyPending(User User, string OtherName) : RouteDecision;
    public sealed record NoOpenCase(User User) : RouteDecision;
}

/// <summary>
/// Resolves an inbound SMS to a case, sender, and recipient.
/// </summary>
public sealed class InboundRouter
{
    public async Task<User?> FindUserAsync(AppDbContext db, string fromE164, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fromE164)) return null;
        return await db.Users.FirstOrDefaultAsync(u => u.PhoneE164 == fromE164, ct);
    }

    public async Task<IReadOnlyList<CaseOption>> ActiveOptionsAsync(AppDbContext db, Guid userId, CancellationToken ct)
    {
        var cases = await LoadCasesAsync(db, userId, CaseStatus.Active, ct);
        return cases.Select(c => ToOption(c, userId)).ToList();
    }

    public async Task<RouteDecision> DecideAsync(AppDbContext db, User user, string body, CancellationToken ct)
    {
        var options = await ActiveOptionsAsync(db, user.Id, ct);

        if (options.Count == 0)
        {
            var pending = (await LoadCasesAsync(db, user.Id, CaseStatus.Pending, ct)).FirstOrDefault();
            return pending is null
                ? new RouteDecision.NoOpenCase(user)
                : new RouteDecision.OnlyPending(user, ToOption(pending, user.Id).OtherName);
        }

        var match = RecipientChoice.ParsePrefix(body, options);
        if (match is not null)
        {
            if (match.Remainder.Length == 0)
                return new RouteDecision.EmptyAfterPrefix(user, match.Option.OtherName);
            return await RoutedAsync(db, match.Option, user, match.Remainder, match.RoutedBy, ct);
        }

        return options.Count == 1
            ? await RoutedAsync(db, options[0], user, body, "only-case", ct)
            : new RouteDecision.Ask(user, RecipientChoice.Order(options));
    }

    public async Task<(Case Case, Party From, Party To)> LoadRouteAsync(
        AppDbContext db, Guid caseId, Guid userId, CancellationToken ct)
    {
        var @case = await db.Cases.Include(c => c.Parties).SingleAsync(c => c.Id == caseId, ct);
        var from = @case.Parties.FirstOrDefault(p => p.UserId == userId)
            ?? throw new InvalidOperationException($"User {userId} is not a party of case {caseId}.");
        var to = @case.Parties.First(p => p.Id != from.Id);
        return (@case, from, to);
    }

    private async Task<RouteDecision> RoutedAsync(
        AppDbContext db, CaseOption option, User user, string body, string routedBy, CancellationToken ct)
    {
        var (@case, from, to) = await LoadRouteAsync(db, option.CaseId, user.Id, ct);
        return new RouteDecision.Routed(@case, from, to, body, routedBy);
    }

    private static Task<List<Case>> LoadCasesAsync(
        AppDbContext db, Guid userId, CaseStatus status, CancellationToken ct) =>
        db.Cases
            .Include(c => c.Parties)
            .Where(c => c.Status == status && c.Parties.Any(p => p.UserId == userId))
            .ToListAsync(ct);

    private static CaseOption ToOption(Case c, Guid userId)
    {
        var own = c.Parties.First(p => p.UserId == userId);
        var other = c.Parties.First(p => p.Id != own.Id);
        return new CaseOption(c.Id, c.ShortId ?? string.Empty, other.DisplayName);
    }

    /// <summary>
    /// Route result when both case and parties are known.
    /// </summary>
    public sealed record RouteResult(Case Case, Party FromParty, Party ToParty);

    // Legacy To-number lookup; Task 5 removes it (no [Obsolete]: warnings are errors).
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
