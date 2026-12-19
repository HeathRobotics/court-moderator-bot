using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Inbound;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Tests.Fakes;
using CourtModerator.Api.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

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

        _auditLog = new HashChainAuditLog(_db, new AuditAppendLock());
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
            ShortId = "1002",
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
            DeliveryState = DeliveryState.Received, // as persisted by the webhook
            CreatedAt = DateTimeOffset.UtcNow
        });

        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private DecisionApplier BuildApplier(IModerator moderator)
        => new DecisionApplier(_db, moderator, _smsSender, _auditLog, NullLogger<DecisionApplier>.Instance,
            new RephraseHandler(_db, _smsSender, _auditLog, moderator, NullLogger<RephraseHandler>.Instance));

    private async Task<Message> ReloadMessageAsync()
    {
        _db.ChangeTracker.Clear();
        return await _db.Messages.SingleAsync(m => m.Id == MessageId);
    }

    private async Task<List<string>> AuditEventTypesAsync()
        => (await AuditEntriesAsync()).Select(e => e.EventType).ToList();

    private async Task<List<AuditEntry>> AuditEntriesAsync()
    {
        var entries = new List<AuditEntry>();
        await foreach (var e in _auditLog.ReadAsync(CaseId, CancellationToken.None))
            entries.Add(e);
        return entries;
    }

    private async Task SetStateAsync(DeliveryState state)
    {
        _db.ChangeTracker.Clear();
        var m = await _db.Messages.SingleAsync(x => x.Id == MessageId);
        m.DeliveryState = state;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    // -------------------------------------------------------------------------
    // Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RequestCarriesSendTimeAndZone()
    {
        _db.ChangeTracker.Clear();
        var c = await _db.Cases.SingleAsync(x => x.Id == CaseId);
        c.TimeZone = "America/Chicago";
        var m = await _db.Messages.SingleAsync(x => x.Id == MessageId);
        m.CreatedAt = new DateTimeOffset(2026, 12, 17, 15, 12, 0, TimeSpan.Zero); // 09:12 CST
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        ModerationRequest? seen = null;
        var moderator = new FakeModerator(r =>
        {
            seen = r;
            return new ModerationResult(MessageTier.Clean, true, "ok", null);
        });
        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        Assert.NotNull(seen);
        Assert.Equal("America/Chicago", seen!.TimeZone);
        Assert.Equal("Thu 2026-12-17 09:12", seen.SentAtLocal);
    }

    [Fact]
    public async Task CleanRelayIsPrefixedWithSenderName()
    {
        var moderator = new FakeModerator(_ => new ModerationResult(MessageTier.Clean, true, "ok", null));
        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        var body = Assert.Single(_smsSender.Sent).Body;
        Assert.Equal($"Alice: {OriginalText}", body);
        Assert.Equal(OriginalText, (await ReloadMessageAsync()).FinalText);

        AuditEntry? delivered = null;
        await foreach (var e in _auditLog.ReadAsync(CaseId, CancellationToken.None))
            if (e.EventType == "message.delivered") delivered = e;
        Assert.NotNull(delivered);
        Assert.Equal(body, SnapshotAssert.Snapshot(delivered!).Str("relayedText"));
    }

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
        Assert.Equal($"Alice: {OriginalText}", sms.Body);

        // Message state
        var msg = await ReloadMessageAsync();
        Assert.Equal(DeliveryState.Delivered, msg.DeliveryState);
        Assert.Equal(OriginalText, msg.FinalText);
        Assert.Equal(Authorship.User, msg.Authorship);
        Assert.NotNull(msg.DeliveredAt);
        Assert.Equal(_smsSender.LastRelaySid, msg.RelayMessageSid);
        Assert.Equal(PartyBPhone, Assert.Single(_smsSender.RelayedTo));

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
        Assert.Empty(_smsSender.RelayedTo); // notices are not delivery-tracked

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
        Assert.Contains("988", sms.Body);
        Assert.Contains("88788", sms.Body);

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
        var moderator = new FakeModerator(_ => throw new InvalidOperationException("Moderator unavailable"));
        var applier = BuildApplier(moderator);

        // Act — must NOT throw
        await applier.ApplyAsync(MessageId, CancellationToken.None);

        // Assert: nothing reaches the recipient; the sender is told it was not delivered
        var receipt = Assert.Single(_smsSender.Sent);
        Assert.Equal(PartyAPhone, receipt.To);
        Assert.Equal(SmsCopy.NotDeliveredTemporary("Bob"), receipt.Body);

        // Message state
        var msg = await ReloadMessageAsync();
        Assert.Equal(DeliveryState.Held, msg.DeliveryState);
        Assert.Null(msg.DeliveredAt);

        // Audit
        var events = await AuditEventTypesAsync();
        Assert.Contains("message.held", events);

        var held = await AuditEntriesAsync();
        var payload = Assert.Single(held, e => e.EventType == "message.held").PayloadJson;
        Assert.Contains("InvalidOperationException", payload);
        Assert.Contains("moderator_exception", payload);
    }

    [Fact]
    public async Task ModeratorCancellationPropagates()
    {
        // A shutdown: the worker's token is cancelled and the moderator call observes it.
        using var cts = new CancellationTokenSource();
        var moderator = new FakeModerator(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var applier = BuildApplier(moderator);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => applier.ApplyAsync(MessageId, cts.Token));

        var events = await AuditEventTypesAsync();
        Assert.DoesNotContain("message.held", events);
    }

    [Fact]
    public async Task BlockedAuditedEvenWhenSenderNotifyFails()
    {
        _smsSender.ThrowOnSend = new InvalidOperationException("Twilio down");
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Abusive, true, "Abusive content", null));
        var applier = BuildApplier(moderator);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => applier.ApplyAsync(MessageId, CancellationToken.None));

        var msg = await ReloadMessageAsync();
        Assert.Equal(DeliveryState.Blocked, msg.DeliveryState);
        Assert.Contains("message.blocked", await AuditEventTypesAsync());
    }

    [Fact]
    public async Task CleanSendFailureHolds()
    {
        _smsSender.ThrowOnSend = new InvalidOperationException("Twilio down");
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Clean, true, "Fine message", null));
        var applier = BuildApplier(moderator);

        await applier.ApplyAsync(MessageId, CancellationToken.None); // must not throw

        var msg = await ReloadMessageAsync();
        Assert.Equal(DeliveryState.Held, msg.DeliveryState);
        Assert.Null(msg.DeliveredAt);

        var entries = await AuditEntriesAsync();
        var failed = Assert.Single(entries, e => e.EventType == "message.send_failed");
        Assert.Contains("InvalidOperationException", failed.PayloadJson);
        Assert.DoesNotContain(entries, e => e.EventType == "message.delivered");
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

    [Theory]
    [InlineData(DeliveryState.Delivered)]
    [InlineData(DeliveryState.Blocked)]
    [InlineData(DeliveryState.Held)]
    [InlineData(DeliveryState.PendingRephrase)]
    public async Task OnlyReceivedMessagesAreModerated(DeliveryState state)
    {
        await SetStateAsync(state);
        var calls = 0;
        var moderator = new FakeModerator(_ =>
        {
            calls++;
            return new ModerationResult(MessageTier.Clean, true, "Fine message", null);
        });

        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.Empty(_smsSender.Sent);
        Assert.Empty(await AuditEntriesAsync());
        Assert.Equal(state, (await ReloadMessageAsync()).DeliveryState);
    }

    [Fact]
    public async Task ReplayedJobDoesNotDeliverTwice()
    {
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Clean, true, "Fine message", null));

        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);
        _db.ChangeTracker.Clear();
        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        Assert.Single(_smsSender.Sent);
        Assert.Single(await AuditEntriesAsync(), e => e.EventType == "message.delivered");
    }

    // -------------------------------------------------------------------------
    // C1: floor events carry full evidence snapshots
    // -------------------------------------------------------------------------

    private async Task<AuditEntry> SingleEventAsync(string type)
        => Assert.Single(await AuditEntriesAsync(), e => e.EventType == type);

    [Fact]
    public async Task BlockedSnapshotHoldsTheEvidence()
    {
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Abusive, true, "Personal attack", "Please rephrase politely."));
        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        var p = SnapshotAssert.Snapshot(await SingleEventAsync("message.blocked"));
        Assert.Equal(OriginalText, p.Str("originalText"));
        Assert.Equal(MessageId.ToString(), p.Str("messageId"));
        Assert.Equal(CaseId.ToString(), p.Str("caseId"));
        Assert.Equal(PartyAId.ToString(), p.Str("fromPartyId"));
        Assert.Equal(PartyBId.ToString(), p.Str("toPartyId"));
        Assert.Equal("Abusive", p.Str("tier"));
        Assert.Equal("Personal attack", p.Str("rationale"));
        Assert.Equal("Please rephrase politely.", p.Str("suggestedRewrite"));
        Assert.Equal("User", p.Str("authorship"));
        Assert.Equal("Blocked", p.Str("deliveryState"));
        Assert.False(string.IsNullOrEmpty(p.Str("modelId")));
        Assert.Null(p.Str("finalText"));
        Assert.Null(p.Str("deliveredAt"));
    }

    [Fact]
    public async Task CrisisSnapshotHoldsOriginalText()
    {
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Crisis, true, "Threat of harm", null));
        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        var p = SnapshotAssert.Snapshot(await SingleEventAsync("message.crisis"));
        Assert.Equal(OriginalText, p.Str("originalText"));
        Assert.Equal("Crisis", p.Str("tier"));
        Assert.Equal("Threat of harm", p.Str("rationale"));
        Assert.Equal("Blocked", p.Str("deliveryState"));
    }

    [Fact]
    public async Task DeliveredSnapshotHoldsFinalTextAndTimestamp()
    {
        var moderator = new FakeModerator(_ => new ModerationResult(MessageTier.Clean, true, "Fine", null));
        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        var p = SnapshotAssert.Snapshot(await SingleEventAsync("message.delivered"));
        Assert.Equal(OriginalText, p.Str("finalText"));
        Assert.Equal("Delivered", p.Str("deliveryState"));
        Assert.NotNull(p.Str("deliveredAt"));
        Assert.True(p.GetProperty("relevant").GetBoolean());
    }

    [Fact]
    public async Task HeldSnapshotHoldsOriginalTextAndReason()
    {
        var moderator = new FakeModerator(_ => throw new InvalidOperationException("down"));
        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        var p = SnapshotAssert.Snapshot(await SingleEventAsync("message.held"));
        Assert.Equal(OriginalText, p.Str("originalText"));
        Assert.Equal("Held", p.Str("deliveryState"));
        Assert.Equal("moderator_exception", p.Str("reason"));
        Assert.Null(p.Str("tier"));
    }

    [Fact]
    public async Task RelayRejectedByTwilioTellsSenderWhy()
    {
        _smsSender.ThrowOnRelay = new Twilio.Exceptions.ApiException(21610, 400, "Attempt to send to unsubscribed recipient", "", null, null);
        var moderator = new FakeModerator(_ => new ModerationResult(MessageTier.Clean, true, "Fine", null));

        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        Assert.Equal(DeliveryState.Held, (await ReloadMessageAsync()).DeliveryState);
        var receipt = Assert.Single(_smsSender.Sent);
        Assert.Equal(PartyAPhone, receipt.To);
        Assert.Equal(SmsCopy.NotDelivered("Bob", 21610), receipt.Body);
        var p = SnapshotAssert.Snapshot(await SingleEventAsync("message.send_failed"));
        Assert.Equal("21610", p.Str("errorCode"));
        Assert.Equal(receipt.Body, p.Str("senderReceipt"));
    }

    [Fact]
    public async Task RelayTimeoutHoldsAndTellsSender()
    {
        // HttpClient reports a timeout as TaskCanceledException; with no shutdown it is a send failure.
        _smsSender.ThrowOnRelay = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
        var moderator = new FakeModerator(_ => new ModerationResult(MessageTier.Clean, true, "Fine", null));

        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        Assert.Equal(DeliveryState.Held, (await ReloadMessageAsync()).DeliveryState);
        var receipt = Assert.Single(_smsSender.Sent);
        Assert.Equal(SmsCopy.NotDeliveredTemporary("Bob"), receipt.Body);
        await SingleEventAsync("message.send_failed");
    }

    [Fact]
    public async Task ModeratorTimeoutHolds()
    {
        var moderator = new FakeModerator(_ => throw new TaskCanceledException("timeout"));

        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        Assert.Equal(DeliveryState.Held, (await ReloadMessageAsync()).DeliveryState);
        await SingleEventAsync("message.held");
    }

    [Fact]
    public async Task RelayFailureWithoutAnErrorCodeReportsATemporaryProblem()
    {
        _smsSender.ThrowOnRelay = new InvalidOperationException("Twilio down");
        var moderator = new FakeModerator(_ => new ModerationResult(MessageTier.Clean, true, "Fine", null));

        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        Assert.Equal(SmsCopy.NotDeliveredTemporary("Bob"), Assert.Single(_smsSender.Sent).Body);
    }

    [Fact]
    public async Task SendFailedSnapshotHoldsOriginalText()
    {
        _smsSender.ThrowOnSend = new InvalidOperationException("Twilio down");
        var moderator = new FakeModerator(_ => new ModerationResult(MessageTier.Clean, true, "Fine", null));
        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        var p = SnapshotAssert.Snapshot(await SingleEventAsync("message.send_failed"));
        Assert.Equal(OriginalText, p.Str("originalText"));
        Assert.Equal("Held", p.Str("deliveryState"));
        Assert.Equal("InvalidOperationException", p.Str("exceptionType"));
    }

    [Fact]
    public async Task HeatedOfferIsRecordedOnTheFloorBeforeTheOffer()
    {
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Heated, true, "Accusatory tone", "Calmer version"));
        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        var p = SnapshotAssert.Snapshot(await SingleEventAsync("message.heated"));
        Assert.Equal(OriginalText, p.Str("originalText"));
        Assert.Equal("Heated", p.Str("tier"));
        Assert.Equal("Calmer version", p.Str("suggestedRewrite"));
        Assert.Equal("PendingRephrase", p.Str("deliveryState"));
    }

    [Fact]
    public async Task PoliteOffTopicMessageIsDelivered()
    {
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Clean, false, "A friendly greeting, not about the children", null));

        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        var msg = await ReloadMessageAsync();
        Assert.Equal(DeliveryState.Delivered, msg.DeliveryState);
        Assert.Equal(MessageTier.Clean, msg.Tier);
        Assert.Contains("message.delivered", await AuditEventTypesAsync());
        Assert.DoesNotContain(_smsSender.Sent, s => s.To == PartyAPhone);
    }

    // -------------------------------------------------------------------------
    // I5: context is delivered text only, labelled by speaker
    // -------------------------------------------------------------------------

    private async Task AddPriorAsync(Guid from, string original, DeliveryState state, int minutesAgo,
        string? finalText = null, MessageTier? tier = null)
    {
        _db.Messages.Add(new Message
        {
            Id = Guid.NewGuid(),
            CaseId = CaseId,
            FromPartyId = from,
            ToPartyId = from == PartyAId ? PartyBId : PartyAId,
            OriginalText = original,
            FinalText = finalText,
            Tier = tier,
            DeliveryState = state,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task ContextIsDeliveredTextOnlyLabelledBySpeaker()
    {
        await AddPriorAsync(PartyBId, "Can you take them Friday?", DeliveryState.Delivered, 50, "Can you take them Friday?");
        await AddPriorAsync(PartyBId, "You are a disgusting liar", DeliveryState.Blocked, 40, tier: MessageTier.Abusive);
        await AddPriorAsync(PartyAId, "I will hurt myself", DeliveryState.Blocked, 30, tier: MessageTier.Crisis);
        await AddPriorAsync(PartyAId, "you always ruin everything", DeliveryState.Delivered, 20,
            "I would like to talk about the schedule.");
        await AddPriorAsync(PartyBId, "held text", DeliveryState.Held, 10);
        await AddPriorAsync(PartyBId, "pending text", DeliveryState.PendingRephrase, 5, tier: MessageTier.Heated);

        ModerationRequest? seen = null;
        var moderator = new FakeModerator(r =>
        {
            seen = r;
            return new ModerationResult(MessageTier.Clean, true, "ok", null);
        });

        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        Assert.NotNull(seen);
        Assert.Equal(new[]
        {
            new ContextMessage(Speaker.OtherParent, "Can you take them Friday?"),
            new ContextMessage(Speaker.Sender, "I would like to talk about the schedule."),
        }, seen!.RecentContext);
    }

    // -------------------------------------------------------------------------
    // ApplyAsync(RelayJob) dispatch — the production wiring of the rephrase flow
    // -------------------------------------------------------------------------

    [Fact]
    public async Task JobWithRephraseReplyRoutesToRephraseHandler()
    {
        // Message is an outstanding Heated offer with a rewrite.
        await SetStateAsync(DeliveryState.PendingRephrase);
        var m = await _db.Messages.SingleAsync(x => x.Id == MessageId);
        m.Tier = MessageTier.Heated;
        _db.ModerationDecisions.Add(new ModerationDecision
        {
            Id = Guid.NewGuid(), MessageId = MessageId, Tier = MessageTier.Heated, Relevant = true,
            Rationale = "tone", SuggestedRewrite = "A calmer version.", ModelId = "m", RawJson = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var moderatedTexts = new List<string>();
        var moderator = new FakeModerator(r =>
        {
            moderatedTexts.Add(r.Text);
            return new ModerationResult(MessageTier.Clean, true, "ok", null);
        });

        await BuildApplier(moderator).ApplyAsync(new RelayJob(MessageId, RephraseReply: "2"), CancellationToken.None);

        // Only the rewrite is moderated (by the handler); the original is not re-moderated.
        Assert.Equal(new[] { "A calmer version." }, moderatedTexts);
        var sms = Assert.Single(_smsSender.Sent);
        Assert.Equal(PartyBPhone, sms.To);
        Assert.Equal("Alice: A calmer version.", sms.Body);
        var msg = await ReloadMessageAsync();
        Assert.Equal(Authorship.Ai, msg.Authorship);
        Assert.Contains("message.delivered.ai", await AuditEventTypesAsync());
    }

    [Fact]
    public async Task PlainJobModeratesTheMessage()
    {
        var moderatedTexts = new List<string>();
        var moderator = new FakeModerator(r =>
        {
            moderatedTexts.Add(r.Text);
            return new ModerationResult(MessageTier.Clean, true, "ok", null);
        });

        await BuildApplier(moderator).ApplyAsync(new RelayJob(MessageId), CancellationToken.None);

        Assert.Equal(new[] { OriginalText }, moderatedTexts);
        Assert.Equal($"Alice: {OriginalText}", Assert.Single(_smsSender.Sent).Body);
        Assert.Equal(DeliveryState.Delivered, (await ReloadMessageAsync()).DeliveryState);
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

    // ── Newest question wins (ruling R5) ──

    private async Task<(Guid UserId, Guid HeldId)> SeedOpenRecipientQuestionAsync()
    {
        var user = new User { Id = Guid.NewGuid(), PhoneE164 = PartyAPhone, DisplayName = "Alice", CreatedAt = DateTimeOffset.UtcNow };
        _db.Users.Add(user);
        var party = await _db.Parties.SingleAsync(p => p.Id == PartyAId);
        party.UserId = user.Id;
        var held = new PendingRouting
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Body = "running late",
            MessageSid = "SM_held",
            FromE164 = PartyAPhone,
            ToE164 = TwilioNumber,
            ReceivedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30),
            OptionCaseIdsJson = "[]",
        };
        _db.PendingRoutings.Add(held);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return (user.Id, held.Id);
    }

    [Fact]
    public async Task RephraseOfferSupersedesOpenRecipientQuestion()
    {
        var (userId, heldId) = await SeedOpenRecipientQuestionAsync();
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Heated, true, "Accusatory tone", "Calmer version"));

        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        Assert.Equal(
            [SmsCopy.RoutingAbandoned, SmsCopy.RephraseOffer("Calmer version")],
            _smsSender.Sent.Select(s => s.Body));
        Assert.All(_smsSender.Sent, s => Assert.Equal(PartyAPhone, s.To));

        _db.ChangeTracker.Clear();
        var held = await _db.PendingRoutings.SingleAsync(p => p.Id == heldId);
        Assert.Equal("abandoned", held.Resolution);
        Assert.NotNull(held.ResolvedAt);
        var log = await _db.RoutingLog.SingleAsync();
        Assert.Equal(userId, log.UserId);
        Assert.Equal("routing.abandoned", log.EventType);
        Assert.Contains("rephrase-offer", log.PayloadJson);
        // Pre-routing events stay off the case floor.
        Assert.DoesNotContain("routing.abandoned", await AuditEventTypesAsync());
    }

    [Fact]
    public async Task BlockedOfferWithRewriteSupersedesOpenRecipientQuestion()
    {
        var (_, heldId) = await SeedOpenRecipientQuestionAsync();
        var moderator = new FakeModerator(_ =>
            new ModerationResult(MessageTier.Abusive, true, "Abusive", "Calmer version"));

        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        Assert.Equal(
            [SmsCopy.RoutingAbandoned, SmsCopy.BlockedRephrase("Calmer version")],
            _smsSender.Sent.Select(s => s.Body));
        _db.ChangeTracker.Clear();
        Assert.Equal("abandoned", (await _db.PendingRoutings.SingleAsync(p => p.Id == heldId)).Resolution);
    }

    [Fact]
    public async Task CleanMessageLeavesOpenRecipientQuestionAlone()
    {
        var (_, heldId) = await SeedOpenRecipientQuestionAsync();
        var moderator = new FakeModerator(_ => new ModerationResult(MessageTier.Clean, true, "ok", null));

        await BuildApplier(moderator).ApplyAsync(MessageId, CancellationToken.None);

        _db.ChangeTracker.Clear();
        Assert.Null((await _db.PendingRoutings.SingleAsync(p => p.Id == heldId)).ResolvedAt);
        Assert.DoesNotContain(SmsCopy.RoutingAbandoned, _smsSender.Sent.Select(s => s.Body));
    }
}
