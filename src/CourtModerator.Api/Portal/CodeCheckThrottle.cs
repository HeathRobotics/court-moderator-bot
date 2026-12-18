using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Inbound;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Portal;

/// <summary>
/// Throttle for web endpoints that check a code (invitation or join): guessing is limited per phone and
/// per client IP, with its own counters (web rows carry a client IP, SMS JOIN rows do not).
/// The failed attempt is written first and counted with the others, so concurrent guesses cannot all
/// pass the check; on a valid code the same row is flipped to succeeded.
/// </summary>
public sealed class CodeCheckAttempt
{
    private readonly AppDbContext _db;
    private readonly JoinAttempt _row;

    internal CodeCheckAttempt(AppDbContext db, JoinAttempt row, bool throttled)
    {
        _db = db;
        _row = row;
        Throttled = throttled;
    }

    public bool Throttled { get; }

    public static IResult TooManyTries() =>
        Results.Json(new { error = "Too many tries. Please wait and try again." },
            statusCode: StatusCodes.Status429TooManyRequests);

    public async Task SucceededAsync(CancellationToken ct)
    {
        _row.Succeeded = true;
        await _db.SaveChangesAsync(ct);
    }
}

public static class CodeCheckThrottle
{
    private const int MaxFailuresPerIp = 20;

    public static async Task<CodeCheckAttempt> BeginAsync(
        AppDbContext db, string phone, string? clientIp, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var ipKey = clientIp ?? "unknown";
        var attempt = new JoinAttempt { PhoneE164 = phone, At = now, Succeeded = false, ClientIp = ipKey };
        db.JoinAttempts.Add(attempt);
        await db.SaveChangesAsync(ct);
        var failures = (await db.JoinAttempts.AsNoTracking()
                .Where(a => !a.Succeeded && a.ClientIp != null && (a.PhoneE164 == phone || a.ClientIp == ipKey))
                .Select(a => new { a.PhoneE164, a.ClientIp, a.At }).ToListAsync(ct))
            .Where(a => now - a.At < InboundFlow.JoinThrottleWindow).ToList();
        var throttled = failures.Count(a => a.PhoneE164 == phone) > InboundFlow.JoinMaxFailures
            || failures.Count(a => a.ClientIp == ipKey) > MaxFailuresPerIp;
        return new CodeCheckAttempt(db, attempt, throttled);
    }
}
