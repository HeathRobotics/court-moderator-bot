using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Facts;
using CourtModerator.Api.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CourtModerator.Api.Tests;

public sealed class FactWorkerTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 20, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
    private const string Empty = "{\"new_facts\":[],\"supersede_fact_ids\":[],\"unsettle_fact_ids\":[]}";

    private readonly Guid _caseId = Guid.NewGuid();
    private readonly Guid _alice = Guid.NewGuid();
    private readonly Guid _bob = Guid.NewGuid();
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _services;
    private readonly FakeAnthropicInvoker _invoker = new("{}");
    private readonly FactWorker _worker;

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    public FactWorkerTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var sc = new ServiceCollection();
        sc.AddSingleton(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        sc.AddScoped(sp => new AppDbContext(sp.GetRequiredService<DbContextOptions<AppDbContext>>()));
        sc.AddSingleton<CourtModerator.Api.Moderation.IAnthropicInvoker>(_invoker);
        sc.AddSingleton<TimeProvider>(new FixedTime(Now));
        sc.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        sc.AddLogging();
        sc.AddScoped<FactExtractor>();
        _services = sc.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Cases.Add(new Case
        {
            Id = _caseId, ShortId = "4001", Status = CaseStatus.Active, CreatedAt = T0.AddDays(-30),
            Parties =
            {
                new Party { Id = _alice, CaseId = _caseId, Role = PartyRole.Inviter, DisplayName = "Alice", PhoneE164 = "+15555550101" },
                new Party { Id = _bob, CaseId = _caseId, Role = PartyRole.Invitee, DisplayName = "Bob", PhoneE164 = "+15555550102" },
            }
        });
        db.SaveChanges();

        _worker = new FactWorker(_services.GetRequiredService<IServiceScopeFactory>(),
            new FixedTime(Now), NullLogger<FactWorker>.Instance);
    }

    public void Dispose()
    {
        _services.Dispose();
        _connection.Dispose();
    }

    private Guid Add(string text, int minutes, DeliveryState state = DeliveryState.Delivered, Guid? caseId = null)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Guid.NewGuid();
        db.Messages.Add(new Message
        {
            Id = id, CaseId = caseId ?? _caseId, FromPartyId = _alice, ToPartyId = _bob,
            OriginalText = text, FinalText = text, Authorship = Authorship.User,
            DeliveryState = state, CreatedAt = T0.AddMinutes(minutes),
        });
        db.SaveChanges();
        return id;
    }

    private Message Load(Guid id)
    {
        using var scope = _services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<AppDbContext>().Messages.AsNoTracking().Single(m => m.Id == id);
    }

    private async Task<bool> Ready(DateTimeOffset before)
    {
        using var scope = _services.CreateScope();
        return await FactRecord.IsReadyAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), _caseId, before, default);
    }

    [Fact]
    public async Task ProcessesOldestFirstPerCase()
    {
        var late = Add("third", 30);
        var early = Add("first", 10);
        var mid = Add("second", 20);
        for (var i = 0; i < 3; i++) _invoker.Enqueue("record_facts", Empty);

        var n = await _worker.RunOnceAsync(default);

        Assert.Equal(3, n);
        Assert.Contains("first", _invoker.Calls[0].UserText);
        Assert.Contains("second", _invoker.Calls[1].UserText);
        Assert.Contains("third", _invoker.Calls[2].UserText);
        Assert.All(new[] { early, mid, late }, id => Assert.NotNull(Load(id).FactsExtractedAt));
    }

    [Fact]
    public async Task FailureRetriesThenGivesUp()
    {
        var first = Add("first", 10);
        var second = Add("second", 20);

        // No canned response queued: the fake throws.
        Assert.Equal(0, await _worker.RunOnceAsync(default));
        Assert.Equal(1, Load(first).FactsAttempts);
        Assert.Null(Load(first).FactsExtractedAt);
        await _worker.RunOnceAsync(default);
        Assert.Equal(2, Load(first).FactsAttempts);
        await _worker.RunOnceAsync(default);
        Assert.Equal(3, Load(first).FactsAttempts);
        Assert.NotNull(Load(first).FactsExtractedAt);
        Assert.Null(Load(second).FactsExtractedAt);

        _invoker.Enqueue("record_facts", Empty);
        Assert.Equal(1, await _worker.RunOnceAsync(default));
        Assert.NotNull(Load(second).FactsExtractedAt);
        Assert.Equal(0, Load(second).FactsAttempts);
    }

    [Fact]
    public async Task FailureStopsLaterMessagesUntilRetried()
    {
        var first = Add("first", 10);
        var second = Add("second", 20);

        await _worker.RunOnceAsync(default);

        Assert.Single(_invoker.Calls); // second never attempted
        Assert.Null(Load(second).FactsExtractedAt);
        Assert.Equal(0, Load(second).FactsAttempts);

        _invoker.Enqueue("record_facts", Empty);
        _invoker.Enqueue("record_facts", Empty);
        Assert.Equal(2, await _worker.RunOnceAsync(default));
        Assert.NotNull(Load(first).FactsExtractedAt);
        Assert.NotNull(Load(second).FactsExtractedAt);
    }

    [Fact]
    public async Task NotReadyWhileEarlierMessageUnextracted()
    {
        Add("first", 10);
        Assert.False(await Ready(T0.AddMinutes(20)));
    }

    [Fact]
    public async Task ReadyWhenAllEarlierExtracted()
    {
        Add("first", 10);
        Add("later", 30);
        _invoker.Enqueue("record_facts", Empty);
        _invoker.Enqueue("record_facts", Empty);
        await _worker.RunOnceAsync(default);
        Assert.True(await Ready(T0.AddMinutes(20)));

        // A message at or after the cutoff does not matter.
        Add("newer", 40);
        Assert.True(await Ready(T0.AddMinutes(40)));
    }

    [Fact]
    public async Task UndeliveredAndBlockedIgnoredByReadiness()
    {
        Add("blocked", 10, DeliveryState.Blocked);
        Add("held", 11, DeliveryState.Held);
        Add("undelivered", 12, DeliveryState.Undelivered);
        Assert.True(await Ready(T0.AddMinutes(20)));
    }

    [Fact]
    public async Task TimeoutCancellationCountsAsAttemptAndDoesNotThrow()
    {
        var id = Add("first", 10);
        var invoker = new FakeAnthropicInvoker(new TaskCanceledException("timeout"));
        using var scope = _services.CreateScope();
        // Swap the invoker for this worker only.
        var sc = new ServiceCollection();
        sc.AddSingleton(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        sc.AddScoped(sp => new AppDbContext(sp.GetRequiredService<DbContextOptions<AppDbContext>>()));
        sc.AddSingleton<CourtModerator.Api.Moderation.IAnthropicInvoker>(invoker);
        sc.AddSingleton<TimeProvider>(new FixedTime(Now));
        sc.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        sc.AddLogging();
        sc.AddScoped<FactExtractor>();
        using var sp2 = sc.BuildServiceProvider();
        var worker = new FactWorker(sp2.GetRequiredService<IServiceScopeFactory>(), new FixedTime(Now), NullLogger<FactWorker>.Instance);

        Assert.Equal(0, await worker.RunOnceAsync(CancellationToken.None));
        Assert.Equal(1, Load(id).FactsAttempts);
    }
}
