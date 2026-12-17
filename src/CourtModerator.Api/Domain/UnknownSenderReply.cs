namespace CourtModerator.Api.Domain;

/// <summary>Rate-limits replies to texts from numbers that are not users.</summary>
public class UnknownSenderReply
{
    public string PhoneE164 { get; set; } = string.Empty;
    public DateTimeOffset LastRepliedAt { get; set; }
}
