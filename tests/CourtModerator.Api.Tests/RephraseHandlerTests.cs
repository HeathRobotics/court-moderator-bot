using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Tests.Fakes;
using CourtModerator.Api.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace CourtModerator.Api.Tests;

public sealed class RephraseHandlerTests : IDisposable
{
    private const string TwilioNumber = "+15559990000";
    private const string SenderPhone = "+15551111111";
    private const string RecipientPhone = "+15552222222";
    private const string Original = "You never do anything right";
    private const string Rewrite = "I would like us to share pickup duties more evenly.";

    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly HashChainAuditLog _audit;
    private readonly FakeSmsSender _sms = new();
    private readonly Guid _caseId = Guid.NewGuid();
    private readonly Guid _senderId = Guid.NewGuid();
    private readonly Guid _recipientId = Guid.NewGuid();
    private readonly Guid _messageId = Guid.NewGuid();

    public RephraseHandlerTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();

        _db.Cases.Add(new Case
        {
            Id = _caseId,
            CreatedAt = DateTimeOffset.UtcNow,
            Status = CaseStatus.Active,
            Parties =
            [
                new Party { Id = _senderId, CaseId = _caseId, DisplayName = "A", PhoneE164 = SenderPhone, Role = PartyRole.Inviter },
                new Party { Id = _recipientId, CaseId = _caseId, DisplayName = "B", PhoneE164 = RecipientPhone, Role = PartyRole.Invitee },
            ],
            Number = new CaseNumber { Id = Guid.NewGuid(), CaseId = _caseId, TwilioNumberE164 = TwilioNumber, MessagingServiceSid = "MGtest" },
        });
        _db.Messages.Add(new Message
        {
            Id = _messageId,
            CaseId = _caseId,
            FromPartyId = _senderId,
            ToPartyId = _recipientId,
            OriginalText = Original,
            Authorship = Authorship.User,
            Tier = MessageTier.Heated,
            DeliveryState = DeliveryState.PendingRephrase,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        _db.ModerationDecisions.Add(new ModerationDecision
        {
            Id = Guid.NewGuid(),
            MessageId = _messageId,
            Tier = MessageTier.Heated,
            Relevant = true,
            Rationale = "tone",
            SuggestedRewrite = Rewrite,
            ModelId = "m",
            RawJson = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        _audit = new HashChainAuditLog(_db, new AuditAppendLock());
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private RephraseHandler Handler() => new(_db, _sms, _audit, NullLogger<RephraseHandler>.Instance);

    private async Task<(Party sender, Message pending)> LoadAsync()
    {
        _db.ChangeTracker.Clear();
        var pending = await _db.Messages.SingleAsync(m => m.Id == _messageId);
        var sender = await _db.Parties.SingleAsync(p => p.Id == _senderId);
        return (sender, pending);
    }

    private async Task<Message> ReloadAsync()
    {
        _db.ChangeTracker.Clear();
        return await _db.Messages.SingleAsync(m => m.Id == _messageId);
    }

    private async Task<List<string>> AuditTypesAsync()
    {
        var list = new List<string>();
        await foreach (var e in _audit.ReadAsync(_caseId, CancellationToken.None)) list.Add(e.EventType);
        return list;
    }

    [Fact]
    public async Task AcceptAiVersionDelivers()
    {
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "2", CancellationToken.None);

        var sent = Assert.Single(_sms.Sent);
        Assert.Equal(TwilioNumber, sent.From);
        Assert.Equal(RecipientPhone, sent.To);
        Assert.Equal(Rewrite, sent.Body);
        Assert.DoesNotContain(Original, sent.Body);

        var m = await ReloadAsync();
        Assert.Equal(Authorship.Ai, m.Authorship);
        Assert.Equal(DeliveryState.Delivered, m.DeliveryState);
        Assert.Equal(Rewrite, m.FinalText);
        Assert.NotNull(m.DeliveredAt);
        Assert.NotNull(m.RephraseResolvedAt);
        Assert.Contains("message.delivered.ai", await AuditTypesAsync());
    }

    [Fact]
    public async Task AcceptAiVersionSnapshotHoldsBothTextsAndOriginalTier()
    {
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "2", CancellationToken.None);

        var entries = new List<AuditEntry>();
        await foreach (var e in _audit.ReadAsync(_caseId, CancellationToken.None)) entries.Add(e);
        var p = SnapshotAssert.Snapshot(Assert.Single(entries, e => e.EventType == "message.delivered.ai"));
        Assert.Equal(Original, p.Str("originalText"));
        Assert.Equal(Rewrite, p.Str("finalText"));
        Assert.Equal("Ai", p.Str("authorship"));
        Assert.Equal("Heated", p.Str("originalTier"));
        Assert.Equal("Delivered", p.Str("deliveryState"));
        Assert.NotNull(p.Str("deliveredAt"));
    }

    [Fact]
    public async Task AcceptAiVersionIsIdempotent()
    {
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "2", CancellationToken.None);
        (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "2", CancellationToken.None);

        Assert.Single(_sms.Sent);
        Assert.Single((await AuditTypesAsync()).Where(t => t == "message.delivered.ai"));
    }

    [Fact]
    public async Task AcceptAiVersionSendFailureHolds()
    {
        _sms.ThrowOnSend = new InvalidOperationException("boom");
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "2", CancellationToken.None);

        var m = await ReloadAsync();
        Assert.Equal(DeliveryState.Held, m.DeliveryState);
        Assert.Null(m.DeliveredAt);
        Assert.Contains("message.send_failed", await AuditTypesAsync());
    }

    [Fact]
    public async Task WriteOwnResolvesPending()
    {
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, " 1 ", CancellationToken.None);

        var sent = Assert.Single(_sms.Sent);
        Assert.Equal(SenderPhone, sent.To);
        Assert.Equal(SmsCopy.WriteYourOwn, sent.Body);
        var m = await ReloadAsync();
        Assert.NotNull(m.RephraseResolvedAt);
        Assert.Equal(DeliveryState.PendingRephrase, m.DeliveryState);
    }

    [Fact]
    public async Task UnknownReplyReprompts()
    {
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "xyz", CancellationToken.None);

        var sent = Assert.Single(_sms.Sent);
        Assert.Equal(SenderPhone, sent.To);
        Assert.Equal(SmsCopy.RephraseOptions, sent.Body);
        var m = await ReloadAsync();
        Assert.Equal(DeliveryState.PendingRephrase, m.DeliveryState);
        Assert.Null(m.RephraseResolvedAt);
    }
}
