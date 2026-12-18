using System.Text.Json;
using CourtModerator.Api.Data;
using CourtModerator.Api.Inbound;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Auth;

/// <summary>Whether a user has paused texts (STOP) — the rule shown as <c>textsPaused</c> by <c>/api/me</c>.</summary>
public static class TextsPaused
{
    /// <summary>
    /// True when the user's most recent STOP-type or START-type command is an opt-out. Commands are
    /// recorded as <c>command.&lt;keyword&gt;</c> on the case floor (payload From = sender) when the
    /// user has exactly one active case, otherwise in the user's routing log; both are read.
    /// An unknown user is not paused.
    /// </summary>
    public static async Task<bool> IsPausedAsync(AppDbContext db, Guid userId, CancellationToken ct)
    {
        var phone = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.PhoneE164)
            .FirstOrDefaultAsync(ct);
        if (phone is null) return false;

        var keywords = CommandParser.OptOutKeywords
            .Concat(["START", "UNSTOP"]).Select(k => "command." + k.ToLowerInvariant()).ToList();

        var events = (await db.RoutingLog.AsNoTracking()
                .Where(e => e.UserId == userId && keywords.Contains(e.EventType))
                .Select(e => new { e.EventType, e.At }).ToListAsync(ct))
            .Select(e => (e.EventType, e.At)).ToList();

        var caseIds = await db.Parties.AsNoTracking().Where(p => p.UserId == userId).Select(p => p.CaseId).ToListAsync(ct);
        if (caseIds.Count > 0)
        {
            var floor = await db.AuditEntries.AsNoTracking()
                .Where(a => caseIds.Contains(a.CaseId) && keywords.Contains(a.EventType))
                .Select(a => new { a.EventType, a.PayloadJson, a.CreatedAt }).ToListAsync(ct);
            events.AddRange(floor.Where(a => SentBy(a.PayloadJson, phone)).Select(a => (a.EventType, a.CreatedAt)));
        }

        var latest = events.OrderByDescending(e => e.At).FirstOrDefault();
        return latest.EventType is { } type && type != "command.start" && type != "command.unstop";
    }

    private static bool SentBy(string payloadJson, string phone)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.EnumerateObject().Any(p =>
                    p.Name.Equals("from", StringComparison.OrdinalIgnoreCase)
                        && p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == phone);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
