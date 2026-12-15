namespace CourtModerator.Api.Domain;

public class CaseNumber
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public string TwilioNumberE164 { get; set; } = string.Empty;
    public string MessagingServiceSid { get; set; } = string.Empty;

    public Case? Case { get; set; }
}
