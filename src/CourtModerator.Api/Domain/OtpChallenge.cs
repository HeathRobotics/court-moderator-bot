namespace CourtModerator.Api.Domain;

/// <summary>A one-time passcode sent by SMS for sign-in or sign-up.</summary>
public class OtpChallenge
{
    public Guid Id { get; set; }
    public string PhoneE164 { get; set; } = string.Empty;
    public string CodeHash { get; set; } = string.Empty;
    /// <summary>"signin" or "signup".</summary>
    public string Purpose { get; set; } = string.Empty;
    public string? SignupJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public int FailedAttempts { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public string? ClientIp { get; set; }
}
