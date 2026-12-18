using System.Text.Json;
using CourtModerator.Api.Floor;

namespace CourtModerator.Api.Tests;

/// <summary>Helpers for asserting the evidence snapshot carried by message floor events.</summary>
internal static class SnapshotAssert
{
    public static readonly string[] SnapshotFields =
    [
        "messageId", "caseId", "fromPartyId", "toPartyId", "originalText", "finalText", "authorship",
        "tier", "relevant", "rationale", "suggestedRewrite", "modelId", "deliveryState", "createdAt",
        "deliveredAt", "relayMessageSid", "carrierStatus", "carrierErrorCode", "carrierStatusAt", "routedBy",
    ];

    /// <summary>Parses the payload and asserts every snapshot field is present (null allowed).</summary>
    public static JsonElement Snapshot(AuditEntry entry)
    {
        var root = JsonDocument.Parse(entry.PayloadJson).RootElement.Clone();
        foreach (var field in SnapshotFields)
            Assert.True(root.TryGetProperty(field, out _), $"{entry.EventType} payload is missing '{field}'");
        return root;
    }

    public static string? Str(this JsonElement e, string name) =>
        e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).ToString();
}
