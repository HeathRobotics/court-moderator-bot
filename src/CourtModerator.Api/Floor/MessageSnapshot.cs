using CourtModerator.Api.Domain;

namespace CourtModerator.Api.Floor;

/// <summary>
/// Builds the evidence snapshot carried by every message-related floor event. The Messages and
/// ModerationDecisions tables are ordinary, editable EF tables; the hashed floor is the record a
/// court relies on, so each event captures the message's full state at that moment — text,
/// parties, authorship, the moderation ruling, delivery state and timestamps.
/// </summary>
/// <remarks>
/// The snapshot is a JSON object (serialized with System.Text.Json by the audit log) with the
/// fields messageId, caseId, fromPartyId, toPartyId, originalText, finalText, authorship, tier,
/// relevant, rationale, suggestedRewrite, modelId, deliveryState, createdAt, deliveredAt,
/// relayMessageSid, carrierStatus, carrierErrorCode, carrierStatusAt, routedBy — null
/// where not applicable — followed by any event-specific extras (reason, exceptionType, ...).
/// </remarks>
public static class MessageSnapshot
{
    public static Dictionary<string, object?> Build(
        Message message,
        ModerationDecision? decision,
        params (string Key, object? Value)[] extras)
    {
        var snapshot = new Dictionary<string, object?>
        {
            ["messageId"] = message.Id,
            ["caseId"] = message.CaseId,
            ["fromPartyId"] = message.FromPartyId,
            ["toPartyId"] = message.ToPartyId,
            ["originalText"] = message.OriginalText,
            ["finalText"] = message.FinalText,
            ["authorship"] = message.Authorship.ToString(),
            ["tier"] = message.Tier?.ToString(),
            ["relevant"] = decision?.Relevant,
            ["rationale"] = decision?.Rationale,
            ["suggestedRewrite"] = decision?.SuggestedRewrite,
            ["modelId"] = decision?.ModelId,
            ["deliveryState"] = message.DeliveryState.ToString(),
            ["createdAt"] = message.CreatedAt,
            ["deliveredAt"] = message.DeliveredAt,
            ["relayMessageSid"] = message.RelayMessageSid,
            ["carrierStatus"] = message.CarrierStatus,
            ["carrierErrorCode"] = message.CarrierErrorCode,
            ["carrierStatusAt"] = message.CarrierStatusAt,
            ["routedBy"] = message.RoutedBy,
        };

        foreach (var (key, value) in extras)
            snapshot[key] = value;

        return snapshot;
    }
}
