using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Inbound;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Sms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Worker;

/// <summary>
/// Handles a sender's reply to a rephrase offer: 1 = write your own, 2 = send the (moderated)
/// AI version, 3 = send a Heated original as written. Anything else re-prompts.
/// </summary>
public sealed class RephraseHandler
{
    private readonly AppDbContext _db;
    private readonly ISmsSender _smsSender;
    private readonly IAuditLog _auditLog;
    private readonly IModerator _moderator;
    private readonly ILogger<RephraseHandler> _logger;
    private readonly TimeProvider _clock;

    public RephraseHandler(
        AppDbContext db,
        ISmsSender smsSender,
        IAuditLog auditLog,
        IModerator moderator,
        ILogger<RephraseHandler> logger,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _db = db;
        _smsSender = smsSender;
        _auditLog = auditLog;
        _moderator = moderator;
        _logger = logger;
    }

    public async Task HandleAsync(Party sender, Message pending, string reply, CancellationToken ct)
    {
        // A resolved offer (duplicate webhook, or replies racing each other) takes no further action.
        if (pending.RephraseResolvedAt is not null) return;

        var twilioNumber = (await _db.CaseNumbers.SingleAsync(n => n.CaseId == pending.CaseId, ct))
            .TwilioNumberE164;

        // Only a Heated message may be sent as written; a blocked one never can.
        var isHeated = pending.Tier == MessageTier.Heated && pending.DeliveryState == DeliveryState.PendingRephrase;
        var hasRewrite = await _db.ModerationDecisions
            .AnyAsync(d => d.MessageId == pending.Id && d.SuggestedRewrite != null && d.SuggestedRewrite != "", ct);

        switch (reply.Trim())
        {
            case "1":
                pending.RephraseResolvedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                await _smsSender.SendAsync(twilioNumber, sender.PhoneE164, SmsCopy.WriteYourOwn, ct);
                break;

            case "2" when hasRewrite:
                await AcceptAiVersionAsync(sender, pending, twilioNumber, ct);
                break;

            case "3" when isHeated:
                await SendAsWrittenAsync(sender, pending, twilioNumber, ct);
                break;

            default:
                var options = !isHeated ? SmsCopy.RephraseOptions
                    : hasRewrite ? SmsCopy.HeatedOptions
                    : SmsCopy.HeatedOptionsNoRewrite;
                // Newest question wins: re-sending the options supersedes an open recipient question.
                await OpenRoutingQuestion.AbandonForRephraseOfferAsync(
                    _db, _smsSender, _clock, _logger, sender.UserId, twilioNumber, sender.PhoneE164, ct);
                await _smsSender.SendAsync(twilioNumber, sender.PhoneE164, options, ct);
                break;
        }
    }

