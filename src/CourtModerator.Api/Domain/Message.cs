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

    /// <summary>When fact extraction finished for this message; null until then.</summary>
    public DateTimeOffset? FactsExtractedAt { get; set; }
    /// <summary>
    /// Extraction attempts that failed so far. At FactWorker.MaxAttempts the message is given up:
    /// FactsExtractedAt is set (readiness moves on) but the message is a hole in the record.
    /// </summary>
    public int FactsAttempts { get; set; }
    /// <summary>Earliest time the next extraction attempt may run after a failure (backoff); null when due now.</summary>
    public DateTimeOffset? FactsNextAttemptAt { get; set; }
    /// <summary>The answer texted back to the asker instead of relaying, when auto-answered.</summary>
    public string? AutoAnswerText { get; set; }
    /// <summary>JSON array of the CaseFact ids the auto-answer cited.</summary>
    public string? AutoAnswerFactIds { get; set; }
    /// <summary>Where the auto-answer came from, as shown with it, e.g. "(from Stephanie's message on Dec 10)".</summary>
    public string? AutoAnswerSource { get; set; }
    /// <summary>
    /// Provider SID of the text that gave the asker the auto-answer. Its delivery status is reported to
    /// POST /sms/status; if the carrier rejects it, the question is relayed instead.
    /// </summary>
    public string? AutoAnswerSid { get; set; }

    public Case? Case { get; set; }
    public Party? FromParty { get; set; }
    public Party? ToParty { get; set; }
}
