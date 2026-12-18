using System.Text.RegularExpressions;
using CourtModerator.Api.Auth;
using CourtModerator.Api.Data;
using CourtModerator.Api.Tests.Fakes;
using CourtModerator.Api.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CourtModerator.Api.Tests;

internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

public sealed class OtpServiceTests : IDisposable
{
    private const string Phone = "+15550000001";
    private const string Platform = "+15550009999";

    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly FakeSmsSender _sms = new();
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
    private readonly OtpService _otp;

    public OtpServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:OtpKey"] = "test-otp-key",
            ["Twilio:PlatformNumber"] = Platform,
        }).Build();
        _otp = new OtpService(_db, _sms, config, _clock);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private string LastCode() => Regex.Match(_sms.Sent[^1].Body, @"\b(\d{6})\b").Groups[1].Value;

    private Task<OtpRequestOutcome> Request(string phone = Phone, string? ip = null) =>
        _otp.RequestAsync(phone, "signin", null, ip, CancellationToken.None);

    [Fact]
    public async Task SendsSixDigitCodeWithRegisteredWording()
    {
        Assert.Equal(OtpRequestOutcome.Sent, await Request());

        var sent = Assert.Single(_sms.Sent);
        Assert.Equal(Platform, sent.From);
        Assert.Equal(Phone, sent.To);
        Assert.Matches(@"^\d{6}$", LastCode());
        Assert.Equal(SmsCopy.SignInCode(LastCode()), sent.Body);
    }

    [Fact]
    public async Task StoresOnlyAHash()
    {
        await Request();

        var stored = Assert.Single(await _db.OtpChallenges.ToListAsync());
        Assert.NotEqual(LastCode(), stored.CodeHash);
        Assert.DoesNotContain(LastCode(), stored.CodeHash);
        Assert.Equal(64, stored.CodeHash.Length); // HMAC-SHA256 hex, not a short code
    }

    [Fact]
    public async Task SecondRequestWithinAMinuteIsThrottled()
    {
        await Request();
        _clock.Advance(TimeSpan.FromSeconds(59));

        Assert.Equal(OtpRequestOutcome.Throttled, await Request());
        Assert.Single(_sms.Sent);

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(OtpRequestOutcome.Sent, await Request());
    }

    [Fact]
    public async Task SixthRequestInAnHourIsThrottled()
    {
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(OtpRequestOutcome.Sent, await Request());
            _clock.Advance(TimeSpan.FromSeconds(61));
        }

        Assert.Equal(OtpRequestOutcome.Throttled, await Request());
        Assert.Equal(5, _sms.Sent.Count);
    }

    [Fact]
    public async Task TwentyFirstRequestFromOneIpIsThrottled()
    {
        for (var i = 0; i < 20; i++)
            Assert.Equal(OtpRequestOutcome.Sent, await Request($"+1555000{i:D4}", "203.0.113.7"));

        Assert.Equal(OtpRequestOutcome.Throttled, await Request("+15550009000", "203.0.113.7"));
        Assert.Equal(OtpRequestOutcome.Sent, await Request("+15550009001", "203.0.113.8"));
    }

    [Fact]
    public async Task CorrectCodeVerifiesOnce()
    {
        await Request();
        var code = LastCode();

        var challenge = await _otp.VerifyAsync(Phone, code, CancellationToken.None);

        Assert.NotNull(challenge);
        Assert.Equal(Phone, challenge.PhoneE164);
        Assert.Null(await _otp.VerifyAsync(Phone, code, CancellationToken.None));
    }

    [Fact]
    public async Task ExpiredCodeFails()
    {
        await Request();
        _clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));

        Assert.Null(await _otp.VerifyAsync(Phone, LastCode(), CancellationToken.None));
    }

    [Fact]
    public async Task FiveWrongTriesVoidTheCode()
    {
        await Request();
        var wrong = LastCode() == "000000" ? "111111" : "000000";

        for (var i = 0; i < 5; i++)
            Assert.Null(await _otp.VerifyAsync(Phone, wrong, CancellationToken.None));

        Assert.Null(await _otp.VerifyAsync(Phone, LastCode(), CancellationToken.None));
    }

    [Fact]
    public async Task VerifyUsesTheNewestCode()
    {
        await Request();
        var first = LastCode();
        _clock.Advance(TimeSpan.FromSeconds(61));
        await Request();
        var second = LastCode();
        if (first == second) return;

        Assert.Null(await _otp.VerifyAsync(Phone, first, CancellationToken.None));
        Assert.NotNull(await _otp.VerifyAsync(Phone, second, CancellationToken.None));
    }

    [Fact]
    public async Task VoidedNewestChallengeDoesNotFallBackToOlder()
    {
        await Request();
        var older = LastCode();
        _clock.Advance(TimeSpan.FromSeconds(61));
        await Request();
        var newer = LastCode();
        if (older == newer) return;
        var wrong = Enumerable.Range(0, 1000).Select(i => i.ToString("D6")).First(c => c != older && c != newer);

        for (var i = 0; i < 5; i++) await _otp.VerifyAsync(Phone, wrong, CancellationToken.None);

        Assert.Null(await _otp.VerifyAsync(Phone, older, CancellationToken.None));
        Assert.Null(await _otp.VerifyAsync(Phone, newer, CancellationToken.None));
    }

    [Fact]
    public async Task CorrectCodeOnTheFifthAttemptStillSucceeds()
    {
        await Request();
        var wrong = LastCode() == "000000" ? "111111" : "000000";
        for (var i = 0; i < 4; i++) Assert.Null(await _otp.VerifyAsync(Phone, wrong, CancellationToken.None));

        Assert.NotNull(await _otp.VerifyAsync(Phone, LastCode(), CancellationToken.None));
    }

    [Fact]
    public async Task ExpiredChallengeCannotBeConsumed()
    {
        await Request();
        var code = LastCode();
        _clock.Advance(TimeSpan.FromMinutes(11));

        Assert.Null(await _otp.VerifyAsync(Phone, code, CancellationToken.None));
        Assert.Null((await _db.OtpChallenges.AsNoTracking().SingleAsync()).ConsumedAt);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task BlankCodeFailsWithoutThrowing(string? code)
    {
        await Request();
        Assert.Null(await _otp.VerifyAsync(Phone, code!, CancellationToken.None));
    }

    [Fact]
    public async Task MissingKeyThrows()
    {
        var otp = new OtpService(_db, _sms, new ConfigurationBuilder().Build(), _clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => otp.RequestAsync(Phone, "signin", null, null, CancellationToken.None));
    }
}
