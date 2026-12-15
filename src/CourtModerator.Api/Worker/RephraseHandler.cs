using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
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
    private readonly ILogger<RephraseHandler> _logger;

    public RephraseHandler(
        AppDbContext db,
        ISmsSender smsSender,
        IAuditLog auditLog,
        ILogger<RephraseHandler> logger)
    {
        _db = db;
        _smsSender = smsSender;
        _auditLog = auditLog;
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
                await AcceptAiVersionAsync(pending, twilioNumber, ct);
                break;

            default:
                await _smsSender.SendAsync(twilioNumber, sender.PhoneE164, SmsCopy.RephraseOptions, ct);
                break;
        }
    }

    private async Task AcceptAiVersionAsync(Message pending, string twilioNumber, CancellationToken ct)
    {
        if (pending.RephraseResolvedAt is not null) return; // duplicate webhook: already handled

        var decision = await _db.ModerationDecisions
            .Where(d => d.MessageId == pending.Id && d.SuggestedRewrite != null && d.SuggestedRewrite != "")
            .FirstOrDefaultAsync(ct);
        var rewrite = decision?.SuggestedRewrite;
        var recipient = await _db.Parties.SingleOrDefaultAsync(p => p.Id == pending.ToPartyId, ct);
        if (decision is null || rewrite is null || recipient is null) return;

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
}
