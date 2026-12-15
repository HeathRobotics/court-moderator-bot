using System.Text.Json;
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
/// Applies a moderation decision to a single <see cref="Message"/>:
/// loads context, calls <see cref="IModerator"/>, persists a <see cref="ModerationDecision"/>,
/// and routes the message (deliver / hold-for-rephrase / block / crisis-resources).
///
/// Fail-safe guarantee: any non-cancellation exception from the moderator parks the message as
/// <see cref="DeliveryState.Held"/> and is swallowed — no unmoderated content is ever forwarded.
/// </summary>
public sealed class DecisionApplier
{
    /// <summary>Model recorded on each <see cref="ModerationDecision"/>.</summary>
    public const string ModelId = "claude-opus-4-8";

    private readonly AppDbContext _db;
    private readonly IModerator _moderator;
    private readonly ISmsSender _smsSender;
    private readonly IAuditLog _auditLog;
    private readonly ILogger<DecisionApplier> _logger;
    private readonly RephraseHandler _rephraseHandler;

    public DecisionApplier(
        AppDbContext db,
        IModerator moderator,
        ISmsSender smsSender,
        IAuditLog auditLog,
        ILogger<DecisionApplier> logger,
        RephraseHandler rephraseHandler)
    {
        _db = db;
        _moderator = moderator;
        _smsSender = smsSender;
        _auditLog = auditLog;
        _logger = logger;
        _rephraseHandler = rephraseHandler;
    }

    /// <summary>
    /// Entry point for queued jobs: a job carrying a rephrase reply is routed to the
    /// <see cref="RephraseHandler"/>; any other job is moderated normally.
    /// </summary>
    public async Task ApplyAsync(RelayJob job, CancellationToken ct)
    {
        if (job.RephraseReply is null)
        {
            await ApplyAsync(job.MessageId, ct);
            return;
        }

        var pending = await _db.Messages
            .Include(m => m.FromParty)
            .SingleAsync(m => m.Id == job.MessageId, ct);
        await _rephraseHandler.HandleAsync(pending.FromParty!, pending, job.RephraseReply, ct);
    }

