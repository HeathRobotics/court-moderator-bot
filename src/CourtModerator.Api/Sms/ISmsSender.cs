namespace CourtModerator.Api.Sms;

/// <summary>
/// Testability seam: abstracts outbound SMS delivery.
/// Phone numbers must be in E.164 format (e.g. +15551234567).
/// </summary>
public interface ISmsSender
{
    /// <summary>Sends a notice (help, rephrase options, blocked). Delivery is not tracked.</summary>
    Task<string?> SendAsync(string fromE164, string toE164, string body, CancellationToken ct);

    /// <summary>
    /// Relays a message to the other parent and asks the provider to report its delivery status
    /// to POST /sms/status. Returns the provider's message SID, which that report refers to.
    /// </summary>
    Task<string?> RelayAsync(string fromE164, string toE164, string body, CancellationToken ct);

    /// <summary>
    /// Sends a notice whose delivery matters (an auto-answer to the asker) and asks the provider to
    /// report its delivery status to POST /sms/status. Returns the provider's message SID.
    /// </summary>
    Task<string?> SendTrackedAsync(string fromE164, string toE164, string body, CancellationToken ct);
}
