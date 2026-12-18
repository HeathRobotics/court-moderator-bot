using System.Security.Claims;
using System.Text.Json;
using CourtModerator.Api.Auth;
using CourtModerator.Api.Cases;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Inbound;
using CourtModerator.Api.Sms;
using CourtModerator.Api.Worker;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Portal;

public static class AuthEndpoints
{
    public const string AppHeader = "X-Court-Moderator";

    private sealed record CodeRequest(string? Phone, string? Mode, string? Code, string? Name, bool? Consent);
    private sealed record VerifyRequest(string? Phone, string? Otp);
    /// <summary>
    /// What a sign-up code request carries to verify. <see cref="ConsentAt"/>, <see cref="ClientIp"/>,
    /// <see cref="UserAgent"/> and <see cref="ConsentTextVersion"/> are the consent evidence from the moment
    /// the box was ticked (before any text is sent); they are null only for challenges stored before they existed.
    /// </summary>
    private sealed record SignupData(
        string Name, string Code,
        DateTimeOffset? ConsentAt = null, string? ClientIp = null, string? UserAgent = null, string? ConsentTextVersion = null);

    /// <summary>The <c>/api</c> group: every state-changing call must carry the app header.</summary>
    public static RouteGroupBuilder MapPortalApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(RequireAppHeader);
        api.MapPost("/auth/code", RequestCode);
        api.MapPost("/auth/verify", Verify);
        api.MapPost("/auth/logout", (Delegate)Logout);
        api.MapGet("/me", Me).RequireAuthorization();
        api.MapCaseEndpoints();
        api.MapAdminEndpoints();
        return api;
    }

    private static async ValueTask<object?> RequireAppHeader(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var request = ctx.HttpContext.Request;
        var safe = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method);
        if (!safe && request.Headers[AppHeader] != "1")
            return Results.BadRequest(new { error = "Missing required header." });
        return await next(ctx);
    }

    private static async Task<IResult> RequestCode(
        CodeRequest body, HttpContext http, AppDbContext db, OtpService otp, CaseMembership membership,
        TimeProvider clock, CancellationToken ct)
    {
        var phone = PhoneNumbers.NormalizeUs(body.Phone);
        if (phone is null) return Results.BadRequest(new { error = "Enter a 10-digit US mobile number." });
        var ip = http.Connection.RemoteIpAddress?.ToString();

        if (body.Mode == "signup")
        {
            var name = body.Name?.Trim() ?? string.Empty;
            if (name.Length is 0 or > 40) return Results.BadRequest(new { error = "Enter your name." });
            if (body.Consent != true)
                return Results.BadRequest(new { error = "Please agree to receive text messages to continue." });
            var code = (body.Code ?? string.Empty).Trim();

            // Code guessing is throttled per client IP only (Ruling R17), never per typed phone.
            var attempt = await CodeCheckThrottle.BeginSignupAsync(db, phone, ip, clock, ct);
            if (attempt.Throttled) return CodeCheckAttempt.TooManyTries();

            if (!await IsUsableCodeAsync(code, db, membership, clock, ct))
                return Results.BadRequest(new { error = "That code isn't valid." });
            await attempt.SucceededAsync(ct);
            code = NormalizeCode(code);

            var evidence = new SignupData(name, code, clock.GetUtcNow(), ip, UserAgentOf(http), ConsentText.Version);
            var outcome = await otp.RequestAsync(phone, "signup", JsonSerializer.Serialize(evidence), ip, ct);
            return outcome == OtpRequestOutcome.Throttled
                ? Throttled()
                : Results.Ok(new { message = "We texted you a code." });
        }

        // Sign-in: the response never reveals whether the number has an account.
        // Throttled or not, known or not: identical answer (a throttled known phone simply gets no new text).
        // Known gap: a known phone does a DB insert plus an SMS send, so its response time differs.
        var exists = await db.Users.AnyAsync(u => u.PhoneE164 == phone, ct);
        if (exists) await otp.RequestAsync(phone, "signin", null, ip, ct);
        return Results.Ok(new { message = "If this number has an account, we texted a code." });
    }

    private static string? UserAgentOf(HttpContext http) =>
        http.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua : null;

    private static SignupData? ReadSignupData(OtpChallenge challenge) =>
        JsonSerializer.Deserialize<SignupData>(challenge.SignupJson ?? "{}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static IResult Throttled() =>
        Results.Json(new { error = "Please wait a minute and try again." }, statusCode: StatusCodes.Status429TooManyRequests);

    private static string NormalizeCode(string code) =>
        code.StartsWith("INV-", StringComparison.OrdinalIgnoreCase) ? code.ToUpperInvariant() : code;

    private static async Task<bool> IsUsableCodeAsync(
        string code, AppDbContext db, CaseMembership membership, TimeProvider clock, CancellationToken ct)
    {
        if (code.Length == 0) return false;
        if (code.StartsWith("INV-", StringComparison.OrdinalIgnoreCase))
        {
            var invitation = await db.InvitationCodes.FindAsync([code.ToUpperInvariant()], ct);
            return invitation is { UsedAt: null } && invitation.ExpiresAt > clock.GetUtcNow();
        }
        return (await membership.PreviewJoinAsync(null, code, ct)).Outcome == JoinOutcome.Joined;
    }

    private static async Task<IResult> Verify(
        VerifyRequest body, HttpContext http, AppDbContext db, OtpService otp, CaseMembership membership,
        ISmsSender sms, IConfiguration config, TimeProvider clock, ILoggerFactory loggers, CancellationToken ct)
    {
        var failed = Results.Json(new { error = "That code didn't work." }, statusCode: StatusCodes.Status401Unauthorized);
        var phone = PhoneNumbers.NormalizeUs(body.Phone);
        if (phone is null || string.IsNullOrWhiteSpace(body.Otp)) return failed;

        var challenge = await otp.VerifyAsync(phone, body.Otp, ct);
        if (challenge is null) return failed;

        var user = await db.Users.FirstOrDefaultAsync(u => u.PhoneE164 == phone, ct);
        var next = "/app/";
        var existedBefore = user is not null;

        if (challenge.Purpose == "signup" && !existedBefore)
        {
            var data = ReadSignupData(challenge);
            if (data is null || string.IsNullOrWhiteSpace(data.Name) || string.IsNullOrWhiteSpace(data.Code))
                return failed;

            user = new User
            {
                Id = Guid.NewGuid(), PhoneE164 = phone, DisplayName = data.Name, CreatedAt = clock.GetUtcNow(),
            };
            db.Users.Add(user);
            // The evidence is from when the box was ticked (stored with the challenge at code time).
            var consent = new ConsentRecord
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Method = "web",
                ConsentTextVersion = data.ConsentTextVersion ?? ConsentText.Version,
                At = data.ConsentAt ?? clock.GetUtcNow(),
                ClientIp = data.ConsentAt is null ? http.Connection.RemoteIpAddress?.ToString() : data.ClientIp,
                UserAgent = data.ConsentAt is null ? UserAgentOf(http) : data.UserAgent,
            };
            db.ConsentRecords.Add(consent);
            // Consent is recorded whether or not the code still works.
            await db.SaveChangesAsync(ct);

            // Floor first, then the registered opt-in confirmation: exactly once per new web sign-up.
            await SendOptInConfirmationAsync(sms, config, phone, loggers, ct);

            if (data.Code.StartsWith("INV-", StringComparison.Ordinal))
                next = $"/app/new?invite={Uri.EscapeDataString(data.Code)}";
            else
                await membership.JoinAsync(user, data.Code,
                    new JoinConsent("web", consent.Id, SendOptInConfirmation: false), ct);
        }
        else if (user is null)
        {
            return failed;
        }
        else if (challenge.Purpose == "signup" && ReadSignupData(challenge) is { Code.Length: > 0 } typed)
        {
            // A signup challenge for a phone that already has an account (possibly requested by someone
            // else) only signs in: no consent record and no join come from stored signup data. The typed
            // code is carried to the screen that uses it, where the in-app form (and its consent box) decides.
            next = typed.Code.StartsWith("INV-", StringComparison.Ordinal)
                ? $"/app/new?invite={Uri.EscapeDataString(typed.Code)}"
                : $"/app/?join={Uri.EscapeDataString(typed.Code)}";
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(PortalAuth.OperatorClaim, PortalAuth.IsOperatorPhone(config, user.PhoneE164) ? "true" : "false"),
            ],
            CookieAuthenticationDefaults.AuthenticationScheme);
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = true });
        return Results.Ok(new { next });
    }

    private static async Task SendOptInConfirmationAsync(
        ISmsSender sms, IConfiguration config, string to, ILoggerFactory loggers, CancellationToken ct)
    {
        try
        {
            var from = config["Twilio:PlatformNumber"] is { Length: > 0 } n
                ? n
                : throw new InvalidOperationException("Twilio:PlatformNumber is not configured");
            await sms.SendAsync(from, to, SmsCopy.OptInConfirmation, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            loggers.CreateLogger(typeof(AuthEndpoints)).LogError(ex, "Failed to send the opt-in confirmation");
        }
    }

    private static async Task<IResult> Logout(HttpContext http)
    {
        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.NoContent();
    }

    private static async Task<IResult> Me(ClaimsPrincipal principal, AppDbContext db, CancellationToken ct)
    {
        var id = PortalAuth.UserId(principal);
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);
        if (user is null) return Results.Unauthorized();
        return Results.Ok(new
        {
            name = user.DisplayName,
            phone = user.PhoneE164,
            isOperator = principal.HasClaim(PortalAuth.OperatorClaim, "true"),
            textsPaused = await TextsPausedAsync(db, user, ct),
        });
    }

    /// <summary>
    /// True when the user's most recent STOP-type or START-type command is an opt-out. Commands are
    /// recorded as <c>command.&lt;keyword&gt;</c> on the case floor (payload From = sender) when the
    /// user has exactly one active case, otherwise in the user's routing log; both are read.
    /// </summary>
    private static async Task<bool> TextsPausedAsync(AppDbContext db, User user, CancellationToken ct)
    {
        var keywords = CommandParser.OptOutKeywords
            .Concat(["START", "UNSTOP"]).Select(k => "command." + k.ToLowerInvariant()).ToList();

        var events = (await db.RoutingLog.AsNoTracking()
                .Where(e => e.UserId == user.Id && keywords.Contains(e.EventType))
                .Select(e => new { e.EventType, e.At }).ToListAsync(ct))
            .Select(e => (e.EventType, e.At)).ToList();

        var caseIds = await db.Parties.AsNoTracking().Where(p => p.UserId == user.Id).Select(p => p.CaseId).ToListAsync(ct);
        if (caseIds.Count > 0)
        {
            var floor = await db.AuditEntries.AsNoTracking()
                .Where(a => caseIds.Contains(a.CaseId) && keywords.Contains(a.EventType))
                .Select(a => new { a.EventType, a.PayloadJson, a.CreatedAt }).ToListAsync(ct);
            events.AddRange(floor.Where(a => SentBy(a.PayloadJson, user.PhoneE164)).Select(a => (a.EventType, a.CreatedAt)));
        }

        var latest = events.OrderByDescending(e => e.At).FirstOrDefault();
        return latest.EventType is { } type && type != "command.start" && type != "command.unstop";
    }

    private static bool SentBy(string payloadJson, string phone)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.EnumerateObject().Any(p =>
                    p.Name.Equals("from", StringComparison.OrdinalIgnoreCase)
                        && p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == phone);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