    public async Task ApplyAsync(Guid messageId, CancellationToken ct)
    {
        // Load the message with its case (including both parties and the Twilio number).
        var message = await _db.Messages
            .Include(m => m.Case)
                .ThenInclude(c => c!.Parties)
            .Include(m => m.Case)
                .ThenInclude(c => c!.Number)
            .Include(m => m.FromParty)
            .Include(m => m.ToParty)
            .SingleAsync(m => m.Id == messageId, ct);

        // Idempotency: only a Received message is moderated. A replayed job (startup sweep,
        // duplicate enqueue) for a message that already moved on is a no-op.
        if (message.DeliveryState != DeliveryState.Received)
        {
            _logger.LogInformation(
                "Skipping moderation for message {MessageId}: state is {State}, not Received",
                messageId, message.DeliveryState);
            return;
        }

        var @case = message.Case!;
        var twilioNumber = @case.Number!.TwilioNumberE164;

        // Sender is the FromParty; recipient is the ToParty (may be null for system-generated).
        var senderParty = message.FromParty!;
        var recipientParty = message.ToParty;

        // Build bounded recent context: last 10 prior messages in this case (oldest-first).
        // Pull (CreatedAt, OriginalText) to the client first so the ordering works on both
        // SQL Server (DateTimeOffset) and SQLite (which cannot order by DateTimeOffset).
        var priorMessages = await _db.Messages
            .Where(m => m.CaseId == message.CaseId && m.Id != messageId)
            .Select(m => new { m.CreatedAt, m.OriginalText })
            .ToListAsync(ct);

        var recentContext = priorMessages
            .OrderByDescending(m => m.CreatedAt)
            .Take(10)
            .OrderBy(m => m.CreatedAt)
            .Select(m => m.OriginalText)
            .ToList();

        var request = new ModerationRequest(message.OriginalText, recentContext);

        ModerationResult? result = null;
        try
        {
            // Enforced here too (not only in RulingMapper) so no IModerator can bypass it.
            result = RulingMapper.EnforceRelevance(await _moderator.ModerateAsync(request, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail-safe: park the message as Held; never forward unmoderated content.
            _logger.LogError(ex, "Moderation failed for message {MessageId}; holding", messageId);
            message.DeliveryState = DeliveryState.Held;
            await _db.SaveChangesAsync(ct);
            await _auditLog.AppendAsync(
                @case.Id,
                "message.held",
                MessageSnapshot.Build(message, null,
                    ("reason", "moderator_exception"), ("exceptionType", ex.GetType().Name)),
                ct);
            return;
        }

        // Persist the moderation decision.
        var decision = new ModerationDecision
        {
            Id = Guid.NewGuid(),
            MessageId = messageId,
            Tier = result.Tier,
            Relevant = result.Relevant,
            Rationale = result.Rationale,
            SuggestedRewrite = result.SuggestedRewrite,
            ModelId = ModelId,
            RawJson = JsonSerializer.Serialize(result),
            CreatedAt = DateTimeOffset.UtcNow
        };

        _db.ModerationDecisions.Add(decision);
        message.Tier = result.Tier;

        switch (result.Tier)
        {
            case MessageTier.Clean:
                await ApplyCleanAsync(message, decision, @case.Id, twilioNumber, recipientParty, ct);
                break;

            case MessageTier.Heated:
                await ApplyHeatedAsync(message, decision, @case.Id, twilioNumber, senderParty, ct);
                break;

            case MessageTier.Abusive:
            case MessageTier.OffTopic:
                await ApplyBlockedAsync(message, decision, @case.Id, twilioNumber, senderParty, ct);
                break;

            case MessageTier.Crisis:
                await ApplyCrisisAsync(message, decision, @case.Id, twilioNumber, senderParty, ct);
                break;
        }
    }

    // -------------------------------------------------------------------------
    // Per-tier handlers. Every floor event carries a full MessageSnapshot.
    // -------------------------------------------------------------------------

    private async Task ApplyCleanAsync(
        Message message,
        ModerationDecision decision,
        Guid caseId,
        string twilioNumber,
        Party? recipientParty,
        CancellationToken ct)
    {
        message.FinalText = message.OriginalText;
        message.Authorship = Authorship.User;

        // Send first; only mark Delivered once the send has succeeded.
        if (recipientParty is not null)
        {
            try
            {
                await _smsSender.SendAsync(twilioNumber, recipientParty.PhoneE164, message.OriginalText, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Delivery send failed for message {MessageId}; holding", message.Id);
                message.DeliveryState = DeliveryState.Held;
                await _db.SaveChangesAsync(ct);
                await _auditLog.AppendAsync(
                    caseId,
                    "message.send_failed",
                    MessageSnapshot.Build(message, decision, ("exceptionType", ex.GetType().Name)),
                    ct);
                return;
            }
        }

        message.DeliveryState = DeliveryState.Delivered;
        message.DeliveredAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        await _auditLog.AppendAsync(caseId, "message.delivered", MessageSnapshot.Build(message, decision), ct);
    }

    private async Task ApplyHeatedAsync(
        Message message,
        ModerationDecision decision,
        Guid caseId,
        string twilioNumber,
        Party senderParty,
        CancellationToken ct)
    {
        message.DeliveryState = DeliveryState.PendingRephrase;

        await _db.SaveChangesAsync(ct);

        // Evidentiary floor first: the heated original is recorded before the offer goes out.
        await _auditLog.AppendAsync(caseId, "message.heated", MessageSnapshot.Build(message, decision), ct);

        await NotifySenderAsync(message.Id, twilioNumber, senderParty,
            SmsCopy.RephraseOffer(decision.SuggestedRewrite), ct);
    }

    private async Task ApplyBlockedAsync(
        Message message,
        ModerationDecision decision,
        Guid caseId,
        string twilioNumber,
        Party senderParty,
        CancellationToken ct)
    {
        message.DeliveryState = DeliveryState.Blocked;

        await _db.SaveChangesAsync(ct);

        // Evidentiary floor first: the record must exist before any notification.
        await _auditLog.AppendAsync(caseId, "message.blocked", MessageSnapshot.Build(message, decision), ct);

        await NotifySenderAsync(message.Id, twilioNumber, senderParty,
            SmsCopy.BlockedRephrase(decision.SuggestedRewrite), ct);
    }

    private async Task ApplyCrisisAsync(
        Message message,
        ModerationDecision decision,
        Guid caseId,
        string twilioNumber,
        Party senderParty,
        CancellationToken ct)
    {
        message.DeliveryState = DeliveryState.Blocked;

        await _db.SaveChangesAsync(ct);

        // Evidentiary floor first: the record must exist before any notification.
        await _auditLog.AppendAsync(caseId, "message.crisis", MessageSnapshot.Build(message, decision), ct);

        await NotifySenderAsync(message.Id, twilioNumber, senderParty, SmsCopy.CrisisResources, ct);
    }

    // Floor record already written; log a notification failure and let it propagate.
    private async Task NotifySenderAsync(
        Guid messageId,
        string twilioNumber,
        Party senderParty,
        string body,
        CancellationToken ct)
    {
        try
        {
            await _smsSender.SendAsync(twilioNumber, senderParty.PhoneE164, body, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Sender notification failed for message {MessageId}", messageId);
            throw;
        }
    }
}
