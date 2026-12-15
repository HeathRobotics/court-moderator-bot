namespace CourtModerator.Api.Sms;

/// <summary>
/// Testability seam: abstracts outbound SMS delivery.
/// Phone numbers must be in E.164 format (e.g. +15551234567).
/// </summary>
public interface ISmsSender
{
    Task SendAsync(string fromE164, string toE164, string body, CancellationToken ct);
}