    /// <summary>
    /// "3" on a Heated message: the sender may still send their own (non-abusive, relevant)
    /// wording. Delivers OriginalText with the same send-failure handling as a Clean delivery.
    /// </summary>
    private async Task SendAsWrittenAsync(Party sender, Message pending, string twilioNumber, CancellationToken ct)
    {
        var recipient = await _db.Parties.SingleOrDefaultAsync(p => p.Id == pending.ToPartyId, ct);
        if (recipient is null) return;
        var decision = await _db.ModerationDecisions.FirstOrDefaultAsync(d => d.MessageId == pending.Id, ct);

        pending.FinalText = pending.OriginalText;
        pending.Authorship = Authorship.User;
        pending.RephraseResolvedAt = DateTimeOffset.UtcNow;
        var relayBody = SmsCopy.Relay(sender.DisplayName, pending.OriginalText);

        try
        {
            pending.RelayMessageSid =
                await _smsSender.RelayAsync(twilioNumber, recipient.PhoneE164, relayBody, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Send-as-written delivery failed for message {MessageId}; holding", pending.Id);
            pending.DeliveryState = DeliveryState.Held;
            await _db.SaveChangesAsync(ct);
            var receipt = DeliveryReceipts.ForSendFailure(recipient.DisplayName, ex);
            await _auditLog.AppendAsync(
                pending.CaseId,
                "message.send_failed",
                MessageSnapshot.Build(pending, decision, ("exceptionType", ex.GetType().Name),
                    ("errorCode", DeliveryReceipts.ErrorCode(ex)), ("senderReceipt", receipt)),
                ct);
            await DeliveryReceipts.TrySendAsync(_smsSender, twilioNumber, sender.PhoneE164, receipt, _logger, pending.Id, ct);
            return;
        }

        pending.DeliveryState = DeliveryState.Delivered;
        pending.DeliveredAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        await _auditLog.AppendAsync(
            pending.CaseId,
            "message.delivered.heated",
            MessageSnapshot.Build(pending, decision, ("relayedText", relayBody)),
            ct);
    }

    private async Task AcceptAiVersionAsync(Party sender, Message pending, string twilioNumber, CancellationToken ct)
    {
        var decision = await _db.ModerationDecisions
            .Where(d => d.MessageId == pending.Id && d.SuggestedRewrite != null && d.SuggestedRewrite != "")
            .FirstOrDefaultAsync(ct);
        var rewrite = decision?.SuggestedRewrite;
        var recipient = await _db.Parties.SingleOrDefaultAsync(p => p.Id == pending.ToPartyId, ct);
        if (decision is null || rewrite is null || recipient is null) return;

        // The rewrite is model-generated from the sender's (possibly abusive) text: it must pass
        // moderation itself. Only a Clean + relevant ruling is delivered; anything else, or a
        // moderator failure, fails closed to Held.
        if (!await RewritePassesModerationAsync(sender, pending, decision, rewrite, twilioNumber, ct))
            return;

        pending.FinalText = rewrite;
        pending.Authorship = Authorship.Ai;
        pending.RephraseResolvedAt = DateTimeOffset.UtcNow;
        var relayBody = SmsCopy.Relay(sender.DisplayName, rewrite);

        try
        {
            pending.RelayMessageSid = await _smsSender.RelayAsync(twilioNumber, recipient.PhoneE164, relayBody, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "AI-version delivery failed for message {MessageId}; holding", pending.Id);
            pending.DeliveryState = DeliveryState.Held;
            await _db.SaveChangesAsync(ct);
            var receipt = DeliveryReceipts.ForSendFailure(recipient.DisplayName, ex);
            await _auditLog.AppendAsync(
                pending.CaseId,
                "message.send_failed",
                MessageSnapshot.Build(pending, decision,
                    ("originalTier", pending.Tier?.ToString()), ("exceptionType", ex.GetType().Name),
                    ("errorCode", DeliveryReceipts.ErrorCode(ex)), ("senderReceipt", receipt)),
                ct);
            await DeliveryReceipts.TrySendAsync(_smsSender, twilioNumber, sender.PhoneE164, receipt, _logger, pending.Id, ct);
            return;
        }

        pending.DeliveryState = DeliveryState.Delivered;
        pending.DeliveredAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        await _auditLog.AppendAsync(
            pending.CaseId,
            "message.delivered.ai",
            MessageSnapshot.Build(pending, decision,
                ("originalTier", pending.Tier?.ToString()), ("relayedText", relayBody)),
            ct);
    }

    private async Task<bool> RewritePassesModerationAsync(
        Party sender, Message pending, ModerationDecision decision, string rewrite, string twilioNumber,
        CancellationToken ct)
    {
        (string Key, object? Value)[] extras;
        try
        {
            var context = await ModerationContext.BuildAsync(_db, pending.CaseId, pending.Id, pending.FromPartyId, ct);
            var ruling = await _moderator.ModerateAsync(new ModerationRequest(rewrite, context), ct);
            if (ruling.Tier == MessageTier.Clean)
                return true;

            _logger.LogWarning("Suggested rewrite for message {MessageId} failed moderation ({Tier}); holding",
                pending.Id, ruling.Tier);
            extras =
            [
                ("originalTier", pending.Tier?.ToString()),
                ("reason", "rewrite_failed_moderation"),
                ("rewriteTier", ruling.Tier.ToString()),
                ("rewriteRelevant", ruling.Relevant),
                ("rewriteRationale", ruling.Rationale),
            ];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Moderating the suggested rewrite for message {MessageId} failed; holding", pending.Id);
            extras =
            [
                ("originalTier", pending.Tier?.ToString()),
                ("reason", "rewrite_moderator_exception"),
                ("exceptionType", ex.GetType().Name),
            ];
        }

        pending.DeliveryState = DeliveryState.Held;
        pending.RephraseResolvedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        // Evidentiary floor first, then tell the sender.
        await _auditLog.AppendAsync(pending.CaseId, "message.held", MessageSnapshot.Build(pending, decision, extras), ct);

        try
        {
            await _smsSender.SendAsync(twilioNumber, sender.PhoneE164, SmsCopy.RewriteNotSent, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Sender notification failed for message {MessageId}", pending.Id);
            throw;
        }

        return false;
    }
}
