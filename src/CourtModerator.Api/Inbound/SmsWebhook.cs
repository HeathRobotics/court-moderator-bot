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
        var authToken = config["Twilio:AuthToken"] ?? string.Empty;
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

        // Read form body for signature computation
        var form = await request.ReadFormAsync(ct);
        var postParams = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in form.Keys)
        {
            postParams[key] = form[key].ToString();
        }

        var twilioSignature = request.Headers["X-Twilio-Signature"].ToString();
        if (!validator.Validate(requestUrl, postParams, twilioSignature))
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
                .AnyAsync(m => m.ProviderMessageSid == messageSid, ct);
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

        if (kind == InboundKind.Command)
        {
            if (body.Trim().Equals("HELP", StringComparison.OrdinalIgnoreCase))
            {
                await auditLog.AppendAsync(route.Case.Id, "command.help",
                    new { From = from, MessageSid = messageSid }, ct);
                await smsSender.SendAsync(to, route.FromParty.PhoneE164, SmsCopy.HelpMenu, ct);
            }
            else
            {
                // Twilio handles opt-out compliance; we only record it.
                await auditLog.AppendAsync(route.Case.Id, "command.stop",
                    new { From = from, MessageSid = messageSid }, ct);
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
            DeliveryState = DeliveryState.PendingRephrase,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        db.Messages.Add(message);
        await db.SaveChangesAsync(ct);

        // ── 6. Enqueue relay job ─────────────────────────────────────────
        await relayQueue.EnqueueAsync(new RelayJob(message.Id), ct);

        return TwimlOk();
    }

    private static IResult TwimlOk() =>
        Results.Content(EmptyTwiml, "text/xml");
}
