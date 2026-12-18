using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Inbound;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Portal;

/// <summary>
/// One web code check (invitation or join). A request that is already throttled is refused before
/// anything is written. Otherwise a failed attempt is written first and counted with the others, so
/// concurrent guesses cannot all pass the check; on a valid code the same row is flipped to succeeded.
/// </summary>
public sealed class CodeCheckAttempt
{
    private readonly AppDbContext _db;
    private readonly JoinAttempt? _row;

    internal CodeCheckAttempt(AppDbContext db, JoinAttempt? row, bool throttled)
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
        if (_row is null) return;
        _row.Succeeded = true;
        await _db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Throttles for web endpoints that check a code (Ruling R17), each with its own counter:
/// <list type="bullet">
/// <item>Unauthenticated sign-up checks: per client IP only (<see cref="MaxFailuresPerIp"/>). Rows have a
/// client IP and no user. The typed phone is not a key, so naming someone's phone cannot lock them out.</item>
/// <item>Signed-in create and join: per user (<see cref="MaxFailuresPerUser"/>). Rows carry the user id.</item>
/// </list>
/// SMS JOIN rows (no client IP) are counted by <see cref="InboundFlow"/> alone.
/// </summary>
public static class CodeCheckThrottle
{
    public const int MaxFailuresPerIp = 20;
    public const int MaxFailuresPerUser = InboundFlow.JoinMaxFailures;

    public static Task<CodeCheckAttempt> BeginSignupAsync(
        AppDbContext db, string phone, string? clientIp, TimeProvider clock, CancellationToken ct)
    {
        var ipKey = clientIp ?? "unknown";
        return BeginAsync(db, clock, MaxFailuresPerIp,
            a => !a.Succeeded && a.UserId == null && a.ClientIp == ipKey,
            now => new JoinAttempt { PhoneE164 = phone, At = now, Succeeded = false, ClientIp = ipKey }, ct);
    }

    public static Task<CodeCheckAttempt> BeginForUserAsync(
        AppDbContext db, User user, string? clientIp, TimeProvider clock, CancellationToken ct)
    {
        var userId = user.Id;
        return BeginAsync(db, clock, MaxFailuresPerUser,
            a => !a.Succeeded && a.UserId == userId,
            now => new JoinAttempt
            {
                PhoneE164 = user.PhoneE164, At = now, Succeeded = false, ClientIp = clientIp ?? "unknown", UserId = userId,
            }, ct);
    }

    private static async Task<CodeCheckAttempt> BeginAsync(
        AppDbContext db, TimeProvider clock, int maxFailures,
        System.Linq.Expressions.Expression<Func<JoinAttempt, bool>> failuresForKey,
        Func<DateTimeOffset, JoinAttempt> newRow, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (await RecentFailuresAsync(db, failuresForKey, now, ct) >= maxFailures)
            return new CodeCheckAttempt(db, null, throttled: true);

        var row = newRow(now);
        db.JoinAttempts.Add(row);
        await db.SaveChangesAsync(ct);
        // Concurrent guesses that all passed the pre-check: the ones past the cap are refused.
        var throttled = await RecentFailuresAsync(db, failuresForKey, now, ct) > maxFailures;
        return new CodeCheckAttempt(db, row, throttled);
    }

    /// <summary>
    /// Failures for one key inside the window. SQL Server filters the window in the query; SQLite
    /// cannot compare <see cref="DateTimeOffset"/>, so there only the key's timestamps are loaded.
    /// </summary>
    private static async Task<int> RecentFailuresAsync(
        AppDbContext db, System.Linq.Expressions.Expression<Func<JoinAttempt, bool>> failuresForKey,
        DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - InboundFlow.JoinThrottleWindow;
        var query = db.JoinAttempts.AsNoTracking().Where(failuresForKey);
        if (db.Database.IsSqlServer())
            return await query.CountAsync(a => a.At > cutoff, ct);
        return (await query.Select(a => a.At).ToListAsync(ct)).Count(at => at > cutoff);
    }
}
