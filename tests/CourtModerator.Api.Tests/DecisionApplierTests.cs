using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Tests.Fakes;
using CourtModerator.Api.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Tests;

public sealed class DecisionApplierTests : IDisposable
{
    // -------------------------------------------------------------------------
    // Shared seeded identifiers
    // -------------------------------------------------------------------------
    private static readonly Guid CaseId = Guid.NewGuid();
    private static readonly Guid PartyAId = Guid.NewGuid(); // sender
    private static readonly Guid PartyBId = Guid.NewGuid(); // recipient
    private static readonly Guid CaseNumberId = Guid.NewGuid();
    private static readonly Guid MessageId = Guid.NewGuid();

    private const string TwilioNumber = "+15559990000";
    private const string PartyAPhone = "+15551111111";
    private const string PartyBPhone = "+15552222222";
    private const string OriginalText = "Hello, can we discuss pick-up time?";

    // -------------------------------------------------------------------------
    // Per-test infrastructure
    // -------------------------------------------------------------------------
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly HashChainAuditLog _auditLog;
    private readonly FakeSmsSender _smsSender;

    public DecisionApplierTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        _db = new AppDbContext(options);
        _db.Database.EnsureCreated();

        SeedDb();

        _auditLog = new HashChainAuditLog(_db);
        _smsSender = new FakeSmsSender();
    }

    // -------------------------------------------------------------------------
    // Seed helpers
    // -------------------------------------------------------------------------
    private void SeedDb()
    {
        var @case = new Case
        {
            Id = CaseId,
            CreatedAt = DateTimeOffset.UtcNow,
            Status = CaseStatus.Active,
            Parties = new List<Party>
            {
                new Party
                {
                    Id = PartyAId,
                    CaseId = CaseId,
                    DisplayName = "Alice",
                    PhoneE164 = PartyAPhone,
                    Role = PartyRole.Inviter
                },
                new Party
                {
                    Id = PartyBId,
                    CaseId = CaseId,
                    DisplayName = "Bob",
                    PhoneE164 = PartyBPhone,
                    Role = PartyRole.Invitee
                }
            },
            Number = new CaseNumber
            {
                Id = CaseNumberId,
                CaseId = CaseId,
                TwilioNumberE164 = TwilioNumber,
                MessagingServiceSid = "MGtest"
            }
        };

        _db.Cases.Add(@case);

        _db.Messages.Add(new Message
        {
            Id = MessageId,
            CaseId = CaseId,
            FromPartyId = PartyAId,
            ToPartyId = PartyBId,
            OriginalText = OriginalText,
            Authorship = Authorship.User,
            DeliveryState = DeliveryState.Held, // placeholder until worker processes it
            CreatedAt = DateTimeOffset.UtcNow
        });

        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private DecisionApplier BuildApplier(IModerator moderator)
        => new DecisionApplier(_db, moderator, _smsSender, _auditLog);

    private async Task<Message> ReloadMessageAsync()
    {
        _db.ChangeTracker.Clear();
        return await _db.Messages.SingleAsync(m => m.Id == MessageId);
    }

    private async Task<List<string>> AuditEventTypesAsync()
    {
        var entries = new List<string>();
        await foreach (var e in _auditLog.ReadAsync(CaseId, CancellationToken.None))
            entries.Add(e.EventType);
        return entries;
    }

    // -------------------------------------------------------------------------
    // Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task CleanDelivers()
    {
        // Arrange: moderator returns Clean
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Clean, true, "Fine message", null));
        var applier = BuildApplier(moderator);

        // Act
        await applier.ApplyAsync(MessageId, CancellationToken.None);

        // Assert: single SMS sent to recipient (party B)
        Assert.Single(_smsSender.Sent);
        var sms = _smsSender.Sent[0];
        Assert.Equal(TwilioNumber, sms.From);
        Assert.Equal(PartyBPhone, sms.To);
        Assert.Equal(OriginalText, sms.Body);

        // Message state
        var msg = await ReloadMessageAsync();
        Assert.Equal(DeliveryState.Delivered, msg.DeliveryState);
        Assert.Equal(OriginalText, msg.FinalText);
        Assert.Equal(Authorship.User, msg.Authorship);
        Assert.NotNull(msg.DeliveredAt);

        // Audit
        var events = await AuditEventTypesAsync();
        Assert.Contains("message.delivered", events);
    }

    [Fact]
    public async Task AbusiveBlocksAndNotifiesSenderOnly()
    {
        // Arrange: moderator returns Abusive
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Abusive, true, "Abusive content", "Please rephrase politely."));
        var applier = BuildApplier(moderator);

        // Act
        await applier.ApplyAsync(MessageId, CancellationToken.None);

        // Assert: exactly ONE SMS, sent to the sender (party A) — recipient (party B) must NOT receive anything
        Assert.Single(_smsSender.Sent);
        var sms = _smsSender.Sent[0];
        Assert.Equal(PartyAPhone, sms.To);
        Assert.NotEqual(PartyBPhone, sms.To);

        // Message state
        var msg = await ReloadMessageAsync();
        Assert.Equal(DeliveryState.Blocked, msg.DeliveryState);
        Assert.Null(msg.DeliveredAt);

        // Audit
        var events = await AuditEventTypesAsync();
        Assert.Contains("message.blocked", events);
        Assert.DoesNotContain("message.delivered", events);
    }

    [Fact]
    public async Task CrisisSurfacesResources()
    {
        // Arrange: moderator returns Crisis
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Crisis, true, "Crisis indicators", null));
        var applier = BuildApplier(moderator);

        // Act
        await applier.ApplyAsync(MessageId, CancellationToken.None);

        // Assert: exactly ONE SMS to sender with the crisis resources text
        Assert.Single(_smsSender.Sent);
        var sms = _smsSender.Sent[0];
        Assert.Equal(PartyAPhone, sms.To);
        Assert.NotEqual(PartyBPhone, sms.To);
        Assert.Equal(SmsCopy.CrisisResources, sms.Body);

        // Message state
        var msg = await ReloadMessageAsync();
        Assert.Equal(DeliveryState.Blocked, msg.DeliveryState);

        // Audit
        var events = await AuditEventTypesAsync();
        Assert.Contains("message.crisis", events);
    }

    [Fact]
    public async Task ModeratorFailureHolds()
    {
        // Arrange: moderator throws
        var moderator = new FakeModerator(_ => throw new InvalidOperationException("Moderator unavailable"));
        var applier = BuildApplier(moderator);

        // Act — must NOT throw
        await applier.ApplyAsync(MessageId, CancellationToken.None);

        // Assert: NO SMS to either party
        Assert.Empty(_smsSender.Sent);

        // Message state
        var msg = await ReloadMessageAsync();
        Assert.Equal(DeliveryState.Held, msg.DeliveryState);
        Assert.Null(msg.DeliveredAt);

        // Audit
        var events = await AuditEventTypesAsync();
        Assert.Contains("message.held", events);
    }

    [Fact]
    public async Task HeatedOffersRephrase()
    {
        // Arrange: moderator returns Heated with a suggested rewrite
        const string suggested = "Could we please reschedule the pick-up?";
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Heated, true, "Slightly heated tone", suggested));
        var applier = BuildApplier(moderator);

        // Act
        await applier.ApplyAsync(MessageId, CancellationToken.None);

        // Assert: ONE SMS to the sender with the rephrase offer; recipient gets NOTHING
        Assert.Single(_smsSender.Sent);
        var sms = _smsSender.Sent[0];
        Assert.Equal(PartyAPhone, sms.To);
        Assert.NotEqual(PartyBPhone, sms.To);

        // Body should include the suggested rewrite (delegated to SmsCopy.RephraseOffer)
        Assert.Equal(SmsCopy.RephraseOffer(suggested), sms.Body);

        // Message state
        var msg = await ReloadMessageAsync();
        Assert.Equal(DeliveryState.PendingRephrase, msg.DeliveryState);
        Assert.Null(msg.DeliveredAt);
    }

    // -------------------------------------------------------------------------
    // IDisposable
    // -------------------------------------------------------------------------
    public void Dispose()
    {
        _db.Dispose();
        _connection.Close();
        _connection.Dispose();
    }
}
