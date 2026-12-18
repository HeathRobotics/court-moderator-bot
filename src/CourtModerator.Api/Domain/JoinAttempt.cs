namespace CourtModerator.Api.Domain;

/// <summary>One <c>JOIN &lt;code&gt;</c> text, kept to throttle guessing of join codes per phone.</summary>
public class JoinAttempt
{
    public long Id { get; set; }
    public string PhoneE164 { get; set; } = string.Empty;
    public DateTimeOffset At { get; set; }
    public bool Succeeded { get; set; }
    /// <summary>Client IP for web code checks; null for SMS JOIN attempts.</summary>
    public string? ClientIp { get; set; }
}
