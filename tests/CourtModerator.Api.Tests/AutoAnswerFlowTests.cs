using System.Text.Json;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Facts;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Inbound;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Tests.Fakes;
using CourtModerator.Api.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CourtModerator.Api.Tests;

/// <summary>End-to-end: a clean factual question with a checked answer is answered instead of relayed.</summary>
public sealed class AutoAnswerFlowTests : IDisposable
{
    // Tuesday Dec 15 2026, 10:00 AM in New York.
    private static readonly DateTimeOffset AskedAt = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
    // Thursday Dec 10 2026, noon in New York.
    private static readonly DateTimeOffset StatedAt = new(2026, 12, 10, 17, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Thursday = new(2026, 12, 17);

    private const string TwilioNumber = "+15559990000";
    private const string ToddPhone = "+15555550101";
    private const string StephaniePhone = "+15555550102";
    private const string Answer = "Stephanie will be working 4:30 PM to 10 PM on Thursday";
    private const string AskerCopy =
        "Based on prior conversations I believe the answer to your question is that Stephanie will be working 4:30 PM to 10 PM on Thursday. (From Stephanie's message on Dec 10.)";
    private const string OtherCopy =
        "Court Moderator answered Todd's question about your Thursday schedule from your message on Dec 10: Stephanie will be working 4:30 PM to 10 PM on Thursday. Reply if that's wrong.";

    private readonly Guid _caseId = Guid.NewGuid();
    private readonly Guid _toddId = Guid.NewGuid();
    private readonly Guid _stephanieId = Guid.NewGuid();
    private readonly Guid _toddUserId = Guid.NewGuid();
    private readonly Guid _stephanieUserId = Guid.NewGuid();

    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly HashChainAuditLog _auditLog;
    private readonly FakeSmsSender _sms = new();
    private readonly FakeAnthropicInvoker _invoker = new("{}");

    private static readonly FactQuestion WorkThursday = new(FactTopics.WorkSchedule, true, Thursday, null);

    public AutoAnswerFlowTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _auditLog = new HashChainAuditLog(_db, new AuditAppendLock());

        _db.Users.Add(new User { Id = _toddUserId, PhoneE164 = ToddPhone, DisplayName = "Todd", CreatedAt = AskedAt.AddDays(-30) });
        _db.Users.Add(new User { Id = _stephanieUserId, PhoneE164 = StephaniePhone, DisplayName = "Stephanie", CreatedAt = AskedAt.AddDays(-30) });
        _db.Cases.Add(new Case
        {
            Id = _caseId, ShortId = "5001", Status = CaseStatus.Active, CreatedAt = AskedAt.AddDays(-30),
            Parties =
            {
                new Party { Id = _toddId, CaseId = _caseId, UserId = _toddUserId, Role = PartyRole.Inviter, DisplayName = "Todd", PhoneE164 = ToddPhone },
                new Party { Id = _stephanieId, CaseId = _caseId, UserId = _stephanieUserId, Role = PartyRole.Invitee, DisplayName = "Stephanie", PhoneE164 = StephaniePhone },
            },
            Number = new CaseNumber { Id = Guid.NewGuid(), CaseId = _caseId, TwilioNumberE164 = TwilioNumber, MessagingServiceSid = "MGtest" },
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private Message AddMessage(string text, Guid from, Guid to, DateTimeOffset at, DeliveryState state, bool extracted = true)
    {
        var m = new Message
        {
            Id = Guid.NewGuid(), CaseId = _caseId, FromPartyId = from, ToPartyId = to,
            OriginalText = text, FinalText = state == DeliveryState.Received ? null : text,
            Authorship = Authorship.User, Tier = state == DeliveryState.Received ? null : MessageTier.Clean,
            DeliveryState = state, CreatedAt = at, FactsExtractedAt = extracted && state == DeliveryState.Delivered ? at.AddMinutes(1) : null,
        };
        _db.Messages.Add(m);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return m;
    }

    private CaseFact AddFact(string details = "Stephanie is working 4:30 PM to 10 PM Thursday", string kind = FactKinds.Statement)
    {
        var source = AddMessage(details, _stephanieId, _toddId, StatedAt, DeliveryState.Delivered);
        var fact = new CaseFact
        {
            Id = Guid.NewGuid(), CaseId = _caseId, Topic = FactTopics.WorkSchedule, SubjectPartyId = _stephanieId,
            Kind = kind, From = Thursday, To = Thursday, Details = details, State = FactStates.Current,
            SourceMessageId = source.Id, SourceSentAt = StatedAt, ModelId = "extract-model", ExtractedAt = StatedAt.AddMinutes(1),
        };
        _db.CaseFacts.Add(fact);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return fact;
    }

    private Message AddQuestion(string text = "Are you working Thursday?") =>
        AddMessage(text, _toddId, _stephanieId, AskedAt, DeliveryState.Received);

    private void EnqueueAnswer(string answer, params Guid[] factIds) =>
        _invoker.Enqueue(AutoAnswerer.ToolName, JsonSerializer.Serialize(new
        {
            answerable = true, answer, fact_ids = factIds.Select(f => f.ToString()).ToArray(),
        }));

    private static FakeModerator Moderator(MessageTier tier = MessageTier.Clean, FactQuestion? question = null) =>
        new(_ => new ModerationResult(tier, true, "test", tier == MessageTier.Heated ? "Please answer." : null, question));

    private DecisionApplier Applier(IModerator moderator, Dictionary<string, string?>? config = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(config ?? []).Build();
        var answerer = new AutoAnswerer(_db, _invoker, configuration, NullLogger<AutoAnswerer>.Instance);
        return new DecisionApplier(_db, moderator, _sms, _auditLog, NullLogger<DecisionApplier>.Instance,
            new RephraseHandler(_db, _sms, _auditLog, moderator, NullLogger<RephraseHandler>.Instance),
            null, answerer, configuration);
    }

    private async Task<Message> Reload(Guid id)
    {
        _db.ChangeTracker.Clear();
        return await _db.Messages.AsNoTracking().SingleAsync(m => m.Id == id);
    }

    private async Task<List<AuditEntry>> Floor()
    {
        var entries = new List<AuditEntry>();
        await foreach (var e in _auditLog.ReadAsync(_caseId, CancellationToken.None))
            entries.Add(e);
        return entries;
    }

    private async Task AssertRelayedAsync(Message question)
    {
        var m = await Reload(question.Id);
        Assert.Equal(DeliveryState.Delivered, m.DeliveryState);
        Assert.Null(m.AutoAnswerText);
        Assert.Null(m.AutoAnswerFactIds);
        Assert.Equal([StephaniePhone], _sms.RelayedTo);
        Assert.DoesNotContain(await Floor(), e => e.EventType == "question.auto-answered");
    }

    // -------------------------------------------------------------------------
    // Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task QuestionWithFactsIsAnsweredNotRelayed()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer + ".", fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        Assert.Empty(_sms.RelayedTo);
        Assert.Contains((TwilioNumber, ToddPhone, AskerCopy), _sms.Sent);

        var m = await Reload(q.Id);
        Assert.Equal(DeliveryState.AutoAnswered, m.DeliveryState);
        Assert.Equal(m.OriginalText, m.FinalText);
        Assert.Equal(Authorship.User, m.Authorship);
        Assert.Equal(Answer + ".", m.AutoAnswerText);
        Assert.Equal(new[] { fact.Id }, JsonSerializer.Deserialize<Guid[]>(m.AutoAnswerFactIds!));
        Assert.Null(m.RelayMessageSid);

        var entry = Assert.Single(await Floor(), e => e.EventType == "question.auto-answered");
        Assert.DoesNotContain(await Floor(), e => e.EventType == "message.delivered");
        using var doc = JsonDocument.Parse(entry.PayloadJson);
        var p = doc.RootElement;
        Assert.Equal(q.Id, p.GetProperty("messageId").GetGuid());
        Assert.Equal("Are you working Thursday?", p.GetProperty("question").GetString());
        Assert.Equal(Answer + ".", p.GetProperty("answer").GetString());
        Assert.Equal([fact.Id], p.GetProperty("factIds").EnumerateArray().Select(x => x.GetGuid()));
        Assert.Equal([fact.SourceMessageId], p.GetProperty("sourceMessageIds").EnumerateArray().Select(x => x.GetGuid()));
        Assert.Equal(["extract-model"], p.GetProperty("extractionModels").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(DecisionApplier.ModelId, p.GetProperty("answerModel").GetString());
        Assert.Equal("AutoAnswered", p.GetProperty("deliveryState").GetString());
        Assert.Equal("Clean", p.GetProperty("tier").GetString());
    }

    [Fact]
    public async Task OtherParentGetsNotice()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        Assert.Equal([(TwilioNumber, ToddPhone, AskerCopy), (TwilioNumber, StephaniePhone, OtherCopy)], _sms.Sent);
    }

    [Fact]
    public async Task NoNoticeWhenOtherParentPaused()
    {
        _db.RoutingLog.Add(new RoutingLogEntry { UserId = _stephanieUserId, EventType = "command.stop", At = AskedAt.AddDays(-1) });
        _db.SaveChanges();
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        Assert.Equal([(TwilioNumber, ToddPhone, AskerCopy)], _sms.Sent);
        Assert.Equal(DeliveryState.AutoAnswered, (await Reload(q.Id)).DeliveryState);
    }

    [Fact]
    public async Task NoNoticeWhenOtherParentHasNoUser()
    {
        var stephanie = _db.Parties.Single(p => p.Id == _stephanieId);
        stephanie.UserId = null;
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        Assert.Equal([(TwilioNumber, ToddPhone, AskerCopy)], _sms.Sent);
    }

    [Fact]
    public async Task AskerSmsFailureRelaysQuestion()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);
        _sms.ThrowOnSendTo = ToddPhone;

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        var m = await Reload(q.Id);
        Assert.Equal(DeliveryState.Delivered, m.DeliveryState);
        Assert.Null(m.AutoAnswerText);
        Assert.Null(m.AutoAnswerFactIds);
        Assert.Null(m.AutoAnswerSource);
        Assert.Equal([StephaniePhone], _sms.RelayedTo);
        Assert.DoesNotContain(_sms.Sent, s => s.Body == OtherCopy); // no notice for an answer that never arrived
        var events = (await Floor()).Select(e => e.EventType).ToList();
        Assert.Equal(["question.auto-answered", "question.auto-answer-failed", "message.delivered"], events);
    }

