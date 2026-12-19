using System.Text.Json;
using CourtModerator.Api.Auth;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Facts;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Inbound;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Sms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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

    /// <summary>Longest answer (as it appears in the asker's copy) that is texted instead of relaying.</summary>
    internal const int MaxAutoAnswerLength = 300;

    private readonly AppDbContext _db;
    private readonly IModerator _moderator;
    private readonly ISmsSender _smsSender;
    private readonly IAuditLog _auditLog;
    private readonly ILogger<DecisionApplier> _logger;
    private readonly RephraseHandler _rephraseHandler;
    private readonly TimeProvider _clock;
    private readonly AutoAnswerer? _autoAnswerer;
    private readonly IConfiguration? _config;

    public DecisionApplier(
        AppDbContext db,
        IModerator moderator,
        ISmsSender smsSender,
        IAuditLog auditLog,
        ILogger<DecisionApplier> logger,
        RephraseHandler rephraseHandler,
        TimeProvider? clock = null,
        AutoAnswerer? autoAnswerer = null,
        IConfiguration? config = null)
    {
        _clock = clock ?? TimeProvider.System;
        _autoAnswerer = autoAnswerer;
        _config = config;
        _db = db;
        _moderator = moderator;
        _smsSender = smsSender;
        _auditLog = auditLog;
        _logger = logger;
        _rephraseHandler = rephraseHandler;
    }

    /// <summary>True when the container supplied an auto-answerer (guards against a silently dropped registration).</summary>
    internal bool HasAutoAnswerer => _autoAnswerer is not null;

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

        // Bounded, delivered-only, speaker-labelled context.
        var recentContext = await ModerationContext.BuildAsync(
            _db, message.CaseId, messageId, message.FromPartyId, ct);

        var zone = Facts.FactExtractor.ResolveZone(@case.TimeZone);
        var sentAtLocal = TimeZoneInfo.ConvertTime(message.CreatedAt, zone)
            .ToString("ddd yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var request = new ModerationRequest(message.OriginalText, recentContext, sentAtLocal, zone.Id);

        ModerationResult? result = null;
        try
        {
            // Enforced here too (not only in RulingMapper) so no IModerator can bypass it.
            result = await _moderator.ModerateAsync(request, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Fail-safe: park the message as Held; never forward unmoderated content.
            _logger.LogError(ex, "Moderation failed for message {MessageId}; holding", messageId);
            message.DeliveryState = DeliveryState.Held;
            await _db.SaveChangesAsync(ct);
            var receipt = SmsCopy.NotDeliveredTemporary(RecipientName(recipientParty));
            await _auditLog.AppendAsync(
                @case.Id,
                "message.held",
                MessageSnapshot.Build(message, null,
                    ("reason", "moderator_exception"), ("exceptionType", ex.GetType().Name),
                    ("senderReceipt", receipt)),
                ct);
            await DeliveryReceipts.TrySendAsync(_smsSender, twilioNumber, senderParty.PhoneE164, receipt, _logger, messageId, ct);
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
                await ApplyCleanAsync(message, decision, result.Question, @case.Id, twilioNumber, senderParty, recipientParty, ct);
                break;

            case MessageTier.Heated:
                await ApplyHeatedAsync(message, decision, @case.Id, twilioNumber, senderParty, ct);
                break;

            case MessageTier.Abusive:
            case MessageTier.OffTopic: // legacy: no longer produced by the moderator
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
        FactQuestion? question,
        Guid caseId,
        string twilioNumber,
        Party senderParty,
        Party? recipientParty,
        CancellationToken ct)
    {
        message.FinalText = message.OriginalText;
        message.Authorship = Authorship.User;

        if (question is not null && recipientParty is not null
            && await TryAutoAnswerAsync(message, decision, question, caseId, twilioNumber, senderParty, recipientParty, ct))
            return;

        await RelayCleanAsync(message, decision, caseId, twilioNumber, senderParty, recipientParty, ct);
    }

    /// <summary>Relays a clean message to the recipient; holds it if the send fails.</summary>
    private async Task RelayCleanAsync(
        Message message,
        ModerationDecision? decision,
        Guid caseId,
        string twilioNumber,
        Party senderParty,
        Party? recipientParty,
        CancellationToken ct)
    {
        var relayBody = SmsCopy.Relay(senderParty.DisplayName, message.OriginalText);

        // Send first; only mark Delivered once the send has succeeded.
        if (recipientParty is not null)
        {
            try
            {
                message.RelayMessageSid =
                    await _smsSender.RelayAsync(twilioNumber, recipientParty.PhoneE164, relayBody, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Delivery send failed for message {MessageId}; holding", message.Id);
                message.DeliveryState = DeliveryState.Held;
                await _db.SaveChangesAsync(ct);
                var receipt = DeliveryReceipts.ForSendFailure(recipientParty.DisplayName, ex);
                await _auditLog.AppendAsync(
                    caseId,
                    "message.send_failed",
                    MessageSnapshot.Build(message, decision, ("exceptionType", ex.GetType().Name),
                        ("errorCode", DeliveryReceipts.ErrorCode(ex)), ("senderReceipt", receipt)),
                    ct);
                await DeliveryReceipts.TrySendAsync(_smsSender, twilioNumber, senderParty.PhoneE164, receipt, _logger, message.Id, ct);
                return;
            }
        }

        message.DeliveryState = DeliveryState.Delivered;
        message.DeliveredAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        await _auditLog.AppendAsync(caseId, "message.delivered",
            MessageSnapshot.Build(message, decision, ("relayedText", relayBody)), ct);
    }

    /// <summary>
    /// Called by SmsStatusWebhook when the carrier reports the auto-answer text to the asker as undelivered
    /// or failed: the asker never got the answer, so record that and relay the question after all.
    /// Only the first report acts (the AutoAnswered → Received claim is conditional).
    /// </summary>
    public Task RelayUndeliveredAnswerAsync(Guid messageId, string carrierStatus, int? errorCode, CancellationToken ct) =>
        RelayAnswerNotReceivedAsync(messageId, "asker_sms_undelivered", carrierStatus, errorCode, ct);

    /// <summary>How old an unconfirmed answer must be before the sweep relays it (another instance may be mid-send).</summary>
    internal static readonly TimeSpan UnsentAnswerMinAge = TimeSpan.FromMinutes(2);

    /// <summary>Older unconfirmed answers are left alone: relaying a day-old question would only confuse.</summary>
    internal static readonly TimeSpan UnsentAnswerMaxAge = TimeSpan.FromDays(1);

    /// <summary>
    /// Startup sweep: an answer saved but never confirmed sent (no provider SID) means the process stopped
    /// mid-send, so the asker may never have got it. Relay those questions. If the text did go out, the
    /// asker gets both, which is the safe direction; the floor says delivery was unconfirmed.
    /// </summary>
    public async Task RelayUnsentAnswersAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        // SQLite cannot compare DateTimeOffset, so the time filter runs in memory.
        var unsent = await _db.Messages.AsNoTracking()
            .Where(m => m.DeliveryState == DeliveryState.AutoAnswered && m.AutoAnswerSid == null)
            .Select(m => new { m.Id, m.CreatedAt })
            .ToListAsync(ct);
        foreach (var m in unsent.Where(m => now - m.CreatedAt >= UnsentAnswerMinAge && now - m.CreatedAt <= UnsentAnswerMaxAge))
        {
            _logger.LogWarning("Auto-answer for question {MessageId} was never confirmed sent; relaying the question", m.Id);
            await RelayAnswerNotReceivedAsync(m.Id, "asker_sms_unconfirmed", null, null, ct);
        }
    }

    private async Task RelayAnswerNotReceivedAsync(Guid messageId, string reason, string? carrierStatus, int? errorCode,
        CancellationToken ct)
    {
        var claimed = await _db.Messages
            .Where(m => m.Id == messageId && m.DeliveryState == DeliveryState.AutoAnswered)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.DeliveryState, DeliveryState.Received), ct);
        if (claimed == 0)
            return;

        var message = await _db.Messages
            .Include(m => m.Case).ThenInclude(c => c!.Number)
            .Include(m => m.FromParty)
            .Include(m => m.ToParty)
            .SingleAsync(m => m.Id == messageId, ct);
        var decision = await _db.ModerationDecisions.FirstOrDefaultAsync(d => d.MessageId == messageId, ct);
        var answer = message.AutoAnswerText;
        UndoAutoAnswer(message);
        await _db.SaveChangesAsync(ct);

        _logger.LogWarning("Auto-answer to the asker of question {MessageId} not received ({Reason}, {Status}, error {ErrorCode}); relaying the question",
            messageId, reason, carrierStatus, errorCode);
        await _auditLog.AppendAsync(message.CaseId, "question.auto-answer-failed",
            MessageSnapshot.Build(message, decision,
                ("answer", answer),
                ("reason", reason),
                ("carrierStatus", carrierStatus),
                ("errorCode", errorCode)),
            ct);

        message.FinalText ??= message.OriginalText;
        await RelayCleanAsync(message, decision, message.CaseId, message.Case!.Number!.TwilioNumberE164,
            message.FromParty!, message.ToParty, ct);
    }

    /// <summary>
    /// Answers a clean, pure factual question from the case record instead of relaying it. Returns false
    /// whenever any condition fails or anything throws before the save, and also when the answer could
    /// not be recorded on the floor or texted to the asker (the auto-answer is then undone in memory),
    /// so the caller relays as usual: auto-answering never holds or loses a question.
    /// </summary>
    private async Task<bool> TryAutoAnswerAsync(
        Message message,
        ModerationDecision decision,
        FactQuestion question,
        Guid caseId,
        string twilioNumber,
        Party asker,
        Party other,
        CancellationToken ct)
    {
        if (_autoAnswerer is null)
            return false;

        AutoAnswer? answer;
        string askerBody;
        string otherBody;
        string sourceNote;
        try
        {
            // Read per message so a config change applies without a restart (where config reloads).
            if (!(_config?.GetValue("AutoAnswers:Enabled", true) ?? true))
                return false;

            if (!await FactRecord.IsReadyAsync(_db, caseId, message.CreatedAt, ct)
                || await EarlierMessageInFlightAsync(message, ct))
            {
                _logger.LogInformation("Question {MessageId} relayed: the case record is not ready", message.Id);
                return false;
            }

            // An asker who paused texts (STOP) would never get the answer: relay so nothing is lost.
            if (asker.UserId is { } askerUserId && await TextsPaused.IsPausedAsync(_db, askerUserId, ct))
            {
                _logger.LogInformation("Question {MessageId} relayed: the asker has paused texts", message.Id);
                return false;
            }

            answer = await _autoAnswerer.TryAnswerAsync(message, asker, other, question, ct);
            if (answer is null)
                return false;

            if (AutoAnswerCopy.Clean(answer.AnswerText).Length > MaxAutoAnswerLength)
            {
                _logger.LogInformation("Question {MessageId} relayed: the answer is too long", message.Id);
                return false;
            }

            // "Your message" means the asker's own message: go by who sent the newest cited fact's source.
            var source = answer.Facts[0];
            var sourceFrom = await _db.Messages.AsNoTracking()
                .Where(m => m.Id == source.SourceMessageId)
                .Select(m => m.FromPartyId)
                .SingleAsync(ct);
            var sourceParty = sourceFrom == asker.Id ? asker : other;
            var timeZone = message.Case!.TimeZone;
            askerBody = AutoAnswerCopy.ForAsker(answer.AnswerText, asker, source, sourceParty, timeZone);
            otherBody = AutoAnswerCopy.ForOther(answer.AnswerText, asker, other, source, sourceParty, question, timeZone);
            sourceNote = AutoAnswerCopy.SourceNote(source, sourceParty, timeZone);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Auto-answer failed for question {MessageId}; relaying instead", message.Id);
            return false;
        }

        message.DeliveryState = DeliveryState.AutoAnswered;
        message.AutoAnswerText = answer.AnswerText;
        message.AutoAnswerFactIds = JsonSerializer.Serialize(answer.Facts.Select(f => f.Id));
        message.AutoAnswerSource = sourceNote;
        await _db.SaveChangesAsync(ct);

        // Saved as AutoAnswered, the job is no longer retried: a shutdown from here on must not strand the
        // question, so finish recording and texting without the shutdown token (a few seconds at most).
        // A hard crash in this window is caught by RelayUnsentAnswersAsync on the next start.
        ct = CancellationToken.None;

        try
        {
            await _auditLog.AppendAsync(caseId, "question.auto-answered",
                MessageSnapshot.Build(message, decision,
                    ("question", message.FinalText),
                    ("answer", message.AutoAnswerText),
                    ("factIds", answer.Facts.Select(f => f.Id).ToList()),
                    ("sourceMessageIds", answer.Facts.Select(f => f.SourceMessageId).Distinct().ToList()),
                    ("extractionModels", answer.Facts.Select(f => f.ModelId).Distinct().ToList()),
                    ("answerModel", answer.AnswerModel)),
                ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Saved as AutoAnswered but unrecorded, and the job is not retried (no longer Received):
            // relay (best effort) rather than leave the question lost.
            _logger.LogError(ex, "Floor append failed for auto-answered question {MessageId}; relaying instead", message.Id);
            UndoAutoAnswer(message);
            return false;
        }

        try
        {
            message.AutoAnswerSid = await _smsSender.SendTrackedAsync(twilioNumber, asker.PhoneE164, askerBody, ct);
        }
        catch (Exception ex)
        {
            // ct is None here, so any OperationCanceledException is an HTTP timeout, not a shutdown.
            // Twilio refusing the send (ApiException) means the asker never got it. Anything else (a timeout
            // or dropped connection) may have reached Twilio: relay anyway, the safe direction, and say on the
            // floor that delivery is unknown.
            var refused = ex is Twilio.Exceptions.ApiException;
            _logger.LogError(ex, "Auto-answer text to the asker {Outcome} for question {MessageId}; relaying instead",
                refused ? "was refused" : "had an unknown outcome", message.Id);
            UndoAutoAnswer(message);
            try
            {
                await _auditLog.AppendAsync(caseId, "question.auto-answer-failed",
                    MessageSnapshot.Build(message, decision,
                        ("answer", answer.AnswerText),
                        ("reason", refused ? "asker_sms_failed" : "asker_sms_delivery_unknown"),
                        ("exceptionType", ex.GetType().Name),
                        ("errorCode", DeliveryReceipts.ErrorCode(ex))),
                    ct);
            }
            catch (Exception floorEx) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(floorEx, "Floor append failed for auto-answer failure of question {MessageId}", message.Id);
            }
            return false;
        }

        // The carrier may still reject the answer: SmsStatusWebhook then calls RelayUndeliveredAnswerAsync.
        await _db.SaveChangesAsync(ct);

        try
        {
            if (other.UserId is { } userId && !await TextsPaused.IsPausedAsync(_db, userId, ct))
                await _smsSender.SendAsync(twilioNumber, other.PhoneE164, otherBody, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Auto-answer notice to the other parent failed for question {MessageId}", message.Id);
        }

        return true;
    }

    /// <summary>Back to a plain clean question (in memory) so the relay path saves it as relayed.</summary>
    private static void UndoAutoAnswer(Message message)
    {
        message.DeliveryState = DeliveryState.Received;
        message.AutoAnswerText = null;
        message.AutoAnswerFactIds = null;
        message.AutoAnswerSource = null;
        message.AutoAnswerSid = null;
    }

    /// <summary>An earlier message in the case still being moderated may change the record: wait for it.</summary>
    private async Task<bool> EarlierMessageInFlightAsync(Message message, CancellationToken ct)
    {
        // SQLite cannot compare DateTimeOffset, so the time filter runs in memory.
        var inFlight = await _db.Messages.AsNoTracking()
            .Where(m => m.CaseId == message.CaseId && m.Id != message.Id && m.DeliveryState == DeliveryState.Received)
            .Select(m => m.CreatedAt)
            .ToListAsync(ct);
        return inFlight.Any(createdAt => createdAt < message.CreatedAt);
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

        await AbandonOpenQuestionAsync(twilioNumber, senderParty, ct);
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

        // Only a blocked message with a rewrite is an open offer ("2" sends the rewrite).
        if (!string.IsNullOrEmpty(decision.SuggestedRewrite))
            await AbandonOpenQuestionAsync(twilioNumber, senderParty, ct);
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

    /// <summary>Newest question wins: an offer about to go out supersedes an open recipient question.</summary>
    private Task AbandonOpenQuestionAsync(string twilioNumber, Party senderParty, CancellationToken ct) =>
        OpenRoutingQuestion.AbandonForRephraseOfferAsync(
            _db, _smsSender, _clock, _logger, senderParty.UserId, twilioNumber, senderParty.PhoneE164, ct);

    private static string RecipientName(Party? recipient) => recipient?.DisplayName ?? "the other parent";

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
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Sender notification failed for message {MessageId}", messageId);
            throw;
        }
    }
}
