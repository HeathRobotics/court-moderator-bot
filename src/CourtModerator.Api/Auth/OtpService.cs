using System.Security.Cryptography;
using System.Text;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Sms;
using CourtModerator.Api.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CourtModerator.Api.Auth;

public enum OtpRequestOutcome { Sent, Throttled }

/// <summary>
/// One-time sign-in codes sent by SMS. Codes are stored only as HMAC-SHA256 keyed by
/// <c>Auth:OtpKey</c>. Send limits are counted from stored challenges so they survive restarts.
/// </summary>
public sealed class OtpService(AppDbContext db, ISmsSender sms, IConfiguration config, TimeProvider clock)
{
    public const int CodeLifetimeMinutes = 10;
    public const int MaxFailedAttempts = 5;
    private const int PerPhoneHourLimit = 5;
    private const int PerIpHourLimit = 20;
    private static readonly TimeSpan PerPhoneInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    public async Task<OtpRequestOutcome> RequestAsync(
        string phoneE164, string purpose, string? signupJson, string? clientIp, CancellationToken ct)
    {
        var key = Key();
        var now = clock.GetUtcNow();

        // SQLite cannot compare DateTimeOffset in queries: filter by column in SQL, times in memory.
        var forPhone = (await db.OtpChallenges.AsNoTracking()
            .Where(c => c.PhoneE164 == phoneE164).Select(c => c.CreatedAt).ToListAsync(ct)).ToList();
        if (forPhone.Any(t => now - t < PerPhoneInterval)) return OtpRequestOutcome.Throttled;
        if (forPhone.Count(t => now - t < Hour) >= PerPhoneHourLimit) return OtpRequestOutcome.Throttled;

        if (!string.IsNullOrEmpty(clientIp))
        {
            var forIp = await db.OtpChallenges.AsNoTracking()
                .Where(c => c.ClientIp == clientIp).Select(c => c.CreatedAt).ToListAsync(ct);
            if (forIp.Count(t => now - t < Hour) >= PerIpHourLimit) return OtpRequestOutcome.Throttled;
        }

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        db.OtpChallenges.Add(new OtpChallenge
        {
            Id = Guid.NewGuid(),
            PhoneE164 = phoneE164,
            CodeHash = Hash(key, code),
            Purpose = purpose,
            SignupJson = signupJson,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(CodeLifetimeMinutes),
            ClientIp = clientIp,
        });
        await db.SaveChangesAsync(ct);

        await sms.SendAsync(config["Twilio:PlatformNumber"]
            ?? throw new InvalidOperationException("Twilio:PlatformNumber is not configured."),
            phoneE164, SmsCopy.SignInCode(code), ct);
        return OtpRequestOutcome.Sent;
    }

    /// <summary>
    /// The consumed challenge when the code is right for the newest live challenge; otherwise null.
    /// FailedAttempts counts attempts: each is recorded by a conditional UPDATE before the
    /// comparison, so concurrent guesses cannot exceed <see cref="MaxFailedAttempts"/>.
    /// </summary>
    public async Task<OtpChallenge?> VerifyAsync(string phoneE164, string code, CancellationToken ct)
    {
        var key = Key();
        if (string.IsNullOrWhiteSpace(code)) return null;
        var now = clock.GetUtcNow();

        // Newest unconsumed, unexpired challenge; never fall back to an older one.
        var live = (await db.OtpChallenges.AsNoTracking()
                .Where(c => c.PhoneE164 == phoneE164 && c.ConsumedAt == null).ToListAsync(ct))
            .Where(c => c.ExpiresAt > now)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefault();
        if (live is null || live.FailedAttempts >= MaxFailedAttempts) return null;

        // Spend an attempt first; zero rows means the cap was reached (or it was consumed) meanwhile.
        var spent = await db.OtpChallenges
            .Where(c => c.Id == live.Id && c.FailedAttempts < MaxFailedAttempts && c.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.FailedAttempts, c => c.FailedAttempts + 1), ct);
        if (spent != 1) return null;

        var expected = Encoding.UTF8.GetBytes(live.CodeHash);
        var actual = Encoding.UTF8.GetBytes(Hash(key, code.Trim()));
        if (!CryptographicOperations.FixedTimeEquals(expected, actual)) return null;

        // Atomic single use: only one caller flips ConsumedAt from null.
        var consumed = await db.OtpChallenges
            .Where(c => c.Id == live.Id && c.ConsumedAt == null && c.FailedAttempts <= MaxFailedAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, now), ct);
        if (consumed != 1) return null;
        live.ConsumedAt = now;
        return live;
    }

    private byte[] Key() => Encoding.UTF8.GetBytes(config["Auth:OtpKey"] is { Length: > 0 } k
        ? k
        : throw new InvalidOperationException("Auth:OtpKey is not configured."));

    private static string Hash(byte[] key, string code) =>
        Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(code)));
}
