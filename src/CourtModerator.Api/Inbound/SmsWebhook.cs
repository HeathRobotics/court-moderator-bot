using CourtModerator.Api.Cases;
using CourtModerator.Api.Data;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Sms;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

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
        CaseMembership membership,
        IConfiguration config,
        TimeProvider clock,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        // ── 1. Validate Twilio signature ──────────────────────────────────
        var (rejection, postParams) = await TwilioRequest.ReadValidatedFormAsync(request, "/sms/inbound", config, logger, ct);
        if (rejection is not null)
            return rejection;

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

        // ── 4. Route by sender (shared platform number) ──────────────────
        var flow = new InboundFlow(db, auditLog, relayQueue, smsSender, membership, clock, logger);
        await flow.ProcessAsync(new InboundText(from, to, body, messageSid), ct);

        return TwimlOk();
    }

    private static IResult TwimlOk() =>
        Results.Content(EmptyTwiml, "text/xml");
}
