using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Tests;

public sealed class CaseFactModelTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;

    public CaseFactModelTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task CaseFactRoundTrips()
    {
        var fact = new CaseFact
        {
            Id = Guid.NewGuid(),
            CaseId = Guid.NewGuid(),
            Topic = "child_support",
            SubjectPartyId = Guid.NewGuid(),
            Kind = "agreement",
            From = new DateOnly(2026, 12, 10),
            To = new DateOnly(2026, 12, 12),
            Recurrence = "weekly:Tue,Thu",
            TimeRange = "16:30-22:00",
            Details = "sent the payment",
            Amount = 600.25m,
            Currency = "USD",
            State = "superseded",
            SupersededByFactId = Guid.NewGuid(),
            SourceMessageId = Guid.NewGuid(),
            SourceSentAt = new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero),
            ModelId = "claude-opus-4-8",
            ExtractedAt = new DateTimeOffset(2026, 12, 11, 1, 2, 3, TimeSpan.Zero),
        };
        _db.CaseFacts.Add(fact);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var loaded = await _db.CaseFacts.SingleAsync(f => f.Id == fact.Id);
        Assert.Equal(fact.CaseId, loaded.CaseId);
        Assert.Equal(fact.Topic, loaded.Topic);
        Assert.Equal(fact.SubjectPartyId, loaded.SubjectPartyId);
        Assert.Equal(fact.Kind, loaded.Kind);
        Assert.Equal(fact.From, loaded.From);
        Assert.Equal(fact.To, loaded.To);
        Assert.Equal(fact.Recurrence, loaded.Recurrence);
        Assert.Equal(fact.TimeRange, loaded.TimeRange);
        Assert.Equal(fact.Details, loaded.Details);
        Assert.Equal(fact.Amount, loaded.Amount);
        Assert.Equal(fact.Currency, loaded.Currency);
        Assert.Equal(fact.State, loaded.State);
        Assert.Equal(fact.SupersededByFactId, loaded.SupersededByFactId);
        Assert.Equal(fact.SourceMessageId, loaded.SourceMessageId);
        Assert.Equal(fact.SourceSentAt, loaded.SourceSentAt);
        Assert.Equal(fact.ModelId, loaded.ModelId);
        Assert.Equal(fact.ExtractedAt, loaded.ExtractedAt);
    }

    [Fact]
    public void NewCaseDefaultsToEasternTime()
    {
        Assert.Equal("America/New_York", new Case().TimeZone);
    }

    [Fact]
    public async Task AutoAnsweredStateRoundTrips()
    {
        var caseId = Guid.NewGuid();
        var p1 = Guid.NewGuid();
        var factIds = $"[\"{Guid.NewGuid()}\"]";
        _db.Cases.Add(new Case
        {
            Id = caseId, ShortId = "2002", Status = CaseStatus.Active,
            Parties = { new Party { Id = p1, CaseId = caseId, Role = PartyRole.Inviter, DisplayName = "A", PhoneE164 = "+15555550101" } }
        });
        var msgId = Guid.NewGuid();
        _db.Messages.Add(new Message
        {
            Id = msgId, CaseId = caseId, FromPartyId = p1, OriginalText = "q",
            DeliveryState = DeliveryState.AutoAnswered, AutoAnswerText = "ans", AutoAnswerFactIds = factIds,
            FactsExtractedAt = new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero), FactsAttempts = 2,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var m = await _db.Messages.SingleAsync(x => x.Id == msgId);
        Assert.Equal(DeliveryState.AutoAnswered, m.DeliveryState);
        Assert.Equal("ans", m.AutoAnswerText);
        Assert.Equal(factIds, m.AutoAnswerFactIds);
        Assert.Equal(2, m.FactsAttempts);
        Assert.NotNull(m.FactsExtractedAt);
        Assert.Equal("America/New_York", (await _db.Cases.SingleAsync()).TimeZone);
    }

    [Fact]
    public async Task FakeInvokerReturnsQueuedJsonPerTool()
    {
        var fake = new FakeAnthropicInvoker("{}");
        fake.Enqueue("extract_facts", "{\"a\":1}");
        fake.Enqueue("extract_facts", "{\"a\":2}");
        fake.Enqueue("answer_question", "{\"b\":1}");

        Assert.Equal("{\"a\":1}", await fake.InvokeToolAsync("m1", "extract_facts", "d", "{}", "sys", "u1", default));
        Assert.Equal("{\"b\":1}", await fake.InvokeToolAsync("m2", "answer_question", "d", "{}", "sys2", "u2", default));
        Assert.Equal("{\"a\":2}", await fake.InvokeToolAsync("m1", "extract_facts", "d", "{}", "sys", "u3", default));

        Assert.Equal(3, fake.Calls.Count);
        Assert.Equal(new FakeAnthropicInvoker.Call("m2", "answer_question", "sys2", "u2"), fake.Calls[1]);
    }
}
