using System.Globalization;
using System.Security.Claims;
using CourtModerator.Api.Auth;
using CourtModerator.Api.Cases;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Portal;

/// <summary>Case and message API for signed-in parents. A case the caller is not a party of is always a 404.</summary>
public static class CaseEndpoints
{
    private const int PageSize = 50;

    private sealed record CreateRequest(string? InvitationCode, string? OtherParentName);
    private sealed record JoinRequest(string? JoinCode, bool? Consent);

    public static void MapCaseEndpoints(this RouteGroupBuilder api)
    {
        var cases = api.MapGroup("/cases").RequireAuthorization();
        cases.MapGet("", List);
        cases.MapPost("", Create);
        cases.MapPost("/join", Join);
        cases.MapGet("/{id:guid}", Get);
        cases.MapPost("/{id:guid}/join-code", RegenerateJoinCode);
        cases.MapGet("/{id:guid}/messages", Messages);
    }

    private static string StatusName(CaseStatus s) => s.ToString().ToLowerInvariant();

    private static string RoleName(PartyRole r) => r.ToString().ToLowerInvariant();

    private static Task<User> CurrentUserAsync(ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
        db.Users.FirstAsync(u => u.Id == PortalAuth.UserId(principal), ct);

    /// <summary>The case with both parties, only if <paramref name="userId"/> is one of them.</summary>
    private static Task<Case?> FindMyCaseAsync(AppDbContext db, Guid id, Guid userId, CancellationToken ct) =>
        db.Cases.Include(c => c.Parties)
            .FirstOrDefaultAsync(c => c.Id == id && c.Parties.Any(p => p.UserId == userId), ct);

    private static async Task<IResult> List(ClaimsPrincipal principal, AppDbContext db, CancellationToken ct)
    {
        var userId = PortalAuth.UserId(principal);
        var mine = await db.Cases.AsNoTracking().Include(c => c.Parties)
            .Where(c => c.Parties.Any(p => p.UserId == userId)).ToListAsync(ct);
        return Results.Ok(mine.OrderByDescending(c => c.CreatedAt).Select(c =>
        {
            var me = c.Parties.First(p => p.UserId == userId);
            var other = c.Parties.First(p => p.Id != me.Id);
            return new
            {
                id = c.Id, shortId = c.ShortId, status = StatusName(c.Status),
                otherName = other.DisplayName, role = RoleName(me.Role),
            };
        }));
    }

    private static async Task<IResult> Create(
        CreateRequest body, HttpContext http, ClaimsPrincipal principal, AppDbContext db, CaseMembership membership,
        TimeProvider clock, CancellationToken ct)
    {
        var invalidInvitation = Results.BadRequest(new { error = "That invitation code isn't valid." });
        var name = body.OtherParentName?.Trim() ?? string.Empty;
        var invitation = (body.InvitationCode ?? string.Empty).Trim().ToUpperInvariant();
        if (name.Length is 0 or > 40) return Results.BadRequest(new { error = "Enter the other parent's name." });
        if (invitation.Length == 0) return invalidInvitation;

        var user = await CurrentUserAsync(principal, db, ct);
        var attempt = await CodeCheckThrottle.BeginForUserAsync(db, user, http.Connection.RemoteIpAddress?.ToString(), clock, ct);
        if (attempt.Throttled) return CodeCheckAttempt.TooManyTries();

        CreatedCase created;
        try
        {
            created = await membership.CreateAsync(user, name, invitation, ct);
        }
        catch (InvalidOperationException ex) when (ex.Message == "invalid invitation")
        {
            return invalidInvitation;
        }
        await attempt.SucceededAsync(ct);
        return Results.Json(new { id = created.Case.Id, shortId = created.Case.ShortId, joinCode = created.JoinCode },
            statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> Join(
        JoinRequest body, HttpContext http, ClaimsPrincipal principal, AppDbContext db, CaseMembership membership,
        TimeProvider clock, CancellationToken ct)
    {
        if (body.Consent != true)
            return Results.BadRequest(new { error = "Please agree to receive text messages to continue." });
        var invalid = Results.BadRequest(new { error = "That join code isn't valid." });
        var code = (body.JoinCode ?? string.Empty).Trim();
        if (code.Length == 0) return invalid;

        var user = await CurrentUserAsync(principal, db, ct);
        var ip = http.Connection.RemoteIpAddress?.ToString();
        var attempt = await CodeCheckThrottle.BeginForUserAsync(db, user, ip, clock, ct);
        if (attempt.Throttled) return CodeCheckAttempt.TooManyTries();

        var preview = await membership.PreviewJoinAsync(user, code, ct);
        if (preview.Outcome == JoinOutcome.InvalidCode) return invalid;
        Guid? consentRecordId = null;
        if (preview.Outcome == JoinOutcome.Joined)
        {
            consentRecordId = Guid.NewGuid();
            db.ConsentRecords.Add(new ConsentRecord
            {
                Id = consentRecordId.Value,
                UserId = user.Id,
                Method = "web",
                ConsentTextVersion = ConsentText.Version,
                At = clock.GetUtcNow(),
                ClientIp = ip,
                UserAgent = http.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua : null,
            });
            await db.SaveChangesAsync(ct);
        }

        // An existing user joining another case: this is their opt-in for it, so they get the confirmation.
        var result = await membership.JoinAsync(user, code, new JoinConsent("web", consentRecordId, SendOptInConfirmation: true), ct);
        if (result.Case is null) return invalid;
        await attempt.SucceededAsync(ct);
        return Results.Ok(new { id = result.Case.Id });
    }

    private static async Task<IResult> Get(
        Guid id, ClaimsPrincipal principal, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var userId = PortalAuth.UserId(principal);
        var c = await FindMyCaseAsync(db, id, userId, ct);
        if (c is null) return Results.NotFound();
        var me = c.Parties.First(p => p.UserId == userId);
        var other = c.Parties.First(p => p.Id != me.Id);

        string? joinCode = null;
        if (c.Status == CaseStatus.Pending && me.Role == PartyRole.Inviter)
        {
            var now = clock.GetUtcNow();
            joinCode = (await db.JoinCodes.AsNoTracking().Where(j => j.CaseId == c.Id).ToListAsync(ct))
                .Where(j => j.RevokedAt is null && j.UsedAt is null && j.ExpiresAt > now)
                .OrderByDescending(j => j.CreatedAt).FirstOrDefault()?.Code;
        }

        return joinCode is null
            ? Results.Ok(new { id = c.Id, shortId = c.ShortId, status = StatusName(c.Status), otherName = other.DisplayName })
            : Results.Ok(new { id = c.Id, shortId = c.ShortId, status = StatusName(c.Status), otherName = other.DisplayName, joinCode });
    }

    private static async Task<IResult> RegenerateJoinCode(
        Guid id, ClaimsPrincipal principal, AppDbContext db, CaseMembership membership, CancellationToken ct)
    {
        var userId = PortalAuth.UserId(principal);
        var c = await FindMyCaseAsync(db, id, userId, ct);
        var me = c?.Parties.First(p => p.UserId == userId);
        if (c is null || c.Status != CaseStatus.Pending || me!.Role != PartyRole.Inviter) return Results.NotFound();

        var user = await CurrentUserAsync(principal, db, ct);
        try
        {
            return Results.Ok(new { joinCode = await membership.RegenerateJoinCodeAsync(c, user, ct) });
        }
        catch (InvalidOperationException ex) when (ex.Message is "case is not pending" or "only the inviter can regenerate the join code")
        {
            // The other parent joined between the check above and the service's own check.
            return Results.NotFound();
        }
    }

    private static async Task<IResult> Messages(
        Guid id, string? before, ClaimsPrincipal principal, AppDbContext db, CancellationToken ct)
    {
        var userId = PortalAuth.UserId(principal);
        var c = await FindMyCaseAsync(db, id, userId, ct);
        if (c is null) return Results.NotFound();
        var me = c.Parties.First(p => p.UserId == userId);

        DateTimeOffset? cursor = null;
        if (!string.IsNullOrWhiteSpace(before))
        {
            if (!DateTimeOffset.TryParse(before, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.RoundtripKind, out var parsed))
                return Results.BadRequest(new { error = "Invalid 'before' value." });
            cursor = parsed;
        }

        // SQLite cannot order or compare DateTimeOffset, so the cursor and ordering are applied in memory.
        var visible = (await db.Messages.AsNoTracking()
                .Where(m => m.CaseId == c.Id && (m.FromPartyId == me.Id || m.ToPartyId == me.Id)).ToListAsync(ct))
            .Where(m => cursor is null || m.CreatedAt < cursor)
            .OrderByDescending(m => m.CreatedAt)
            .Select(m => MessageView.For(m, me.Id))
            .Where(dto => dto is not null)
            .Select(dto => dto!)
            .ToList();

        var page = visible.Take(PageSize).Reverse().ToList();
        return Results.Ok(new { messages = page, earlier = visible.Count > PageSize });
    }
}
