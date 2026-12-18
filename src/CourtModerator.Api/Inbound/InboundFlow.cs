using System.Text.Json;
using System.Text.RegularExpressions;
using CourtModerator.Api.Auth;
using CourtModerator.Api.Cases;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Sms;
using CourtModerator.Api.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Inbound;

/// <summary>An inbound SMS whose signature was valid and whose MessageSid was not seen before.</summary>
public sealed record InboundText(string From, string To, string Body, string MessageSid);

/// <summary>
/// Routes an inbound text on the shared platform number by its sender:
/// unknown phone → recipient-question expiry → keywords → open recipient question →
/// open rephrase offer → route a new text (relay, ask which person, or explain why not).
/// </summary>
/// <remarks>
/// Every text that does not create a Message row claims its MessageSid in ProcessedInboundSids
/// before any side effect, so a Twilio retry is a no-op. A text that creates a Message row is
/// claimed by Message.ProviderMessageSid. Ordering stays SaveChanges → audit/routing log → SMS.
/// All notices go back to the sender from the number they texted.
/// </remarks>
public sealed class InboundFlow(
    AppDbContext db,
    IAuditLog auditLog,
    IRelayQueue relayQueue,
    ISmsSender smsSender,
    CaseMembership membership,
    TimeProvider clock,
    ILogger logger)
{
    public static readonly TimeSpan QuestionLifetime = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan UnknownSenderReplyInterval = TimeSpan.FromHours(24);

    /// <summary>An unmatched single-word answer this short is treated as a typo and the question is asked once more.</summary>
    private const int ReaskMaxLength = 20;

    private static readonly Regex JoinPattern = new(@"^\s*JOIN\s+(\d{6})\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static readonly TimeSpan JoinThrottleWindow = TimeSpan.FromHours(24);
    public const int JoinMaxFailures = 5;

    private readonly InboundRouter _router = new();

    public async Task ProcessAsync(InboundText text, CancellationToken ct)
    {
        // 1. Who sent it?
        var user = await _router.FindUserAsync(db, text.From, ct);
        if (user is null)
        {
            await HandleUnknownPhoneAsync(text, ct);
            return;
        }

        // 2. Lazy expiry of an earlier recipient question.
        var (open, justExpired) = await ExpireOrLoadOpenQuestionAsync(user, text, ct);

        // 3. Reserved keywords never touch an open question.
        if (CommandParser.Keywords.Contains(text.Body.Trim()))
        {
            await HandleCommandAsync(user, text, ct);
            return;
        }

        // 3a. JOIN <code> from a known user.
        if (JoinCodeOf(text.Body) is { } joinCode)
        {
            await HandleJoinAsync(user, text, joinCode, ct);
            return;
        }

        // 3b. A late answer to a question that just expired is never relayed as a new text: "1"
        // meant an option the user saw, which may now be a different person or gone.
        if (open is null && justExpired.Any(shown => RecipientChoice.MatchAnswer(text.Body, shown) is not null))
        {
            await DropLateAnswerAsync(user, text, ct);
            return;
        }

        // 4. Answer to an open recipient question (or a re-ask, or abandonment).
        if (open is not null && await HandleAnswerAsync(user, open.Value.Held, open.Value.Options, text, ct))
            return;

        // 5. Reply to an open rephrase offer.
        var offer = await PendingRephrase.FindForUserAsync(db, user.Id, ct);
        if (offer is not null && CommandParser.Classify(text.Body, hasPendingForSender: true) == InboundKind.RephraseReply)
        {
            await HandleRephraseReplyAsync(offer, text, ct);
            return;
        }

        // 6. A new text.
        await RouteNewTextAsync(user, text, offer, ct);
    }

    // ── 1. Unknown phone ─────────────────────────────────────────────────

    private async Task HandleUnknownPhoneAsync(InboundText text, CancellationToken ct)
    {
        if (JoinCodeOf(text.Body) is { } joinCode)
        {
            await HandleJoinAsync(null, text, joinCode, ct);
            return;
        }

        // STOP from a phone we don't know: the carrier already handles the opt-out; never text back.
        if (CommandParser.IsOptOut(text.Body ?? string.Empty))
        {
            await SaveClaimingSidAsync(text.MessageSid, Guid.Empty, ct);
            return;
        }

        await ReplyToUnknownSenderAsync(text, ct);
    }

    private static string? JoinCodeOf(string body)
    {
        var match = JoinPattern.Match(body ?? string.Empty);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// <c>JOIN &lt;code&gt;</c>. A phone with no account gets one (name taken from the case's invitee
    /// party) and a consent record only if the code is usable. The Sid is claimed before the join,
    /// so a Twilio retry never joins or notifies twice.
    /// </summary>
    private async Task HandleJoinAsync(User? user, InboundText text, string joinCode, CancellationToken ct)
    {
        var now = clock.GetUtcNow();

        // Throttle code guessing: a phone with too many recent failures is ignored entirely.
        var recent = await db.JoinAttempts.Where(a => a.PhoneE164 == text.From && !a.Succeeded && a.ClientIp == null).ToListAsync(ct);
        if (recent.Count(a => now - a.At < JoinThrottleWindow) >= JoinMaxFailures)
        {
            if (!await SaveClaimingSidAsync(text.MessageSid, Guid.Empty, ct)) return;
            logger.LogWarning("JOIN throttled for {From} (SID={MessageSid})", text.From, text.MessageSid);
            if (user is not null)
                await RoutingLog.AppendAsync(db, clock, user.Id, "join.throttled", new { MessageSid = text.MessageSid }, ct);
            return;
        }

        var (outcome, _, invitee) = await membership.PreviewJoinAsync(user, joinCode, ct);

        if (outcome != JoinOutcome.Joined)
        {
            db.JoinAttempts.Add(new JoinAttempt { PhoneE164 = text.From, At = now, Succeeded = false });
            if (!await SaveClaimingSidAsync(text.MessageSid, Guid.Empty, ct)) return;
            if (user is not null)
                await RoutingLog.AppendAsync(db, clock, user.Id,
                    outcome == JoinOutcome.AlreadyInCase ? "join.already-member" : "join.invalid",
                    new { MessageSid = text.MessageSid }, ct);
            else
                logger.LogWarning("Invalid JOIN code from unknown sender {From} (SID={MessageSid})", text.From, text.MessageSid);
            await NotifyAsync(text, SmsCopy.JoinInvalid, ct);
            return;
        }

        if (user is null)
        {
            user = new User { Id = Guid.NewGuid(), PhoneE164 = text.From, DisplayName = invitee!.DisplayName, CreatedAt = now };
            db.Users.Add(user);
        }
        var consentRecordId = Guid.NewGuid();
        db.ConsentRecords.Add(new ConsentRecord
        {
            Id = consentRecordId,
            UserId = user.Id,
            Method = "sms-join",
            ConsentTextVersion = ConsentText.Version,
            At = now,
        });
        db.JoinAttempts.Add(new JoinAttempt { PhoneE164 = text.From, At = now, Succeeded = true });
        if (!await SaveClaimingSidAsync(text.MessageSid, Guid.Empty, ct)) return;

        var result = await membership.JoinAsync(user, joinCode, new JoinConsent("sms-join", consentRecordId, SendOptInConfirmation: true), ct);
        if (result.Outcome != JoinOutcome.Joined)
        {
            // Lost a race for the code between the check and the join.
            await RoutingLog.AppendAsync(db, clock, user.Id, "join.invalid", new { MessageSid = text.MessageSid }, ct);
            await NotifyAsync(text, SmsCopy.JoinInvalid, ct);
        }
    }

    /// <summary>Replies at most once per <see cref="UnknownSenderReplyInterval"/> per phone; nothing goes on a case floor.</summary>
    private async Task ReplyToUnknownSenderAsync(InboundText text, CancellationToken ct)
    {
        logger.LogWarning("Inbound SMS from unknown sender {From} to {To} (SID={MessageSid})",
            text.From, text.To, text.MessageSid);

        var now = clock.GetUtcNow();
        var due = false;
        var firstReply = false;
        if (!string.IsNullOrWhiteSpace(text.From))
        {
            var reply = await db.UnknownSenderReplies.FindAsync([text.From], ct);
            due = reply is null || now - reply.LastRepliedAt >= UnknownSenderReplyInterval;
            firstReply = reply is null;
            if (reply is null)
                db.UnknownSenderReplies.Add(new UnknownSenderReply { PhoneE164 = text.From, LastRepliedAt = now });
            else if (due)
                reply.LastRepliedAt = now;
        }

        // Two first texts from one phone arriving together both try to add the reply row; the
        // loser's key conflict means the other request is replying, so no reply is due here.
        if (!await SaveClaimingSidAsync(text.MessageSid, Guid.Empty, ct,
                alreadyDone: firstReply ? () => db.UnknownSenderReplies.AnyAsync(r => r.PhoneE164 == text.From, ct) : null))
        {
            if (firstReply)
                await SaveClaimingSidAsync(text.MessageSid, Guid.Empty, ct); // claim the Sid alone (false if a retry already did)
            return;
        }

        if (due)
            await NotifyAsync(text, SmsCopy.UnknownSender, ct);
    }

    // ── 2. Expiry ────────────────────────────────────────────────────────

    /// <summary>
    /// Expires the user's unresolved question if it timed out or none of its cases is still Active
    /// (telling the user), and returns the question that is still open, with its options rebuilt
    /// in the order the question showed them.
    /// </summary>
    /// <returns>
    /// The open question (or null) and, for each question expired just now, its options as the
    /// question showed them (inactive cases included).
    /// </returns>
    private async Task<((PendingRouting Held, IReadOnlyList<CaseOption> Options)? Open, List<IReadOnlyList<CaseOption>> JustExpired)>
        ExpireOrLoadOpenQuestionAsync(User user, InboundText text, CancellationToken ct)
    {
        // Client-side ordering: SQLite cannot ORDER BY DateTimeOffset.
        var unresolved = (await db.PendingRoutings
                .Where(p => p.UserId == user.Id && p.ResolvedAt == null)
                .ToListAsync(ct))
            .OrderBy(p => p.ReceivedAt)
            .ToList();

        var now = clock.GetUtcNow();
        // Never text a number that is opting out; expiries and abandonments are then only logged.
        var silent = CommandParser.IsOptOut(text.Body);
        (PendingRouting, IReadOnlyList<CaseOption>)? open = null;
        var justExpired = new List<IReadOnlyList<CaseOption>>();
        foreach (var held in unresolved)
        {
            var stored = StoredCaseIds(held);
            var options = await _router.OptionsForCasesAsync(db, user.Id, stored, ct);
            // If any case the question showed is gone, the numbers the user saw no longer line up
            // with the options, so the question cannot be answered safely: it expires.
            if (held.ExpiresAt <= now || options.Count == 0 || options.Count < stored.Count)
            {
                // Another request resolved it first: it already handled the question.
                if (!await PendingRoutingResolution.TryResolveAsync(db, held, "expired", now, null, ct))
                    continue;
                await RoutingLog.AppendAsync(db, clock, user.Id, "routing.expired",
                    new { pendingRoutingId = held.Id, heldMessageSid = held.MessageSid, MessageSid = text.MessageSid, notified = !silent }, ct);
                if (!silent)
                    await NotifyAsync(text, SmsCopy.RoutingExpired, ct);
                justExpired.Add(await _router.OptionsForCasesAsync(db, user.Id, stored, ct, activeOnly: false));
                continue;
            }

            if (open is { } older)
            {
                // Only one open question per user; a concurrent duplicate keeps the newest. The
                // older held text is not sent, so its sender is told (once per abandoned text).
                if (await PendingRoutingResolution.TryResolveAsync(db, older.Item1, "abandoned", now, null, ct))
                {
                    await RoutingLog.AppendAsync(db, clock, user.Id, "routing.abandoned",
                        new { pendingRoutingId = older.Item1.Id, supersededByPendingRoutingId = held.Id, MessageSid = text.MessageSid, notified = !silent }, ct);
                    if (!silent)
                        await NotifyAsync(text, SmsCopy.RoutingAbandoned, ct);
                }
            }
            open = (held, options);
        }
        return (open, justExpired);
    }

    private static IReadOnlyList<Guid> StoredCaseIds(PendingRouting held)
    {
        try
        {
            return JsonSerializer.Deserialize<List<Guid>>(held.OptionCaseIdsJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task DropLateAnswerAsync(User user, InboundText text, CancellationToken ct)
    {
        if (!await SaveClaimingSidAsync(text.MessageSid, Guid.Empty, ct)) return;
        await RoutingLog.AppendAsync(db, clock, user.Id, "routing.late-answer",
            new { MessageSid = text.MessageSid }, ct);
    }

    // ── 3. Keywords ──────────────────────────────────────────────────────

    /// <summary>
    /// Audited as command.&lt;keyword&gt; on the case floor when the user has exactly one active
    /// case, otherwise in the user's routing log. HELP/INFO get the help menu; the opt-out/opt-in
    /// keywords are only recorded (Twilio handles the compliance side).
    /// </summary>
    private async Task HandleCommandAsync(User user, InboundText text, CancellationToken ct)
    {
        var keyword = text.Body.Trim().ToLowerInvariant();
        var active = await _router.ActiveOptionsAsync(db, user.Id, ct);
        var floorCaseId = active.Count == 1 ? active[0].CaseId : Guid.Empty;

        if (!await SaveClaimingSidAsync(text.MessageSid, floorCaseId, ct)) return;

        var payload = new { From = text.From, MessageSid = text.MessageSid };
        if (active.Count == 1)
            await auditLog.AppendAsync(floorCaseId, $"command.{keyword}", payload, ct);
        else
            await RoutingLog.AppendAsync(db, clock, user.Id, $"command.{keyword}", payload, ct);

        if (CommandParser.IsHelp(text.Body))
        {
            var help = active.Count >= 2 ? SmsCopy.HelpMenu + SmsCopy.HelpMultiCaseSuffix : SmsCopy.HelpMenu;
            await NotifyAsync(text, help, ct);
        }
    }

    // ── 4. Answer to the recipient question ──────────────────────────────

    /// <summary>Returns false when the question was abandoned and the text must be handled as a new one.</summary>
    private async Task<bool> HandleAnswerAsync(
        User user, PendingRouting held, IReadOnlyList<CaseOption> options, InboundText text, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var choice = RecipientChoice.MatchAnswer(text.Body, options);

        if (choice is not null)
        {
            var (@case, from, to) = await _router.LoadRouteAsync(db, choice.CaseId, user.Id, ct);
            var offer = await PendingRephrase.FindForUserAsync(db, user.Id, ct);

            // The question is resolved, the Message added and the answer's Sid claimed in one
            // transaction: a half-done route (question resolved, text never relayed) cannot persist.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await PendingRoutingResolution.TryResolveAsync(db, held, "routed", now, @case.Id, ct))
            {
                // A racing answer or a newer text resolved the question first and already handled
                // the held text: nothing is relayed and no notice is sent.
                await tx.RollbackAsync(ct);
                if (!await SaveClaimingSidAsync(text.MessageSid, Guid.Empty, ct)) return true;
                await RoutingLog.AppendAsync(db, clock, user.Id, "routing.already-resolved",
                    new { pendingRoutingId = held.Id, MessageSid = text.MessageSid }, ct);
                return true;
            }

            var message = NewMessage(@case, from, to, held.Body, held.MessageSid, held.ReceivedAt, "question");
            if (offer is not null) offer.RephraseResolvedAt = now;
            db.Messages.Add(message);

            // The answer's own Sid is claimed together with the Message (which carries the held
            // text's Sid), so a retried answer or a racing second answer routes it only once.
            var heldSid = held.MessageSid;
            if (!await SaveClaimingSidAsync(text.MessageSid, @case.Id, ct,
                    alreadyDone: () => !string.IsNullOrEmpty(heldSid)
                        ? db.Messages.AnyAsync(m => m.ProviderMessageSid == heldSid, ct)
                        : Task.FromResult(false)))
            {
                return true; // disposing the transaction rolls back the resolution
            }
            await tx.CommitAsync(ct);

            await RoutingLog.AppendAsync(db, clock, user.Id, "routing.answered",
                new { pendingRoutingId = held.Id, caseId = @case.Id, messageId = message.Id, MessageSid = text.MessageSid }, ct);
            await AuditAbandonedOfferAsync(offer, message, text, ct);
            await relayQueue.EnqueueAsync(new RelayJob(message.Id), ct);
            return true;
        }

        // A short single-word unmatched reply ("Alcie") is likely a typo, so ask once more.
        // Anything else is a new message. A text that names its own recipient ("#4821 ok",
        // "Alice: ok") is never a typo.
        if (LooksLikeATypo(text.Body, options) && !held.Reasked)
        {
            held.Reasked = true;
            if (!await SaveClaimingSidAsync(text.MessageSid, Guid.Empty, ct)) return true;

            await RoutingLog.AppendAsync(db, clock, user.Id, "routing.reasked",
                new { pendingRoutingId = held.Id, MessageSid = text.MessageSid }, ct);
            await NotifyAsync(text, SmsCopy.WhichPerson(options), ct);
            return true;
        }

        // If another request resolved the question first (e.g. a racing answer routed it), the
        // held text was handled there: no notice. Either way this text is handled as a new one.
        if (await PendingRoutingResolution.TryResolveAsync(db, held, "abandoned", now, null, ct))
        {
            await RoutingLog.AppendAsync(db, clock, user.Id, "routing.abandoned",
                new { pendingRoutingId = held.Id, MessageSid = text.MessageSid }, ct);
            await NotifyAsync(text, SmsCopy.RoutingAbandoned, ct);
        }
        return false;
    }

    private static bool LooksLikeATypo(string body, IReadOnlyList<CaseOption> options)
    {
        var reply = body.Trim();
        return reply.Length <= ReaskMaxLength
            && !reply.Any(char.IsWhiteSpace)
            && RecipientChoice.ParsePrefix(reply, options) is null;
    }

    // ── 5. Rephrase reply ────────────────────────────────────────────────

    private async Task HandleRephraseReplyAsync(Message offer, InboundText text, CancellationToken ct)
    {
        if (!await SaveClaimingSidAsync(text.MessageSid, offer.CaseId, ct)) return;

        await auditLog.AppendAsync(offer.CaseId, "rephrase.reply",
            new { messageId = offer.Id, reply = text.Body, MessageSid = text.MessageSid }, ct);
        await relayQueue.EnqueueAsync(new RelayJob(offer.Id, RephraseReply: text.Body), ct);
    }

    // ── 6. New text ──────────────────────────────────────────────────────

    private async Task RouteNewTextAsync(User user, InboundText text, Message? offer, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        switch (await _router.DecideAsync(db, user, text.Body, ct))
        {
            case RouteDecision.Routed routed:
            {
                var message = NewMessage(routed.Case, routed.From, routed.To, routed.Body, text.MessageSid, now, routed.RoutedBy);
                db.Messages.Add(message);
                // A new text while an offer is pending abandons the offer; the text is moderated as normal.
                if (offer is not null) offer.RephraseResolvedAt = now;
                await db.SaveChangesAsync(ct);

                await AuditAbandonedOfferAsync(offer, message, text, ct);
                await relayQueue.EnqueueAsync(new RelayJob(message.Id), ct);
                return;
            }

            case RouteDecision.Ask ask:
            {
                var held = new PendingRouting
                {
                    Id = Guid.NewGuid(),
                    UserId = user.Id,
                    Body = text.Body,
                    MessageSid = text.MessageSid,
                    FromE164 = text.From,
                    ToE164 = text.To,
                    ReceivedAt = now,
                    ExpiresAt = now + QuestionLifetime,
                    OptionCaseIdsJson = JsonSerializer.Serialize(ask.Options.Select(o => o.CaseId)),
                };
                db.PendingRoutings.Add(held);
                // Only one open question per user: asking abandons an open rephrase offer.
                if (offer is not null) offer.RephraseResolvedAt = now;

                if (!await SaveClaimingSidAsync(text.MessageSid, Guid.Empty, ct)) return;

                await RoutingLog.AppendAsync(db, clock, user.Id, "routing.asked",
                    new { pendingRoutingId = held.Id, options = ask.Options.Select(o => o.CaseId), MessageSid = text.MessageSid }, ct);
                await AuditAbandonedOfferAsync(offer, supersededBy: null, text, ct);
                await NotifyAsync(text, SmsCopy.WhichPerson(ask.Options), ct);
                return;
            }

            case RouteDecision.EmptyAfterPrefix empty:
                await NotRoutedAsync(user, text, "routing.empty-after-prefix", SmsCopy.EmptyAfterPrefix(empty.OtherName), ct);
                return;

            case RouteDecision.OnlyPending pending:
                await NotRoutedAsync(user, text, "routing.only-pending", SmsCopy.NotJoinedYet(pending.OtherName), ct);
                return;

            case RouteDecision.NoOpenCase:
                await NotRoutedAsync(user, text, "routing.no-open-case", SmsCopy.NoOpenCase, ct);
                return;

            default:
                throw new InvalidOperationException("Unhandled route decision.");
        }
    }

    private async Task NotRoutedAsync(User user, InboundText text, string eventType, string notice, CancellationToken ct)
    {
        if (!await SaveClaimingSidAsync(text.MessageSid, Guid.Empty, ct)) return;
        await RoutingLog.AppendAsync(db, clock, user.Id, eventType, new { MessageSid = text.MessageSid }, ct);
        await NotifyAsync(text, notice, ct);
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static Message NewMessage(
        Case @case, Party from, Party to, string body, string sid, DateTimeOffset createdAt, string routedBy) => new()
    {
        Id = Guid.NewGuid(),
        CaseId = @case.Id,
        FromPartyId = from.Id,
        ToPartyId = to.Id,
        ProviderMessageSid = sid,
        OriginalText = body,
        Authorship = Authorship.User,
        DeliveryState = DeliveryState.Received,
        CreatedAt = createdAt,
        RoutedBy = routedBy,
    };

    /// <summary>
    /// The offer's case floor records that a newer text superseded it. The payload references the
    /// superseding message only when it is in the same case: a case floor never carries ids or
    /// Sids from another case or from a held (unrouted) text.
    /// </summary>
    private async Task AuditAbandonedOfferAsync(Message? offer, Message? supersededBy, InboundText text, CancellationToken ct)
    {
        if (offer is null) return;
        object payload = supersededBy is not null && supersededBy.CaseId == offer.CaseId
            ? new { messageId = offer.Id, supersededByMessageId = supersededBy.Id, MessageSid = text.MessageSid }
            : new { messageId = offer.Id, reason = "newer-text" };
        await auditLog.AppendAsync(offer.CaseId, "rephrase.abandoned", payload, ct);
    }

    /// <summary>
    /// Saves pending changes together with a ProcessedInboundSid claim for <paramref name="sid"/>.
    /// Returns false if another request already handled this text (the claim, or whatever
    /// <paramref name="alreadyDone"/> checks, conflicted); pending changes are then discarded.
    /// Any other failure propagates so Twilio retries. An empty Sid cannot be claimed.
    /// </summary>
    private async Task<bool> SaveClaimingSidAsync(
        string sid, Guid caseId, CancellationToken ct, Func<Task<bool>>? alreadyDone = null)
    {
        if (!string.IsNullOrEmpty(sid))
            db.ProcessedInboundSids.Add(new ProcessedInboundSid { Sid = sid, CaseId = caseId, ReceivedAt = clock.GetUtcNow() });

        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (!string.IsNullOrEmpty(sid) && await db.ProcessedInboundSids.AnyAsync(s => s.Sid == sid, ct))
                return false;
            if (alreadyDone is not null && await alreadyDone())
                return false;
            throw;
        }
    }

    private async Task NotifyAsync(InboundText text, string body, CancellationToken ct)
    {
        try
        {
            await smsSender.SendAsync(text.To, text.From, body, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to send notice (SID={MessageSid})", text.MessageSid);
        }
    }
}