    private async Task<string?> FailedReasonAsync()
    {
        var failed = Assert.Single(await Floor(), e => e.EventType == "question.auto-answer-failed");
        using var doc = JsonDocument.Parse(failed.PayloadJson);
        return doc.RootElement.GetProperty("reason").GetString();
    }

    [Fact]
    public async Task AskerSmsRefusedByTwilioIsRecordedAsFailed()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);
        _sms.ThrowOnSendTo = ToddPhone;
        _sms.ThrowOnSendToException = new Twilio.Exceptions.ApiException(21211, 400, "Invalid 'To' number", "", null, null);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAfterFailureAsync(q);
        Assert.Equal("asker_sms_failed", await FailedReasonAsync());
    }

    [Fact]
    public async Task AskerSmsTimeoutRelaysAndIsRecordedAsUnknown()
    {
        // HttpClient reports a timeout as TaskCanceledException: it must not escape as a shutdown.
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);
        _sms.ThrowOnSendTo = ToddPhone;
        _sms.ThrowOnSendToException = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAfterFailureAsync(q);
        Assert.Equal("asker_sms_delivery_unknown", await FailedReasonAsync());
    }

    [Fact]
    public async Task AskerSmsConnectionErrorIsRecordedAsUnknown()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);
        _sms.ThrowOnSendTo = ToddPhone;
        _sms.ThrowOnSendToException = new System.Net.Http.HttpRequestException("connection reset");

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAfterFailureAsync(q);
        Assert.Equal("asker_sms_delivery_unknown", await FailedReasonAsync());
    }

    private async Task AssertRelayedAfterFailureAsync(Message q)
    {
        var m = await Reload(q.Id);
        Assert.Equal(DeliveryState.Delivered, m.DeliveryState);
        Assert.Null(m.AutoAnswerText);
        Assert.Equal([StephaniePhone], _sms.RelayedTo);
    }

    /// <summary>Cancels the token once the auto-answer is on the floor (a shutdown landing mid-answer).</summary>
    private sealed class CancelAfterAuditLog(IAuditLog inner, string cancelAfter, CancellationTokenSource cts) : IAuditLog
    {
        public async Task<AuditEntry> AppendAsync(Guid caseId, string eventType, object payload, CancellationToken ct)
        {
            var entry = await inner.AppendAsync(caseId, eventType, payload, ct);
            if (eventType == cancelAfter)
                await cts.CancelAsync();
            return entry;
        }
        public Task<bool> VerifyAsync(CancellationToken ct) => inner.VerifyAsync(ct);
        public IAsyncEnumerable<AuditEntry> ReadAsync(Guid caseId, CancellationToken ct) => inner.ReadAsync(caseId, ct);
    }

    [Fact]
    public async Task ShutdownAfterAnswerIsSavedStillTextsTheAsker()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);
        using var cts = new CancellationTokenSource();
        var configuration = new ConfigurationBuilder().Build();
        var moderator = Moderator(question: WorkThursday);
        var audit = new CancelAfterAuditLog(_auditLog, "question.auto-answered", cts);
        var applier = new DecisionApplier(_db, moderator, _sms, audit, NullLogger<DecisionApplier>.Instance,
            new RephraseHandler(_db, _sms, audit, moderator, NullLogger<RephraseHandler>.Instance),
            null, new AutoAnswerer(_db, _invoker, configuration, NullLogger<AutoAnswerer>.Instance), configuration);

        await applier.ApplyAsync(q.Id, cts.Token);

        Assert.Equal([ToddPhone], _sms.TrackedTo);
        var m = await Reload(q.Id);
        Assert.Equal(DeliveryState.AutoAnswered, m.DeliveryState);
        Assert.Equal(_sms.LastTrackedSid, m.AutoAnswerSid);
    }

    /// <summary>An answer saved but never confirmed sent (the process died mid-send).</summary>
    private async Task<Message> AnsweredButUnsentAsync(TimeSpan age)
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);
        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);
        _db.ChangeTracker.Clear();
        var tracked = await _db.Messages.SingleAsync(m => m.Id == q.Id);
        tracked.AutoAnswerSid = null;
        tracked.CreatedAt = DateTimeOffset.UtcNow - age;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return tracked;
    }

    [Fact]
    public async Task UnsentAnswerIsRelayedBySweep()
    {
        var q = await AnsweredButUnsentAsync(TimeSpan.FromMinutes(10));

        await Applier(Moderator()).RelayUnsentAnswersAsync(CancellationToken.None);

        var m = await Reload(q.Id);
        Assert.Equal(DeliveryState.Delivered, m.DeliveryState);
        Assert.Null(m.AutoAnswerText);
        Assert.Equal([StephaniePhone], _sms.RelayedTo);
        Assert.Equal("asker_sms_unconfirmed", await FailedReasonAsync());
    }

    [Theory]
    [InlineData(0.5)]     // may still be mid-send in another instance
    [InlineData(60 * 25)] // too old to relay now
    public async Task SweepLeavesAnswersOutsideTheWindow(double ageMinutes)
    {
        var q = await AnsweredButUnsentAsync(TimeSpan.FromMinutes(ageMinutes));

        await Applier(Moderator()).RelayUnsentAnswersAsync(CancellationToken.None);

        Assert.Equal(DeliveryState.AutoAnswered, (await Reload(q.Id)).DeliveryState);
        Assert.Empty(_sms.RelayedTo);
    }

    [Fact]
    public async Task SweepLeavesSentAnswers()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);
        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);
        _db.ChangeTracker.Clear();
        var tracked = await _db.Messages.SingleAsync(m => m.Id == q.Id);
        tracked.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        await Applier(Moderator()).RelayUnsentAnswersAsync(CancellationToken.None);

        Assert.Equal(DeliveryState.AutoAnswered, (await Reload(q.Id)).DeliveryState);
        Assert.Empty(_sms.RelayedTo);
    }

    [Fact]
    public async Task AnswerToAskerIsDeliveryTracked()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        Assert.Equal([ToddPhone], _sms.TrackedTo);
        Assert.Empty(_sms.RelayedTo);
        var m = await Reload(q.Id);
        Assert.Equal(DeliveryState.AutoAnswered, m.DeliveryState);
        Assert.Equal(_sms.LastTrackedSid, m.AutoAnswerSid);
    }

    [Fact]
    public async Task UndeliveredAnswerRelaysQuestion()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);
        var applier = Applier(Moderator(question: WorkThursday));
        await applier.ApplyAsync(q.Id, CancellationToken.None);
        _db.ChangeTracker.Clear();

        await applier.RelayUndeliveredAnswerAsync(q.Id, "undelivered", 30003, CancellationToken.None);

        var m = await Reload(q.Id);
        Assert.Equal(DeliveryState.Delivered, m.DeliveryState);
        Assert.Null(m.AutoAnswerText);
        Assert.Null(m.AutoAnswerFactIds);
        Assert.Null(m.AutoAnswerSource);
        Assert.Equal(_sms.LastRelaySid, m.RelayMessageSid);
        Assert.Equal([StephaniePhone], _sms.RelayedTo);
        var floor = await Floor();
        Assert.Equal(["question.auto-answered", "question.auto-answer-failed", "message.delivered"],
            floor.Select(e => e.EventType));
        using var doc = JsonDocument.Parse(floor[1].PayloadJson);
        Assert.Equal("asker_sms_undelivered", doc.RootElement.GetProperty("reason").GetString());
        Assert.Equal("undelivered", doc.RootElement.GetProperty("carrierStatus").GetString());
        Assert.Equal(30003, doc.RootElement.GetProperty("errorCode").GetInt32());
        Assert.Equal(Answer, doc.RootElement.GetProperty("answer").GetString());
    }

    [Fact]
    public async Task RepeatedUndeliveredReportRelaysOnce()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);
        var applier = Applier(Moderator(question: WorkThursday));
        await applier.ApplyAsync(q.Id, CancellationToken.None);
        _db.ChangeTracker.Clear();

        await applier.RelayUndeliveredAnswerAsync(q.Id, "failed", null, CancellationToken.None);
        _db.ChangeTracker.Clear();
        await applier.RelayUndeliveredAnswerAsync(q.Id, "failed", null, CancellationToken.None);

        Assert.Equal([StephaniePhone], _sms.RelayedTo);
        Assert.Single(await Floor(), e => e.EventType == "question.auto-answer-failed");
    }

    [Fact]
    public async Task UndeliveredReportForRelayedQuestionIsIgnored()
    {
        var q = AddMessage("Are you working Thursday?", _toddId, _stephanieId, AskedAt, DeliveryState.Delivered);

        await Applier(Moderator()).RelayUndeliveredAnswerAsync(q.Id, "undelivered", null, CancellationToken.None);

        Assert.Empty(_sms.Sent);
        Assert.Empty(await Floor());
        Assert.Equal(DeliveryState.Delivered, (await Reload(q.Id)).DeliveryState);
    }

    [Fact]
    public async Task AskerWithPausedTextsGetsQuestionRelayed()
    {
        _db.RoutingLog.Add(new RoutingLogEntry { UserId = _toddUserId, EventType = "command.stop", At = AskedAt.AddDays(-1) });
        _db.SaveChanges();
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAsync(q);
    }

    private sealed class FailingAuditLog(IAuditLog inner, string failOn) : IAuditLog
    {
        public Task<AuditEntry> AppendAsync(Guid caseId, string eventType, object payload, CancellationToken ct) =>
            eventType == failOn ? throw new InvalidOperationException("floor down") : inner.AppendAsync(caseId, eventType, payload, ct);
        public Task<bool> VerifyAsync(CancellationToken ct) => inner.VerifyAsync(ct);
        public IAsyncEnumerable<AuditEntry> ReadAsync(Guid caseId, CancellationToken ct) => inner.ReadAsync(caseId, ct);
    }

    [Fact]
    public async Task FloorFailureAfterSaveRelaysQuestion()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);
        var configuration = new ConfigurationBuilder().Build();
        var moderator = Moderator(question: WorkThursday);
        var audit = new FailingAuditLog(_auditLog, "question.auto-answered");
        var applier = new DecisionApplier(_db, moderator, _sms, audit, NullLogger<DecisionApplier>.Instance,
            new RephraseHandler(_db, _sms, audit, moderator, NullLogger<RephraseHandler>.Instance),
            null, new AutoAnswerer(_db, _invoker, configuration, NullLogger<AutoAnswerer>.Instance), configuration);

        await applier.ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAsync(q);
        Assert.DoesNotContain(_sms.Sent, s => s.To == ToddPhone);
        Assert.Single(await Floor(), e => e.EventType == "message.delivered");
    }

    [Fact]
    public async Task AnswerSourceIsStored()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        Assert.Equal("(from Stephanie's message on Dec 10)", (await Reload(q.Id)).AutoAnswerSource);
    }

    [Fact]
    public async Task QuestionRelaysWhenRecordNotReady()
    {
        var fact = AddFact();
        // A delivered message from before the question has not been extracted yet.
        AddMessage("I'm picking up at 5", _stephanieId, _toddId, AskedAt.AddHours(-1), DeliveryState.Delivered, extracted: false);
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAsync(q);
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task QuestionRelaysWhileEarlierMessageInFlight()
    {
        var fact = AddFact();
        // An earlier message is still being moderated: it may change the record.
        AddMessage("Actually I'm off Thursday", _stephanieId, _toddId, AskedAt.AddMinutes(-1), DeliveryState.Received);
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAsync(q);
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task LaterMessageInFlightDoesNotBlock()
    {
        var fact = AddFact();
        var q = AddQuestion();
        AddMessage("Also, pickup at 5?", _toddId, _stephanieId, AskedAt.AddMinutes(1), DeliveryState.Received);
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        Assert.Equal(DeliveryState.AutoAnswered, (await Reload(q.Id)).DeliveryState);
    }

    [Fact]
    public async Task NoQuestionMeansRelay()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator()).ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAsync(q);
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task HeatedQuestionIsNotAnswered()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(MessageTier.Heated, WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        var m = await Reload(q.Id);
        Assert.Equal(DeliveryState.PendingRephrase, m.DeliveryState);
        Assert.Null(m.AutoAnswerText);
        Assert.Empty(_invoker.Calls);
        Assert.DoesNotContain(_sms.Sent, s => s.Body == AskerCopy);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("False")]
    public async Task DisabledFlagRelays(string value)
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(question: WorkThursday), new() { ["AutoAnswers:Enabled"] = value })
            .ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAsync(q);
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task NotAnswerableRelays()
    {
        var fact = AddFact();
        var q = AddQuestion();
        _invoker.Enqueue(AutoAnswerer.ToolName, $$"""{"answerable":false,"fact_ids":["{{fact.Id}}"]}""");

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAsync(q);
        Assert.Single(_invoker.Calls);
    }

    [Fact]
    public async Task OverlongAnswerRelays()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer + " " + new string('x', 300 - Answer.Length) + ".", fact.Id); // 301 chars after trimming the period

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAsync(q);
    }

    [Fact]
    public async Task AnswerOfExactlyMaxLengthIsSent()
    {
        var fact = AddFact();
        var q = AddQuestion();
        var answer = Answer + " " + new string('x', 299 - Answer.Length); // 300 chars
        EnqueueAnswer(answer + ".", fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        Assert.Equal(DeliveryState.AutoAnswered, (await Reload(q.Id)).DeliveryState);
    }

    [Fact]
    public async Task AnswererFailureRelays()
    {
        var fact = AddFact();
        var q = AddQuestion();
        // No canned answer: the invoker throws; auto-answering must never hold the message.
        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        await AssertRelayedAsync(q);
    }

    [Fact]
    public async Task RetriedWebhookDoesNotAnswerTwice()
    {
        var fact = AddFact();
        var q = AddQuestion();
        EnqueueAnswer(Answer, fact.Id);
        EnqueueAnswer(Answer, fact.Id);

        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);
        _db.ChangeTracker.Clear();
        await Applier(Moderator(question: WorkThursday)).ApplyAsync(q.Id, CancellationToken.None);

        Assert.Single(_invoker.Calls);
        Assert.Equal(2, _sms.Sent.Count);
        Assert.Single(await Floor(), e => e.EventType == "question.auto-answered");
        Assert.Equal(DeliveryState.AutoAnswered, (await Reload(q.Id)).DeliveryState);
    }
}
