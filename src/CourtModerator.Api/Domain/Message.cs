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

    public Case? Case { get; set; }
    public Party? FromParty { get; set; }
    public Party? ToParty { get; set; }
}
