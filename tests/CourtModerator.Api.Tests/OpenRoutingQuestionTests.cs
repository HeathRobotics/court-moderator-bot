using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Inbound;
using CourtModerator.Api.Tests.Fakes;
using CourtModerator.Api.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace CourtModerator.Api.Tests;

public sealed class OpenRoutingQuestionTests : IDisposable
{
    private const string Platform = "+15550001000";
    private const string Phone = "+15551110001";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly CommandHookInterceptor _hook = new();
    private readonly AppDbContext _db;
    private readonly FakeSmsSender _sms = new();
    private readonly User _user = new() { Id = Guid.NewGuid(), PhoneE164 = Phone, DisplayName = "Alex", CreatedAt = DateTimeOffset.UtcNow };

    public OpenRoutingQuestionTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).AddInterceptors(_hook).Options);
        _db.Database.EnsureCreated();
        _db.Users.Add(_user);
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private PendingRouting Held(string sid) => new()
    {
        Id = Guid.NewGuid(), UserId = _user.Id, Body = "held", MessageSid = sid, FromE164 = Phone, ToE164 = Platform,
        ReceivedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30), OptionCaseIdsJson = "[]",
    };

    private Task AbandonAsync() => OpenRoutingQuestion.AbandonForRephraseOfferAsync(
        _db, _sms, TimeProvider.System, NullLogger.Instance, _user.Id, Platform, Phone, default);

    [Fact]
    public async Task AbandonsOpenQuestionAndTellsTheSender()
    {
        _db.PendingRoutings.Add(Held("SM_open"));
        await _db.SaveChangesAsync();

        await AbandonAsync();

        Assert.Equal("abandoned", (await _db.PendingRoutings.AsNoTracking().SingleAsync()).Resolution);
        var sent = Assert.Single(_sms.Sent);
        Assert.Equal(SmsCopy.RoutingAbandoned, sent.Body);
        Assert.Equal(Platform, sent.From);
    }

    [Fact]
    public async Task QuestionResolvedConcurrentlyIsLeftAloneAndNoNoticeIsSent()
    {
        var held = Held("SM_raced");
        _db.PendingRoutings.Add(held);
        await _db.SaveChangesAsync();
        // An answer routes the held text just before this abandonment writes.
        _hook.Arm("UPDATE \"PendingRoutings\"", async command =>
        {
            await using var race = command.Connection!.CreateCommand();
            race.Transaction = command.Transaction;
            race.CommandText = "UPDATE \"PendingRoutings\" SET \"ResolvedAt\" = $at, \"Resolution\" = 'routed' WHERE \"Id\" = $id";
            race.Parameters.Add(new SqliteParameter("$at", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz")));
            race.Parameters.Add(new SqliteParameter("$id", held.Id.ToString().ToUpperInvariant()));
            Assert.Equal(1, await race.ExecuteNonQueryAsync());
        });

        await AbandonAsync();

        Assert.True(_hook.Fired);
        Assert.Equal("routed", (await _db.PendingRoutings.AsNoTracking().SingleAsync()).Resolution);
        Assert.Empty(_sms.Sent);
        Assert.DoesNotContain(await _db.RoutingLog.ToListAsync(), e => e.EventType == "routing.abandoned");
    }
}
