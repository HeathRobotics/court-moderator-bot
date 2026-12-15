namespace CourtModerator.Api.Domain;

public class ModerationDecision
{
    public Guid Id { get; set; }
    public Guid MessageId { get; set; }
    public MessageTier Tier { get; set; }
    public bool Relevant { get; set; }
    public string Rationale { get; set; } = string.Empty;
    public string? SuggestedRewrite { get; set; }
    public string ModelId { get; set; } = string.Empty;
    public string RawJson { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }

    public Message? Message { get; set; }
}
