using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Moderation;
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
            ShortId = "1004",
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

    private RephraseHandler Handler(IModerator? moderator = null) =>
        new(_db, _sms, _audit, moderator ?? new FakeModerator(), NullLogger<RephraseHandler>.Instance);

    private async Task<List<AuditEntry>> AuditAsync()
    {
        var list = new List<AuditEntry>();
        await foreach (var e in _audit.ReadAsync(_caseId, CancellationToken.None)) list.Add(e);
        return list;
    }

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
        Assert.Equal($"A: {Rewrite}", sent.Body);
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
        Assert.Equal(SmsCopy.HeatedOptions, sent.Body);
        var m = await ReloadAsync();
        Assert.Equal(DeliveryState.PendingRephrase, m.DeliveryState);
        Assert.Null(m.RephraseResolvedAt);
    }

    // -------------------------------------------------------------------------
    // I5: the AI rewrite is moderated before it is delivered
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RewriteIsModeratedBeforeDelivery()
    {
        ModerationRequest? seen = null;
        var moderator = new FakeModerator(r =>
        {
            seen = r;
            return new ModerationResult(MessageTier.Clean, true, "ok", null);
        });
        var (sender, pending) = await LoadAsync();

        await Handler(moderator).HandleAsync(sender, pending, "2", CancellationToken.None);

        Assert.NotNull(seen);
        Assert.Equal(Rewrite, seen!.Text);
        Assert.Equal(RecipientPhone, Assert.Single(_sms.Sent).To);
        Assert.Equal(_sms.LastRelaySid, (await ReloadAsync()).RelayMessageSid);
    }

    [Fact]
    public async Task CleanOffTopicRewriteIsDelivered()
    {
        var moderator = new FakeModerator(_ => new ModerationResult(MessageTier.Clean, false, "polite, off topic", null));
        var (sender, pending) = await LoadAsync();

        await Handler(moderator).HandleAsync(sender, pending, "2", CancellationToken.None);

        Assert.Equal(RecipientPhone, Assert.Single(_sms.Sent).To);
    }

    public static TheoryData<MessageTier, bool> FailingRulings => new()
    {
        { MessageTier.Heated, true },
        { MessageTier.Abusive, true },
        { MessageTier.Crisis, true },
        { MessageTier.Heated, false },
    };

    [Theory]
    [MemberData(nameof(FailingRulings))]
    public async Task RewriteFailingModerationIsHeldNotSent(MessageTier tier, bool relevant)
    {
        var moderator = new FakeModerator(_ => new ModerationResult(tier, relevant, "rewrite judged", null));
        var (sender, pending) = await LoadAsync();

        await Handler(moderator).HandleAsync(sender, pending, "2", CancellationToken.None);

        var sent = Assert.Single(_sms.Sent);
        Assert.Equal(SenderPhone, sent.To);
        Assert.Equal(SmsCopy.RewriteNotSent, sent.Body);

        var m = await ReloadAsync();
        Assert.Equal(DeliveryState.Held, m.DeliveryState);
        Assert.Null(m.DeliveredAt);
        Assert.NotNull(m.RephraseResolvedAt);

        var entries = await AuditAsync();
        Assert.DoesNotContain(entries, e => e.EventType == "message.delivered.ai");
        var p = SnapshotAssert.Snapshot(Assert.Single(entries, e => e.EventType == "message.held"));
        Assert.Equal("rewrite_failed_moderation", p.Str("reason"));
        Assert.Equal(Original, p.Str("originalText"));
        Assert.Equal(Rewrite, p.Str("suggestedRewrite"));
        Assert.Equal(tier.ToString(), p.Str("rewriteTier"));
    }

    [Fact]
    public async Task RewriteModeratorExceptionFailsClosed()
    {
        var moderator = new FakeModerator(_ => throw new InvalidOperationException("API down"));
        var (sender, pending) = await LoadAsync();

        await Handler(moderator).HandleAsync(sender, pending, "2", CancellationToken.None);

        var sent = Assert.Single(_sms.Sent);
        Assert.Equal(SenderPhone, sent.To);
        Assert.Equal(SmsCopy.RewriteNotSent, sent.Body);
        Assert.Equal(DeliveryState.Held, (await ReloadAsync()).DeliveryState);

        var p = SnapshotAssert.Snapshot(Assert.Single(await AuditAsync(), e => e.EventType == "message.held"));
        Assert.Equal("rewrite_moderator_exception", p.Str("reason"));
        Assert.Equal("InvalidOperationException", p.Str("exceptionType"));
    }

    [Fact]
    public void RewriteNotSentCopy()
        => Assert.Equal("The suggested version could not be sent. Please write your own message.", SmsCopy.RewriteNotSent);

    // -------------------------------------------------------------------------
    // I9: a Heated sender may send the original as written ("3")
    // -------------------------------------------------------------------------

    private async Task MakeBlockedAbusiveAsync()
    {
        _db.ChangeTracker.Clear();
        var m = await _db.Messages.SingleAsync(x => x.Id == _messageId);
        m.Tier = MessageTier.Abusive;
        m.DeliveryState = DeliveryState.Blocked;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task RemoveRewriteAsync()
    {
        _db.ChangeTracker.Clear();
        var d = await _db.ModerationDecisions.SingleAsync(x => x.MessageId == _messageId);
        d.SuggestedRewrite = null;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task AssertRelayedTextAsync(string eventType, string expectedBody, string expectedFinalText)
    {
        Assert.Equal(expectedBody, Assert.Single(_sms.Sent).Body);
        Assert.Equal(expectedFinalText, (await ReloadAsync()).FinalText);
        var entry = (await AuditAsync()).Single(e => e.EventType == eventType);
        Assert.Equal(expectedBody, SnapshotAssert.Snapshot(entry).Str("relayedText"));
    }

    [Fact]
    public async Task SendAsWrittenIsPrefixed()
    {
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "3", CancellationToken.None);
        await AssertRelayedTextAsync("message.delivered.heated", $"A: {Original}", Original);
    }

    [Fact]
    public async Task AiVersionIsPrefixed()
    {
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "2", CancellationToken.None);
        await AssertRelayedTextAsync("message.delivered.ai", $"A: {Rewrite}", Rewrite);
    }

    [Fact]
    public async Task SendAsWrittenDeliversHeatedOriginal()
    {
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "3", CancellationToken.None);

        var sent = Assert.Single(_sms.Sent);
        Assert.Equal(TwilioNumber, sent.From);
        Assert.Equal(RecipientPhone, sent.To);
        Assert.Equal($"A: {Original}", sent.Body);

        var m = await ReloadAsync();
        Assert.Equal(DeliveryState.Delivered, m.DeliveryState);
        Assert.Equal(Authorship.User, m.Authorship);
        Assert.Equal(Original, m.FinalText);
        Assert.NotNull(m.DeliveredAt);
        Assert.NotNull(m.RephraseResolvedAt);
        Assert.Equal(_sms.LastRelaySid, m.RelayMessageSid);

        var p = SnapshotAssert.Snapshot(Assert.Single(await AuditAsync(), e => e.EventType == "message.delivered.heated"));
        Assert.Equal(Original, p.Str("originalText"));
        Assert.Equal(Original, p.Str("finalText"));
        Assert.Equal("User", p.Str("authorship"));
        Assert.Equal("Heated", p.Str("tier"));
        Assert.Equal("Delivered", p.Str("deliveryState"));
    }

    [Fact]
    public async Task SendAsWrittenIsIdempotent()
    {
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "3", CancellationToken.None);
        (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "3", CancellationToken.None);

        Assert.Single(_sms.Sent);
        Assert.Single(await AuditAsync(), e => e.EventType == "message.delivered.heated");
    }

    [Fact]
    public async Task SendAsWrittenRelayFailureTellsSender()
    {
        _sms.ThrowOnRelay = new Twilio.Exceptions.ApiException(30006, 400, "Landline", "", null, null);
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "3", CancellationToken.None);

        Assert.Equal(DeliveryState.Held, (await ReloadAsync()).DeliveryState);
        var receipt = Assert.Single(_sms.Sent);
        Assert.Equal(SenderPhone, receipt.To);
        Assert.Equal(SmsCopy.NotDelivered("B", 30006), receipt.Body);
    }

    [Fact]
    public async Task AiVersionRelayFailureTellsSender()
    {
        _sms.ThrowOnRelay = new InvalidOperationException("boom");
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "2", CancellationToken.None);

        Assert.Equal(DeliveryState.Held, (await ReloadAsync()).DeliveryState);
        var receipt = Assert.Single(_sms.Sent);
        Assert.Equal(SenderPhone, receipt.To);
        Assert.Equal(SmsCopy.NotDeliveredTemporary("B"), receipt.Body);
    }

    [Fact]
    public async Task SendAsWrittenSendFailureHolds()
    {
        _sms.ThrowOnSend = new InvalidOperationException("boom");
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "3", CancellationToken.None);

        var m = await ReloadAsync();
        Assert.Equal(DeliveryState.Held, m.DeliveryState);
        Assert.Null(m.DeliveredAt);
        var entries = await AuditAsync();
        Assert.DoesNotContain(entries, e => e.EventType == "message.delivered.heated");
        var p = SnapshotAssert.Snapshot(Assert.Single(entries, e => e.EventType == "message.send_failed"));
        Assert.Equal(Original, p.Str("originalText"));
        Assert.Equal("InvalidOperationException", p.Str("exceptionType"));
    }

    [Fact]
    public async Task SendAsWrittenIsNotAllowedForBlockedMessages()
    {
        await MakeBlockedAbusiveAsync();
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "3", CancellationToken.None);

        var sent = Assert.Single(_sms.Sent);
        Assert.Equal(SenderPhone, sent.To);
        Assert.Equal(SmsCopy.RephraseOptions, sent.Body);
        var m = await ReloadAsync();
        Assert.Equal(DeliveryState.Blocked, m.DeliveryState);
        Assert.Null(m.RephraseResolvedAt);
        Assert.Null(m.DeliveredAt);
        Assert.Empty(await AuditAsync());
    }

    [Fact]
    public async Task HeatedWithoutRewriteRepromptsOnTwoAndAcceptsThree()
    {
        await RemoveRewriteAsync();
        var (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "2", CancellationToken.None);

        var reprompt = Assert.Single(_sms.Sent);
        Assert.Equal(SenderPhone, reprompt.To);
        Assert.Equal(SmsCopy.HeatedOptionsNoRewrite, reprompt.Body);

        (sender, pending) = await LoadAsync();
        await Handler().HandleAsync(sender, pending, "3", CancellationToken.None);
        Assert.Equal(RecipientPhone, _sms.Sent[1].To);
        Assert.Equal(DeliveryState.Delivered, (await ReloadAsync()).DeliveryState);
    }
}
