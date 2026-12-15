namespace CourtModerator.Api.Domain;

/// <summary>
/// Records the Twilio MessageSid of inbound SMS that created no Message row
/// (commands, rephrase replies) so provider retries can be deduplicated.
/// </summary>
public class ProcessedInboundSid
{
    public string Sid { get; set; } = string.Empty;
    public Guid CaseId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}
