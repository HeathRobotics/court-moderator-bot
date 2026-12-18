namespace CourtModerator.Api.Domain;

/// <summary>An inbound message held while the sender is asked which case it belongs to.</summary>
public class PendingRouting
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Body { get; set; } = string.Empty;
    public string MessageSid { get; set; } = string.Empty;
    public string FromE164 { get; set; } = string.Empty;
    public string ToE164 { get; set; } = string.Empty;
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string OptionCaseIdsJson { get; set; } = "[]";
    public bool Reasked { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    /// <summary>"routed", "expired" or "abandoned".</summary>
    public string? Resolution { get; set; }
    public Guid? RoutedCaseId { get; set; }
}
