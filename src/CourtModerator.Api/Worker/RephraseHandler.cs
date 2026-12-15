using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Sms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Worker;

/// <summary>Handles a sender's reply to a rephrase offer (1 = write own, 2 = send AI version).</summary>
public sealed class RephraseHandler
{
    private readonly AppDbContext _db;
    private readonly ISmsSender _smsSender;
    private readonly IAuditLog _auditLog;
    private readonly IModerator _moderator;
    private readonly ILogger<RephraseHandler> _logger;

    public RephraseHandler(
        AppDbContext db,
        ISmsSender smsSender,
        IAuditLog auditLog,
        IModerator moderator,
        ILogger<RephraseHandler> logger)
    {
        _db = db;
        _smsSender = smsSender;
        _auditLog = auditLog;
        _moderator = moderator;
        _logger = logger;
    }

    public async Task HandleAsync(Party sender, Message pending, string reply, CancellationToken ct)
    {
        var twilioNumber = (await _db.CaseNumbers.SingleAsync(n => n.CaseId == pending.CaseId, ct))
            .TwilioNumberE164;

        switch (reply.Trim())
        {
            case "1":
                if (pending.RephraseResolvedAt is null)
                {
                    pending.RephraseResolvedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    await _smsSender.SendAsync(twilioNumber, sender.PhoneE164, SmsCopy.WriteYourOwn, ct);
                }
                break;

            case "2":
                await AcceptAiVersionAsync(sender, pending, twilioNumber, ct);
                break;

            default:
                await _smsSender.SendAsync(twilioNumber, sender.PhoneE164, SmsCopy.RephraseOptions, ct);
                break;
        }
    }

    private async Task AcceptAiVersionAsync(Party sender, Message pending, string twilioNumber, CancellationToken ct)
    {
        if (pending.RephraseResolvedAt is not null) return; // duplicate webhook: already handled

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

        try
        {
            await _smsSender.SendAsync(twilioNumber, recipient.PhoneE164, rewrite, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "AI-version delivery failed for message {MessageId}; holding", pending.Id);
            pending.DeliveryState = DeliveryState.Held;
            await _db.SaveChangesAsync(ct);
            await _auditLog.AppendAsync(
                pending.CaseId,
                "message.send_failed",
                MessageSnapshot.Build(pending, decision,
                    ("originalTier", pending.Tier?.ToString()), ("exceptionType", ex.GetType().Name)),
                ct);
            return;
        }

        pending.DeliveryState = DeliveryState.Delivered;
        pending.DeliveredAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        await _auditLog.AppendAsync(
            pending.CaseId,
            "message.delivered.ai",
            MessageSnapshot.Build(pending, decision, ("originalTier", pending.Tier?.ToString())),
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
            var ruling = RulingMapper.EnforceRelevance(
                await _moderator.ModerateAsync(new ModerationRequest(rewrite, context), ct));
            if (ruling is { Tier: MessageTier.Clean, Relevant: true })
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
