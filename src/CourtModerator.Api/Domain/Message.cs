namespace CourtModerator.Api.Domain;

public class Message
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public Guid FromPartyId { get; set; }
    public Guid? ToPartyId { get; set; }
    public string? ProviderMessageSid { get; set; }
    public string OriginalText { get; set; } = string.Empty;
    public string? FinalText { get; set; }
    public Authorship Authorship { get; set; }
    public MessageTier? Tier { get; set; }
    public DeliveryState DeliveryState { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
    public DateTimeOffset? RephraseResolvedAt { get; set; }

    /// <summary>Provider SID of the outbound text that relayed this message to the recipient.</summary>
    public string? RelayMessageSid { get; set; }
    /// <summary>The carrier's final verdict on the relay: delivered, undelivered or failed.</summary>
    public string? CarrierStatus { get; set; }
    /// <summary>Provider error code for an undelivered or failed relay (e.g. 30034).</summary>
    public int? CarrierErrorCode { get; set; }
    public DateTimeOffset? CarrierStatusAt { get; set; }

    /// <summary>How an inbound message was routed to its case: only-case, case-id, name or question.</summary>
    public string? RoutedBy { get; set; }

    public Case? Case { get; set; }
    public Party? FromParty { get; set; }
    public Party? ToParty { get; set; }
}
