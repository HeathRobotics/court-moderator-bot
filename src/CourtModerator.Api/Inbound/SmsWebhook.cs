using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Sms;
using CourtModerator.Api.Worker;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Twilio.Security;

namespace CourtModerator.Api.Inbound;

/// <summary>
/// Handles POST /sms/inbound — Twilio's inbound SMS webhook.
/// </summary>
public static class SmsWebhook
{
    private const string EmptyTwiml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response></Response>";

    public static void MapSmsWebhook(this WebApplication app)
    {
        app.MapPost("/sms/inbound", HandleAsync);
    }

    private static async Task<IResult> HandleAsync(
        HttpRequest request,
        AppDbContext db,
        IAuditLog auditLog,
        IRelayQueue relayQueue,
        ISmsSender smsSender,
        IConfiguration config,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        // ── 1. Validate Twilio signature ──────────────────────────────────
        // Never validate with an empty key: an HMAC over an empty key is forgeable.
        var authToken = config["Twilio:AuthToken"];
        if (string.IsNullOrEmpty(authToken))
        {
            logger.LogError("Twilio:AuthToken is not configured; rejecting inbound webhook.");
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        var validator = new RequestValidator(authToken);

        var webhookBaseUrl = config["Twilio:WebhookBaseUrl"];
        string requestUrl;
        if (!string.IsNullOrWhiteSpace(webhookBaseUrl))
        {
            requestUrl = $"{webhookBaseUrl.TrimEnd('/')}/sms/inbound";
        }
        else
        {
            requestUrl = $"{request.Scheme}://{request.Host}/sms/inbound";
        }

        // Read form body for signature computation. Twilio always posts a form; anything else is not Twilio.
        if (!request.HasFormContentType)
        {
            return Results.BadRequest();
        }

        var form = await request.ReadFormAsync(ct);
        var postParams = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in form.Keys)
        {
            postParams[key] = form[key].ToString();
        }

        var twilioSignature = request.Headers["X-Twilio-Signature"].ToString();
        // The Twilio validator throws on an empty signature rather than returning false.
        if (string.IsNullOrEmpty(twilioSignature) || !validator.Validate(requestUrl, postParams, twilioSignature))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        // ── 2. Extract Twilio params ──────────────────────────────────────
        var from = postParams.GetValueOrDefault("From", string.Empty);
        var to = postParams.GetValueOrDefault("To", string.Empty);
        var body = postParams.GetValueOrDefault("Body", string.Empty);
        var messageSid = postParams.GetValueOrDefault("MessageSid", string.Empty);

        // ── 3. Deduplicate by MessageSid ─────────────────────────────────
        if (!string.IsNullOrEmpty(messageSid))
        {
            var exists = await db.Messages
                .AnyAsync(m => m.ProviderMessageSid == messageSid, ct)
                || await db.ProcessedInboundSids.AnyAsync(p => p.Sid == messageSid, ct);
            if (exists)
            {
                return TwimlOk();
            }
        }

        // ── 4. Resolve route ─────────────────────────────────────────────
        var router = new InboundRouter();
        var route = await router.ResolveAsync(db, to, from, ct);

        if (route is null)
        {
            // Check whether the To number maps to any case at all
            var caseNumber = await db.CaseNumbers
                .FirstOrDefaultAsync(n => n.TwilioNumberE164 == to, ct);

            if (caseNumber is not null)
            {
                // The To number is a known case number, but From is not a party on that case
                await auditLog.AppendAsync(
                    caseNumber.CaseId,
                    "inbound.unrecognized",
                    new { From = from, To = to, MessageSid = messageSid },
                    ct);
            }
            else
            {
                // The To number maps to no case at all — log via ILogger
                logger.LogWarning(
                    "Inbound SMS to unknown number {To} from {From} (SID={MessageSid})",
                    to, from, messageSid);
            }

            return TwimlOk();
        }

        // ── 4b. Command / rephrase-reply interception (before any Message row) ──
        var pending = await PendingRephrase.FindAsync(db, route.Case.Id, route.FromParty.Id, ct);
        var kind = CommandParser.Classify(body, pending is not null);

        if (kind != InboundKind.NewMessage && !await TryMarkProcessedAsync(db, messageSid, route.Case.Id, ct))
        {
            return TwimlOk(); // concurrent retry already claimed this Sid
        }

        if (kind == InboundKind.Command)
        {
            // Audited as command.<keyword>. HELP/INFO get the help menu; the opt-out/opt-in
            // keywords are only recorded (Twilio handles the compliance side).
            var keyword = body.Trim().ToLowerInvariant();
            await auditLog.AppendAsync(route.Case.Id, $"command.{keyword}",
                new { From = from, MessageSid = messageSid }, ct);

            if (CommandParser.IsHelp(body))
            {
                try
                {
                    await smsSender.SendAsync(to, route.FromParty.PhoneE164, SmsCopy.HelpMenu, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Failed to send help menu (SID={MessageSid})", messageSid);
                }
            }

            return TwimlOk();
        }

        if (kind == InboundKind.RephraseReply)
        {
            await auditLog.AppendAsync(route.Case.Id, "rephrase.reply",
                new { messageId = pending!.Id, reply = body, MessageSid = messageSid }, ct);
            await relayQueue.EnqueueAsync(new RelayJob(pending.Id, RephraseReply: body), ct);
            return TwimlOk();
        }

        // ── 5. Persist Message ───────────────────────────────────────────
        var message = new Message
        {
            Id = Guid.NewGuid(),
            CaseId = route.Case.Id,
            FromPartyId = route.FromParty.Id,
            ToPartyId = route.ToParty.Id,
            ProviderMessageSid = messageSid,
            OriginalText = body,
            Authorship = Authorship.User,
            DeliveryState = DeliveryState.Received,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        db.Messages.Add(message);

        // New text while an offer is pending abandons the offer; the text is moderated as normal.
        if (pending is not null)
            pending.RephraseResolvedAt = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(ct);

        if (pending is not null)
        {
            await auditLog.AppendAsync(route.Case.Id, "rephrase.abandoned",
                new { messageId = pending.Id, supersededByMessageId = message.Id, MessageSid = messageSid }, ct);
        }

        // ── 6. Enqueue relay job ─────────────────────────────────────────
        await relayQueue.EnqueueAsync(new RelayJob(message.Id), ct);

        return TwimlOk();
    }

    /// <summary>
    /// Claims the Sid before side effects. Returns false if another request already claimed it.
    /// An empty Sid cannot be deduplicated and is always processed.
    /// </summary>
    private static async Task<bool> TryMarkProcessedAsync(
        AppDbContext db, string messageSid, Guid caseId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(messageSid)) return true;

        var row = new ProcessedInboundSid { Sid = messageSid, CaseId = caseId, ReceivedAt = DateTimeOffset.UtcNow };
        db.ProcessedInboundSids.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            db.Entry(row).State = EntityState.Detached;

            // Only a genuine duplicate-Sid conflict means "already processed".
            // Any other failure (timeout, deadlock, ...) must propagate so Twilio retries.
            if (await db.ProcessedInboundSids.AnyAsync(s => s.Sid == messageSid, ct))
            {
                return false;
            }

            throw;
        }
    }

    private static IResult TwimlOk() =>
        Results.Content(EmptyTwiml, "text/xml");
}
