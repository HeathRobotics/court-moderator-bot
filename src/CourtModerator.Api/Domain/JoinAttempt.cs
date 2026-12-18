namespace CourtModerator.Api.Domain;

/// <summary>One code check (an SMS <c>JOIN &lt;code&gt;</c> text or a web code check), kept to throttle code guessing.</summary>
public class JoinAttempt
{
    public long Id { get; set; }
    public string PhoneE164 { get; set; } = string.Empty;
    public DateTimeOffset At { get; set; }
    public bool Succeeded { get; set; }
    /// <summary>Client IP for web code checks; null for SMS JOIN attempts.</summary>
    public string? ClientIp { get; set; }
    /// <summary>The signed-in user for portal create/join checks; null for sign-up and SMS JOIN attempts.</summary>
    public Guid? UserId { get; set; }
}
