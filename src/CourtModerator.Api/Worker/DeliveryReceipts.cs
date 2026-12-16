using CourtModerator.Api.Sms;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Worker;

/// <summary>
/// Sends each sender a short receipt saying whether their relayed message arrived. A receipt is a
/// notice (no delivery tracking of its own). Its outcome is already in the floor before it is sent,
/// so a failed receipt is logged and never undoes or fails the work that produced it.
/// </summary>
public static class DeliveryReceipts
{
    /// <summary>The provider error code carried by a failed send, if it has one.</summary>
    public static int? ErrorCode(Exception ex) =>
        ex is Twilio.Exceptions.ApiException { Code: > 0 } api ? api.Code : null;

    /// <summary>Receipt for a relay the provider refused outright (the send threw).</summary>
    public static string ForSendFailure(string recipientName, Exception ex) =>
        ErrorCode(ex) is { } code
            ? SmsCopy.NotDelivered(recipientName, code)
            : SmsCopy.NotDeliveredTemporary(recipientName);

    public static async Task TrySendAsync(
        ISmsSender sms, string fromE164, string toE164, string body, ILogger logger, Guid messageId,
        CancellationToken ct)
    {
        try
        {
            await sms.SendAsync(fromE164, toE164, body, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Delivery receipt for message {MessageId} could not be sent", messageId);
        }
    }
}
