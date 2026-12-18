using System.Globalization;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Sms;
using CourtModerator.Api.Worker;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Inbound;

/// <summary>
/// Handles POST /sms/status — Twilio's delivery-status callback for the texts that relay a
/// message to the other parent, and for auto-answer texts to the asker (requested per send by
/// TwilioSmsSender). Only the carrier's final verdict is acted on. For a relay it is recorded on the
/// message and as a message.carrier_status floor event, so the evidence shows whether the other
/// parent's phone actually received it. For an auto-answer the carrier rejected, the question is
/// relayed instead (DecisionApplier.RelayUndeliveredAnswerAsync).
/// </summary>
public static class SmsStatusWebhook
{
    // Final outcomes. queued / sending / sent / accepted are interim and may arrive out of order.
    private static readonly HashSet<string> TerminalStatuses =
        new(StringComparer.Ordinal) { "delivered", "undelivered", "failed" };

    public static void MapSmsStatusWebhook(this WebApplication app)
    {
        app.MapPost("/sms/status", HandleAsync);
    }

    private static async Task<IResult> HandleAsync(
        HttpRequest request,
        AppDbContext db,
        IAuditLog auditLog,
        ISmsSender smsSender,
        DecisionApplier applier,
        IConfiguration config,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var (rejection, form) = await TwilioRequest.ReadValidatedFormAsync(request, "/sms/status", config, logger, ct);
        if (rejection is not null)
            return rejection;

        var sid = form.GetValueOrDefault("MessageSid", string.Empty);
        var status = form.GetValueOrDefault("MessageStatus", string.Empty).ToLowerInvariant();
        if (sid.Length == 0 || !TerminalStatuses.Contains(status))
            return Results.Ok();

        // Only relays and auto-answers request this callback. Twilio can reject a text and call back
        // before the worker has saved its SID, so wait briefly for it to appear.
        var (message, isAutoAnswer) = await FindOutboundAsync(db, sid, config.GetValue("Twilio:StatusMatchWaitMs", 5000), ct);
        if (message is null)
        {
            logger.LogWarning("Status {Status} for unknown outbound {Sid}; not recorded", status, sid);
            return Results.Ok();
        }

        int? errorCode = int.TryParse(form.GetValueOrDefault("ErrorCode"), NumberStyles.None,
            CultureInfo.InvariantCulture, out var code) ? code : null;

        if (isAutoAnswer)
        {
            // The asker got the answer: nothing to do. Otherwise relay the question after all.
            if (status != "delivered")
                await applier.RelayUndeliveredAnswerAsync(message.Id, status, errorCode, ct);
            return Results.Ok();
        }

        // Twilio may repeat a callback; record each verdict once.
        if (message.CarrierStatus == status && message.CarrierErrorCode == errorCode)
            return Results.Ok();

        message.CarrierStatus = status;
        message.CarrierErrorCode = errorCode;
        message.CarrierStatusAt = DateTimeOffset.UtcNow;
        if (status == "delivered" && message.DeliveryState == DeliveryState.Undelivered)
            message.DeliveryState = DeliveryState.Delivered;
        else if (status != "delivered" && message.DeliveryState == DeliveryState.Delivered)
            message.DeliveryState = DeliveryState.Undelivered;

        if (status != "delivered")
            logger.LogWarning("Relay of message {MessageId} was {Status} (error {ErrorCode})",
                message.Id, status, errorCode);

        await db.SaveChangesAsync(ct);

        // Tell the sender whether it arrived; record the receipt in the floor before sending it.
        var sender = await db.Parties.SingleAsync(p => p.Id == message.FromPartyId, ct);
        var recipientName = message.ToPartyId is { } toId
            ? (await db.Parties.SingleAsync(p => p.Id == toId, ct)).DisplayName
            : "the other parent";
        var receipt = status == "delivered"
            ? SmsCopy.Delivered(recipientName)
            : SmsCopy.NotDelivered(recipientName, errorCode);

        var decision = await db.ModerationDecisions.FirstOrDefaultAsync(d => d.MessageId == message.Id, ct);
        await auditLog.AppendAsync(message.CaseId, "message.carrier_status",
            MessageSnapshot.Build(message, decision, ("senderReceipt", receipt)), ct);

        var caseNumber = await db.CaseNumbers.SingleAsync(n => n.CaseId == message.CaseId, ct);
        await DeliveryReceipts.TrySendAsync(smsSender, caseNumber.TwilioNumberE164, sender.PhoneE164, receipt,
            logger, message.Id, ct);

        return Results.Ok();
    }

    private static async Task<(Message? Message, bool IsAutoAnswer)> FindOutboundAsync(
        AppDbContext db, string sid, int maxWaitMs, CancellationToken ct)
    {
        const int pollMs = 250;
        for (var waited = 0; ; waited += pollMs)
        {
            var relay = await db.Messages.SingleOrDefaultAsync(m => m.RelayMessageSid == sid, ct);
            if (relay is not null)
                return (relay, false);
            var answered = await db.Messages.AsNoTracking().SingleOrDefaultAsync(m => m.AutoAnswerSid == sid, ct);
            if (answered is not null)
                return (answered, true);
            if (waited >= maxWaitMs)
                return (null, false);
            await Task.Delay(pollMs, ct);
        }
    }
}
