namespace CourtModerator.Api.Domain;

/// <summary>Evidence that a user consented to messaging, and how.</summary>
public class ConsentRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    /// <summary>"web" or "sms-join".</summary>
    public string Method { get; set; } = string.Empty;
    public string ConsentTextVersion { get; set; } = string.Empty;
    public DateTimeOffset At { get; set; }
    public string? ClientIp { get; set; }
    public string? UserAgent { get; set; }
}
