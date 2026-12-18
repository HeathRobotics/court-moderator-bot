using System.Text.Json;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;

namespace CourtModerator.Api.Inbound;

/// <summary>Per-user log for events that happen before a text is routed to a case.</summary>
public static class RoutingLog
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Appends an entry stamped with <paramref name="clock"/> and saves immediately.</summary>
    public static async Task AppendAsync(
        AppDbContext db, TimeProvider clock, Guid userId, string eventType, object payload, CancellationToken ct)
    {
        db.RoutingLog.Add(new RoutingLogEntry
        {
            UserId = userId,
            EventType = eventType,
            PayloadJson = JsonSerializer.Serialize(payload, JsonOptions),
            At = clock.GetUtcNow(),
        });
        await db.SaveChangesAsync(ct);
    }
}
