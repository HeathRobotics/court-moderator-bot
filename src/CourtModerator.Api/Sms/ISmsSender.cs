namespace CourtModerator.Api.Sms;

/// <summary>
/// Testability seam: abstracts outbound SMS delivery.
/// Phone numbers must be in E.164 format (e.g. +15551234567).
/// </summary>
public interface ISmsSender
{
    /// <summary>
    /// Hands the message to the provider. Returns the provider's message SID, which the
    /// provider's delivery-status callback (POST /sms/status) later reports against.
    /// </summary>
    Task<string?> SendAsync(string fromE164, string toE164, string body, CancellationToken ct);
}
