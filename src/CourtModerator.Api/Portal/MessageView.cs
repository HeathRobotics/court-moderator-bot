using CourtModerator.Api.Domain;
using CourtModerator.Api.Worker;

namespace CourtModerator.Api.Portal;

public sealed record MessageDto(
    Guid Id, string Direction, DateTimeOffset At, string Text, string? DeliveredText, bool AiVersion, string Status,
    string? AutoAnswer = null, string? AutoAnswerSource = null);

/// <summary>What one parent may see of a message: their own in full, the other parent's only once delivered.</summary>
public static class MessageView
{
    /// <summary>The viewer's version of <paramref name="m"/>, or null when it must stay hidden from them.</summary>
    public static MessageDto? For(Message m, Guid viewerPartyId)
    {
        if (m.FromPartyId == viewerPartyId)
        {
            if (m.DeliveryState == DeliveryState.AutoAnswered)
                return new MessageDto(m.Id, "sent", m.CreatedAt, m.OriginalText, null, false, AutoAnsweredStatus, m.AutoAnswerText, m.AutoAnswerSource);

            // Only a relayed message has a delivered version; a held rewrite was never sent.
            var relayed = m.DeliveryState is DeliveryState.Delivered or DeliveryState.Undelivered;
            var delivered = relayed && m.FinalText is { } f && f != m.OriginalText ? f : null;
            return new MessageDto(m.Id, "sent", m.CreatedAt, m.OriginalText, delivered,
                relayed && m.Authorship == Authorship.Ai, SentStatus(m));
        }

        // The other parent's text: only what actually reached (or was handed toward) this parent's phone.
        if (m.DeliveryState == DeliveryState.AutoAnswered)
            return m.FinalText is null
                ? null
                : new MessageDto(m.Id, "received", m.CreatedAt, m.FinalText, null, false, AutoAnsweredStatus, m.AutoAnswerText, m.AutoAnswerSource);

        var status = m.DeliveryState switch
        {
            DeliveryState.Delivered => "Delivered",
            DeliveryState.Undelivered => "Not delivered to your phone",
            _ => null,
        };
        return status is null || m.FinalText is null
            ? null
            : new MessageDto(m.Id, "received", m.CreatedAt, m.FinalText, null, false, status);
    }

    private const string AutoAnsweredStatus = "Answered automatically";

    private static string SentStatus(Message m) => m.DeliveryState switch
    {
        DeliveryState.Delivered => "Delivered",
        DeliveryState.Undelivered => "Not delivered: " + SmsCopy.DeliveryProblem(m.CarrierErrorCode),
        DeliveryState.Blocked => "Blocked",
        DeliveryState.PendingRephrase => "Waiting for your choice",
        DeliveryState.Held => "Held for review",
        DeliveryState.Received => "Sending",
        _ => "Not sent",
    };
}
