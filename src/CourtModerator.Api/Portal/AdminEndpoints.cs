using CourtModerator.Api.Cases;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Portal;

/// <summary>Operator-only API for issuing and reviewing invitation codes.</summary>
public static class AdminEndpoints
{
    private const int MaxNoteLength = 100;
    private const int Lifetime = 14;

    private sealed record CreateRequest(string? Note);

    public static void MapAdminEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/admin/invitations", List).RequireAuthorization(PortalAuth.OperatorPolicy);
        api.MapPost("/admin/invitations", Create).RequireAuthorization(PortalAuth.OperatorPolicy);
    }

    private static async Task<IResult> List(AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rows = await db.InvitationCodes.AsNoTracking().ToListAsync(ct);
        var userIds = rows.Where(r => r.UsedByUserId != null).Select(r => r.UsedByUserId!.Value).Distinct().ToList();
        var caseIds = rows.Where(r => r.CaseId != null).Select(r => r.CaseId!.Value).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        var shortIds = await db.Cases.AsNoTracking().Where(c => caseIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.ShortId, ct);

        return Results.Ok(rows.OrderByDescending(r => r.CreatedAt).Select(r => new
        {
            code = r.Code, note = r.Note, createdAt = r.CreatedAt, expiresAt = r.ExpiresAt,
            status = r.UsedAt != null ? "used" : r.ExpiresAt <= now ? "expired" : "unused",
            usedByName = r.UsedByUserId is { } u && names.TryGetValue(u, out var n) ? n : null,
            usedAt = r.UsedAt,
            caseShortId = r.CaseId is { } c && shortIds.TryGetValue(c, out var s) ? s : null,
        }));
    }

    private static async Task<IResult> Create(
        CreateRequest? body, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var note = body?.Note?.Trim();
        if (string.IsNullOrEmpty(note)) note = null;
        if (note is { Length: > MaxNoteLength })
            return Results.BadRequest(new { error = "Keep the note under 100 characters." });

        var now = clock.GetUtcNow();
        string code;
        do { code = CodeGenerator.Invitation(); }
        while (await db.InvitationCodes.AnyAsync(i => i.Code == code, ct));

        var invitation = new InvitationCode { Code = code, Note = note, CreatedAt = now, ExpiresAt = now.AddDays(Lifetime) };
        db.InvitationCodes.Add(invitation);
        await db.SaveChangesAsync(ct);
        return Results.Json(new { code, expiresAt = invitation.ExpiresAt }, statusCode: StatusCodes.Status201Created);
    }
}
