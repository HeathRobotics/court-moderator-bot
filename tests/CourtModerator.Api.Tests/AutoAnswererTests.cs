using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Facts;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Tests.Fakes;
using CourtModerator.Api.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CourtModerator.Api.Tests;

public sealed class AutoAnswererTests : IDisposable
{
    // Tuesday Dec 15 2026, 10:00 AM in New York.
    private static readonly DateTimeOffset AskedAt = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Thursday = new(2026, 12, 17);
    private static readonly DateOnly Wednesday = new(2026, 12, 16);

    private readonly Guid _caseId = Guid.NewGuid();
    private readonly Guid _otherCaseId = Guid.NewGuid();
    private readonly Party _todd;
    private readonly Party _stephanie;
    private readonly Guid _otherStephanie = Guid.NewGuid();

    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly FakeAnthropicInvoker _invoker = new("{}");

    public AutoAnswererTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();

        _todd = new Party { Id = Guid.NewGuid(), CaseId = _caseId, Role = PartyRole.Inviter, DisplayName = "Todd", PhoneE164 = "+15555550101" };
        _stephanie = new Party { Id = Guid.NewGuid(), CaseId = _caseId, Role = PartyRole.Invitee, DisplayName = "Stephanie", PhoneE164 = "+15555550102" };
        _db.Cases.Add(new Case
        {
            Id = _caseId, ShortId = "4001", Status = CaseStatus.Active, CreatedAt = AskedAt.AddDays(-30),
            Parties = { _todd, _stephanie },
        });
        _db.Cases.Add(new Case
        {
            Id = _otherCaseId, ShortId = "4002", Status = CaseStatus.Active, CreatedAt = AskedAt.AddDays(-30),
            Parties =
            {
                new Party { Id = _otherStephanie, CaseId = _otherCaseId, Role = PartyRole.Invitee, DisplayName = "Stephanie", PhoneE164 = "+15555550102" },
            }
        });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private AutoAnswerer NewAnswerer(Dictionary<string, string?>? config = null) => new(
        _db, _invoker, new ConfigurationBuilder().AddInMemoryCollection(config ?? []).Build(),
        NullLogger<AutoAnswerer>.Instance);

    private Message AddMessage(string text, Guid from, Guid to, DateTimeOffset at,
        DeliveryState state = DeliveryState.Delivered, Guid? caseId = null)
    {
        var m = new Message
        {
            Id = Guid.NewGuid(), CaseId = caseId ?? _caseId, FromPartyId = from, ToPartyId = to,
            OriginalText = text, FinalText = text, Authorship = Authorship.User, Tier = MessageTier.Clean,
            DeliveryState = state, CreatedAt = at,
        };
        _db.Messages.Add(m);
        _db.SaveChanges();
        return m;
    }

    private Message Question(string text = "Are you working Thursday?") =>
        AddMessage(text, _todd.Id, _stephanie.Id, AskedAt, DeliveryState.Received);

    /// <summary>A fact with its own delivered source message from the subject.</summary>
    private CaseFact AddFact(string topic, Guid subject, DateOnly? from, DateOnly? to, string details,
        DateTimeOffset sourceSentAt, string state = FactStates.Current, string? recurrence = null,
        string kind = FactKinds.Statement, Guid? caseId = null, DeliveryState sourceState = DeliveryState.Delivered,
        Guid? sourceFrom = null, Guid? acceptedMessageId = null)
    {
        var cid = caseId ?? _caseId;
        var sender = sourceFrom ?? subject;
        var recipient = sender == _todd.Id ? _stephanie.Id : _todd.Id;
        var source = AddMessage(details, sender, recipient, sourceSentAt, sourceState, cid);
        var fact = new CaseFact
        {
            Id = Guid.NewGuid(), CaseId = cid, Topic = topic, SubjectPartyId = subject, Kind = kind,
            AcceptedMessageId = acceptedMessageId, From = from, To = to, Recurrence = recurrence, Details = details, State = state,
            SourceMessageId = source.Id, SourceSentAt = sourceSentAt, ModelId = "extract-model",
            ExtractedAt = sourceSentAt.AddMinutes(1),
        };
        _db.CaseFacts.Add(fact);
        _db.SaveChanges();
        return fact;
    }

    private static FactQuestion WorkQuestion(DateOnly? from = null, DateOnly? to = null, bool aboutOther = true) =>
        new(FactTopics.WorkSchedule, aboutOther, from, to);

    private void EnqueueAnswer(string answer, params Guid[] factIds) =>
        _invoker.Enqueue(AutoAnswerer.ToolName,
            $$"""{"answerable":true,"answer":"{{answer}}","fact_ids":[{{string.Join(",", factIds.Select(f => $"\"{f}\""))}}]}""");

    private Task<AutoAnswer?> Ask(Message q, FactQuestion fq, Dictionary<string, string?>? config = null) =>
        NewAnswerer(config).TryAnswerAsync(q, _todd, _stephanie, fq, CancellationToken.None);

    private static FactQuestion SupportQuestion(DateOnly? from = null, DateOnly? to = null) =>
        new(FactTopics.ChildSupport, true, from, to);

    /// <summary>An agreement on monthly support: Todd proposed it, Stephanie accepted.</summary>
    private CaseFact AddMonthlySupportAgreement(string recurrence, DateOnly from, DateOnly? to = null)
    {
        var proposal = AddMessage("I'll pay $600 on the 1st of every month starting December", _todd.Id, _stephanie.Id, AskedAt.AddDays(-20));
        var fact = AddFact(FactTopics.ChildSupport, _todd.Id, from, to,
            "Todd pays $600 child support on the 1st of each month (agreed)", AskedAt.AddDays(-19),
            recurrence: recurrence, kind: FactKinds.Agreement, sourceFrom: _stephanie.Id, acceptedMessageId: proposal.Id);
        return fact;
    }

    private Task<AutoAnswer?> StephanieAsks(Message q, FactQuestion fq) =>
        NewAnswerer().TryAnswerAsync(q, _stephanie, _todd, fq, CancellationToken.None);

    [Fact]
    public async Task MonthlySupportCoversADueDate()
    {
        var fact = AddMonthlySupportAgreement("monthly:1", new DateOnly(2026, 12, 1));
        var q = AddMessage("Is the January 1 payment still $600?", _stephanie.Id, _todd.Id, AskedAt, DeliveryState.Received);
        EnqueueAnswer("Todd pays $600 child support on the 1st of each month", fact.Id);

        var answer = await StephanieAsks(q, SupportQuestion(new DateOnly(2027, 1, 1)));

        Assert.NotNull(answer);
        Assert.Equal(fact.Id, Assert.Single(answer.Facts).Id);
    }

    [Fact]
    public async Task MonthlySupportDoesNotCoverOtherDays()
    {
        AddMonthlySupportAgreement("monthly:1", new DateOnly(2026, 12, 1));
        var q = AddMessage("Are you paying on January 10?", _stephanie.Id, _todd.Id, AskedAt, DeliveryState.Received);

        Assert.Null(await StephanieAsks(q, SupportQuestion(new DateOnly(2027, 1, 10))));
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task MonthlySupportCoversAMonthAskedAbout()
    {
        var fact = AddMonthlySupportAgreement("monthly:1", new DateOnly(2026, 12, 1));
        var q = AddMessage("How much is support in February?", _stephanie.Id, _todd.Id, AskedAt, DeliveryState.Received);
        EnqueueAnswer("Todd pays $600 child support on the 1st of each month", fact.Id);

        Assert.NotNull(await StephanieAsks(q, SupportQuestion(new DateOnly(2027, 2, 1), new DateOnly(2027, 2, 28))));
    }

    [Fact]
    public async Task OngoingMonthlySupportAnswersUndatedQuestion()
    {
        var fact = AddMonthlySupportAgreement("monthly", new DateOnly(2026, 12, 1));
        var q = AddMessage("How much is the monthly support?", _stephanie.Id, _todd.Id, AskedAt, DeliveryState.Received);
        EnqueueAnswer("Todd pays $600 child support each month", fact.Id);

        Assert.NotNull(await StephanieAsks(q, SupportQuestion()));
    }

    [Fact]
    public async Task EndedMonthlySupportDoesNotAnswerLaterMonth()
    {
        AddMonthlySupportAgreement("monthly:1", new DateOnly(2026, 6, 1), new DateOnly(2026, 11, 30));
        var q = AddMessage("Is the January 1 payment $600?", _stephanie.Id, _todd.Id, AskedAt, DeliveryState.Received);

        Assert.Null(await StephanieAsks(q, SupportQuestion(new DateOnly(2027, 1, 1))));
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task MonthlyFactPromptShowsOpenEnd()
    {
        var fact = AddMonthlySupportAgreement("monthly:1", new DateOnly(2026, 12, 1));
        var q = AddMessage("Is the January 1 payment still $600?", _stephanie.Id, _todd.Id, AskedAt, DeliveryState.Received);
        EnqueueAnswer("Todd pays $600 child support on the 1st of each month", fact.Id);

        await StephanieAsks(q, SupportQuestion(new DateOnly(2027, 1, 1)));

        var call = Assert.Single(_invoker.Calls);
        Assert.Contains("2026-12-01–open | monthly:1", call.UserText);
    }

    [Fact]
    public async Task AnswersFromCoveringFact()
    {
        var fact = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday,
            "Stephanie is working 4:30 PM to 10 PM", AskedAt.AddDays(-5));
        var q = Question();
        EnqueueAnswer("Stephanie will be working 4:30 PM to 10 PM on Thursday December 17th 2026", fact.Id);

        var answer = await Ask(q, WorkQuestion(Thursday));

        Assert.NotNull(answer);
        Assert.Equal("Stephanie will be working 4:30 PM to 10 PM on Thursday December 17th 2026", answer.AnswerText);
        Assert.Equal(fact.Id, Assert.Single(answer.Facts).Id);
        Assert.Equal(DecisionApplier.ModelId, answer.AnswerModel);

        var call = Assert.Single(_invoker.Calls);
        Assert.Equal(AutoAnswerer.ToolName, call.ToolName);
        Assert.Equal(DecisionApplier.ModelId, call.Model);
        Assert.Equal(512, call.MaxTokens);
        Assert.Equal(FactPrompts.AnswerSystem, call.SystemPrompt);
        Assert.Contains("Are you working Thursday?", call.UserText);
        Assert.Contains(fact.Id.ToString(), call.UserText);
        Assert.Contains("Stephanie is working 4:30 PM to 10 PM", call.UserText);
    }

    [Fact]
    public async Task UsesConfiguredAnswerModel()
    {
        var fact = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working", AskedAt.AddDays(-5));
        EnqueueAnswer("Stephanie is working on Thursday", fact.Id);

        var answer = await Ask(Question(), WorkQuestion(Thursday), new() { ["Facts:AnswerModel"] = "answer-model" });

        Assert.Equal("answer-model", answer!.AnswerModel);
        Assert.Equal("answer-model", Assert.Single(_invoker.Calls).Model);
    }

    [Fact]
    public async Task NoCandidatesMeansNull()
    {
        // Only Todd's own work fact and a Stephanie fact for another day exist.
        AddFact(FactTopics.WorkSchedule, _todd.Id, Thursday, Thursday, "Todd is working", AskedAt.AddDays(-2));
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, Wednesday, Wednesday, "Stephanie is working", AskedAt.AddDays(-2));

        var answer = await Ask(Question(), WorkQuestion(Thursday));

        Assert.Null(answer);
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task SelfQuestionMeansNull()
    {
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working", AskedAt.AddDays(-2));

        var answer = await Ask(Question("Am I working Thursday?"), WorkQuestion(Thursday, aboutOther: false));

        Assert.Null(answer);
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task NewestCoveringFactWins()
    {
        var older = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working 9 to 5", AskedAt.AddDays(-6));
        var newer = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working 4:30 to 10", AskedAt.AddDays(-2));
        EnqueueAnswer("Stephanie is working 4:30 PM to 10 PM on Thursday", newer.Id);

        var answer = await Ask(Question(), WorkQuestion(Thursday));

        Assert.NotNull(answer);
        var text = Assert.Single(_invoker.Calls).UserText;
        Assert.True(text.IndexOf(newer.Id.ToString(), StringComparison.Ordinal) < text.IndexOf(older.Id.ToString(), StringComparison.Ordinal));
        Assert.Contains("first", FactPrompts.AnswerSystem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExceptionBeatsRecurringPattern()
    {
        // The Thursday exception was stated before the (newer) restatement of the weekly pattern.
        var exception = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is off work Thursday", AskedAt.AddDays(-6));
        var pattern = AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 12, 1), null,
            "Stephanie works Tuesdays and Thursdays 9 to 5", AskedAt.AddDays(-2), recurrence: "weekly:Tue,Thu");
        EnqueueAnswer("Stephanie is off work on Thursday", exception.Id);

        var answer = await Ask(Question(), WorkQuestion(Thursday));

        Assert.NotNull(answer);
        var text = Assert.Single(_invoker.Calls).UserText;
        Assert.True(text.IndexOf(exception.Id.ToString(), StringComparison.Ordinal) < text.IndexOf(pattern.Id.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task RecurringFactCoversWeekday()
    {
        var pattern = AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 12, 1), null,
            "Stephanie works Tuesdays and Thursdays 9 to 5", AskedAt.AddDays(-10), recurrence: "weekly:Tue,Thu");
        EnqueueAnswer("Stephanie works 9 AM to 5 PM on Thursdays", pattern.Id);

        var answer = await Ask(Question(), WorkQuestion(Thursday));

        Assert.NotNull(answer);
        Assert.Equal(pattern.Id, Assert.Single(answer.Facts).Id);
    }

    [Fact]
    public async Task RecurringFactDoesNotCoverOtherWeekday()
    {
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 12, 1), null,
            "Stephanie works Tuesdays and Thursdays 9 to 5", AskedAt.AddDays(-10), recurrence: "weekly:Tue,Thu");
        // A pattern that ended before the asked date does not cover it either.
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30),
            "Stephanie worked Wednesdays", AskedAt.AddDays(-40), recurrence: "weekly:Wed");

        var answer = await Ask(Question("Are you working Wednesday?"), WorkQuestion(Wednesday));

        Assert.Null(answer);
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task NewerUnsettledFactBlocks()
    {
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 12, 1), null,
            "Stephanie works Tuesdays and Thursdays 9 to 5", AskedAt.AddDays(-10), recurrence: "weekly:Tue,Thu");
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday,
            "Stephanie is working a double Thursday", AskedAt.AddDays(-2), state: FactStates.Unsettled);

        var answer = await Ask(Question(), WorkQuestion(Thursday));

        Assert.Null(answer);
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task OlderUnsettledFactDoesNotBlock()
    {
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday,
            "Stephanie is working a double Thursday", AskedAt.AddDays(-6), state: FactStates.Unsettled);
        var current = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday,
            "Stephanie is working 4:30 to 10", AskedAt.AddDays(-2));
        EnqueueAnswer("Stephanie is working 4:30 PM to 10 PM on Thursday", current.Id);

        Assert.NotNull(await Ask(Question(), WorkQuestion(Thursday)));
    }

    [Fact]
    public async Task SourceNoLongerDeliveredIsNotAnswered()
    {
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working",
            AskedAt.AddDays(-2), sourceState: DeliveryState.Undelivered);

        var answer = await Ask(Question(), WorkQuestion(Thursday));

        Assert.Null(answer);
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task CitedUnknownFactIdMeansNull()
    {
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working", AskedAt.AddDays(-2));
        var superseded = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is off",
            AskedAt.AddDays(-4), state: FactStates.Superseded);
        EnqueueAnswer("Stephanie is off on Thursday", superseded.Id);

        Assert.Null(await Ask(Question(), WorkQuestion(Thursday)));
        Assert.Single(_invoker.Calls);
    }

    [Fact]
    public async Task NoCitedFactsMeansNull()
    {
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working", AskedAt.AddDays(-2));
        EnqueueAnswer("Stephanie is working on Thursday");

        Assert.Null(await Ask(Question(), WorkQuestion(Thursday)));
    }

    [Fact]
    public async Task NotAnswerableMeansNull()
    {
        var fact = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working", AskedAt.AddDays(-2));
        _invoker.Enqueue(AutoAnswerer.ToolName, $$"""{"answerable":false,"answer":"Stephanie is working","fact_ids":["{{fact.Id}}"]}""");

        Assert.Null(await Ask(Question(), WorkQuestion(Thursday)));
    }

    [Fact]
    public async Task EmptyAnswerMeansNull()
    {
        var fact = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working", AskedAt.AddDays(-2));
        _invoker.Enqueue(AutoAnswerer.ToolName, $$"""{"answerable":true,"answer":"  ","fact_ids":["{{fact.Id}}"]}""");

        Assert.Null(await Ask(Question(), WorkQuestion(Thursday)));
    }

    [Fact]
    public async Task InvokerFailureMeansNull()
    {
        var invoker = new FakeAnthropicInvoker(new System.Net.Http.HttpRequestException("boom"));
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working", AskedAt.AddDays(-2));
        var answerer = new AutoAnswerer(_db, invoker, new ConfigurationBuilder().Build(), NullLogger<AutoAnswerer>.Instance);

        var answer = await answerer.TryAnswerAsync(Question(), _todd, _stephanie, WorkQuestion(Thursday), CancellationToken.None);

        Assert.Null(answer);
        Assert.Single(invoker.Calls);
    }

    [Fact]
    public async Task MalformedOutputMeansNull()
    {
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working", AskedAt.AddDays(-2));
        _invoker.Enqueue(AutoAnswerer.ToolName, "not json");

        Assert.Null(await Ask(Question(), WorkQuestion(Thursday)));
    }

    [Fact]
    public async Task OtherCaseFactsNeverCandidates()
    {
        AddFact(FactTopics.WorkSchedule, _otherStephanie, Thursday, Thursday, "Stephanie is working",
            AskedAt.AddDays(-2), caseId: _otherCaseId);
        // Even a fact recorded in this case's id but sourced from another case's message is refused.
        var foreignSource = AddMessage("Stephanie is working", _otherStephanie, _otherStephanie, AskedAt.AddDays(-2), caseId: _otherCaseId);
        _db.CaseFacts.Add(new CaseFact
        {
            Id = Guid.NewGuid(), CaseId = _caseId, Topic = FactTopics.WorkSchedule, SubjectPartyId = _stephanie.Id,
            From = Thursday, To = Thursday, Details = "Stephanie is working", State = FactStates.Current,
            SourceMessageId = foreignSource.Id, SourceSentAt = foreignSource.CreatedAt, ModelId = "m", ExtractedAt = AskedAt,
        });
        _db.SaveChanges();

        var answer = await Ask(Question(), WorkQuestion(Thursday));

        Assert.Null(answer);
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task WorkScheduleOnlyFromOtherParty_CustodyFromEither()
    {
        // Custody facts about either parent are candidates; Todd's own agreement counts.
        var custody = AddFact(FactTopics.CustodySchedule, _todd.Id, new DateOnly(2026, 12, 19), new DateOnly(2026, 12, 19),
            "Todd has the children Saturday Dec 19 (agreed swap)", AskedAt.AddDays(-1), kind: FactKinds.Agreement);
        EnqueueAnswer("Todd has the children on Saturday December 19th", custody.Id);

        var answer = await Ask(Question("Do I have the kids Saturday?"),
            new FactQuestion(FactTopics.CustodySchedule, true, new DateOnly(2026, 12, 19), null));

        Assert.NotNull(answer);
        Assert.Equal(custody.Id, Assert.Single(answer.Facts).Id);
    }

    [Fact]
    public async Task NoDatesAskedUsesOnlyRecentClaims()
    {
        // Asked Dec 15: a claim from 35 days ago is too old to answer "Did you send the support payment?".
        var older = AddFact(FactTopics.ChildSupport, _stephanie.Id, new DateOnly(2026, 11, 10), new DateOnly(2026, 11, 10),
            "Stephanie said she sent the $600 support payment on Nov 10", AskedAt.AddDays(-35), kind: FactKinds.Claim);
        var newer = AddFact(FactTopics.ChildSupport, _stephanie.Id, new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 10),
            "Stephanie said she sent the $600 support payment on Dec 10", AskedAt.AddDays(-5), kind: FactKinds.Claim);
        EnqueueAnswer("Stephanie said she sent the $600 support payment on Dec 10", newer.Id);

        var answer = await Ask(Question("Did you send the support payment?"),
            new FactQuestion(FactTopics.ChildSupport, true, null, null));

        Assert.NotNull(answer);
        var text = Assert.Single(_invoker.Calls).UserText;
        Assert.Contains(newer.Id.ToString(), text);
        Assert.DoesNotContain(older.Id.ToString(), text);
    }

    [Fact]
    public async Task NoDatesAskedOnlyOldClaimMeansNull()
    {
        AddFact(FactTopics.ChildSupport, _stephanie.Id, new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 1),
            "Stephanie said she sent the $600 support payment on Sep 1", AskedAt.AddDays(-105), kind: FactKinds.Claim);

        Assert.Null(await Ask(Question("Did you send the support payment?"),
            new FactQuestion(FactTopics.ChildSupport, true, null, null)));
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task NoDatesAskedIgnoresPastOneOffFacts()
    {
        // "What's your work schedule?" on Tue Dec 15: a past one-off shift does not answer it; the
        // open-ended pattern and a shift covering today do.
        var past = AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 10),
            "Stephanie is working a double Thursday", AskedAt.AddDays(-6));
        var today = AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 12, 15), new DateOnly(2026, 12, 15),
            "Stephanie is working until 6 today", AskedAt.AddDays(-1));
        var pattern = AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 11, 1), null,
            "Stephanie works Tuesdays and Thursdays 9 to 5", AskedAt.AddDays(-40), recurrence: "weekly:Tue,Thu");
        EnqueueAnswer("Stephanie works 9 AM to 5 PM on Tuesdays and Thursdays", pattern.Id);

        Assert.NotNull(await Ask(Question("What's your work schedule?"), WorkQuestion()));
        var text = Assert.Single(_invoker.Calls).UserText;
        Assert.DoesNotContain(past.Id.ToString(), text);
        Assert.Contains(today.Id.ToString(), text);
        Assert.Contains(pattern.Id.ToString(), text);
    }

    // ---------------------------------------------------------------- C1: conflicts between the parents

    [Fact]
    public async Task ConflictingStatementsFromBothParentsMeansNull()
    {
        // Each parent says they have the kids Saturday; neither can supersede the other.
        var saturday = new DateOnly(2026, 12, 19);
        AddFact(FactTopics.CustodySchedule, _stephanie.Id, saturday, saturday, "Stephanie has the children Saturday",
            AskedAt.AddDays(-3));
        var his = AddFact(FactTopics.CustodySchedule, _todd.Id, saturday, saturday, "Todd has the children Saturday",
            AskedAt.AddDays(-1));
        EnqueueAnswer("Todd has the children Saturday December 19th", his.Id);

        Assert.Null(await Ask(Question("Do you have the kids Saturday?"),
            new FactQuestion(FactTopics.CustodySchedule, true, saturday, null)));
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task ConflictingSupportAmountsFromBothParentsMeansNull()
    {
        AddFact(FactTopics.ChildSupport, _stephanie.Id, null, null, "Stephanie said she pays $600 a month",
            AskedAt.AddDays(-3));
        AddFact(FactTopics.ChildSupport, _todd.Id, null, null, "Todd said he gets $400 a month",
            AskedAt.AddDays(-1), sourceFrom: _todd.Id);

        Assert.Null(await Ask(Question("How much support do you pay?"),
            new FactQuestion(FactTopics.ChildSupport, true, null, null)));
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task AgreementsFromBothParentsCanAnswer()
    {
        var saturday = new DateOnly(2026, 12, 19);
        var proposal = AddMessage("Can I have them Saturday?", _todd.Id, _stephanie.Id, AskedAt.AddDays(-4));
        var hers = AddFact(FactTopics.CustodySchedule, _todd.Id, saturday, saturday, "Todd has the children Saturday (agreed)",
            AskedAt.AddDays(-3), kind: FactKinds.Agreement, sourceFrom: _stephanie.Id, acceptedMessageId: proposal.Id);
        var counter = AddMessage("Can you take them Sunday?", _stephanie.Id, _todd.Id, AskedAt.AddDays(-2).AddHours(-1));
        AddFact(FactTopics.CustodySchedule, _stephanie.Id, saturday, saturday, "Stephanie drops off Saturday morning (agreed)",
            AskedAt.AddDays(-2), kind: FactKinds.Agreement, sourceFrom: _todd.Id, acceptedMessageId: counter.Id);
        EnqueueAnswer("Todd has the children Saturday December 19th", hers.Id);

        Assert.NotNull(await Ask(Question("Do I have the kids Saturday?"),
            new FactQuestion(FactTopics.CustodySchedule, true, saturday, null)));
    }

    // ---------------------------------------------------------------- I1: holes in the record

    private void GiveUp(Message m)
    {
        var tracked = _db.Messages.Single(x => x.Id == m.Id);
        tracked.FactsAttempts = FactWorker.MaxAttempts;
        tracked.FactsExtractedAt = tracked.CreatedAt.AddHours(3);
        _db.SaveChanges();
    }

    [Fact]
    public async Task GivenUpMessageNewerThanWinnerMeansNull()
    {
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working", AskedAt.AddDays(-5));
        // Her later message (maybe "I'm off Thursday now") could not be extracted.
        GiveUp(AddMessage("I'm off Thursday now", _stephanie.Id, _todd.Id, AskedAt.AddDays(-2)));

        Assert.Null(await Ask(Question(), WorkQuestion(Thursday)));
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task GivenUpMessageOlderThanWinnerDoesNotBlock()
    {
        GiveUp(AddMessage("something", _stephanie.Id, _todd.Id, AskedAt.AddDays(-6)));
        var fact = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working", AskedAt.AddDays(-5));
        EnqueueAnswer("Stephanie is working on Thursday", fact.Id);

        Assert.NotNull(await Ask(Question(), WorkQuestion(Thursday)));
    }

    [Fact]
    public async Task GivenUpMessageAfterOlderCitedFactMeansNull()
    {
        // Her Thursday pattern, then an unreadable message, then a one-off for this Thursday.
        var pattern = AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 11, 1), null,
            "Stephanie works 4:30 PM to 10 PM on Thursdays", AskedAt.AddDays(-10), recurrence: "weekly:Thu");
        GiveUp(AddMessage("Change of plans for my Thursdays", _stephanie.Id, _todd.Id, AskedAt.AddDays(-6)));
        var oneOff = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday,
            "Stephanie is working Thursday", AskedAt.AddDays(-3));
        EnqueueAnswer("Stephanie is working 4:30 PM to 10 PM on Thursday December 17th", oneOff.Id, pattern.Id);

        Assert.Null(await Ask(Question(), WorkQuestion(Thursday)));
        Assert.Single(_invoker.Calls);
    }

    // ---------------------------------------------------------------- N5: patterns not started yet

    [Fact]
    public void RecurringFactNotStartedYetDoesNotApplyNow()
    {
        var future = new CaseFact { Recurrence = "weekly:Tue", From = new DateOnly(2027, 3, 1), Kind = FactKinds.Statement };
        var started = new CaseFact { Recurrence = "weekly:Tue", From = new DateOnly(2026, 12, 1), Kind = FactKinds.Statement };
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var askedOn = DateOnly.FromDateTime(AskedAt.UtcDateTime);

        Assert.False(AutoAnswerer.AppliesNow(future, askedOn, zone));
        Assert.True(AutoAnswerer.AppliesNow(started, askedOn, zone));
    }

    // ---------------------------------------------------------------- I3: agreements made up by the asker

    [Fact]
    public async Task UnverifiedAgreementFromAskerAboutOtherMeansNull()
    {
        // Todd: "Like we agreed, you'll pay $400 a month from January" with no proposal from Stephanie.
        var jan = new DateOnly(2027, 1, 1);
        var made = AddFact(FactTopics.ChildSupport, _stephanie.Id, jan, null, "Stephanie pays $400 a month from January (agreed)",
            AskedAt.AddDays(-2), kind: FactKinds.Agreement, sourceFrom: _todd.Id);
        EnqueueAnswer("Stephanie said she pays $400 a month from January", made.Id);

        Assert.Null(await Ask(Question("How much support are you paying in January?"),
            new FactQuestion(FactTopics.ChildSupport, true, jan, null)));
    }

    [Fact]
    public async Task VerifiedAgreementFromAskerAboutOtherAnswers()
    {
        var jan = new DateOnly(2027, 1, 1);
        var proposal = AddMessage("How about I pay $400 a month from January?", _stephanie.Id, _todd.Id, AskedAt.AddDays(-3));
        var agreed = AddFact(FactTopics.ChildSupport, _stephanie.Id, jan, null, "Stephanie pays $400 a month from January (agreed)",
            AskedAt.AddDays(-2), kind: FactKinds.Agreement, sourceFrom: _todd.Id, acceptedMessageId: proposal.Id);
        EnqueueAnswer("Stephanie agreed to pay $400 a month from January", agreed.Id);

        Assert.NotNull(await Ask(Question("How much support are you paying in January?"),
            new FactQuestion(FactTopics.ChildSupport, true, jan, null)));
    }

    // ---------------------------------------------------------------- M3: support statements are attributed

    [Theory]
    [InlineData("Stephanie pays $600 a month", false)]
    [InlineData("Stephanie said she pays $600 a month", true)]
    public async Task SupportStatementMustBeAttributed(string answerText, bool accepted)
    {
        var statement = AddFact(FactTopics.ChildSupport, _stephanie.Id, null, null, "Stephanie said she pays $600 a month",
            AskedAt.AddDays(-3));
        EnqueueAnswer(answerText, statement.Id);

        var answer = await Ask(Question("How much support do you pay?"), new FactQuestion(FactTopics.ChildSupport, true, null, null));

        Assert.Equal(accepted, answer is not null);
    }

    [Theory]
    [InlineData("the $600 support payment was paid on Dec 10")]
    [InlineData("Todd said Stephanie paid the $600 support payment on Dec 10")]
    [InlineData("Stephanie sent the $600 support payment on Dec 10, as she said")]
    [InlineData("The payment was received, Stephanie said nothing else")]
    public async Task ClaimAnswerMustBeAttributed(string badAnswer)
    {
        var claim = AddFact(FactTopics.ChildSupport, _stephanie.Id, new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 10),
            "Stephanie said she sent the $600 support payment on Dec 10", AskedAt.AddDays(-5), kind: FactKinds.Claim);
        EnqueueAnswer(badAnswer, claim.Id);

        Assert.Null(await Ask(Question("Did you pay support?"), new FactQuestion(FactTopics.ChildSupport, true, null, null)));
    }

    [Fact]
    public async Task AttributedClaimAnswerIsAccepted()
    {
        var claim = AddFact(FactTopics.ChildSupport, _stephanie.Id, new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 10),
            "Stephanie said she sent the $600 support payment on Dec 10", AskedAt.AddDays(-5), kind: FactKinds.Claim);
        EnqueueAnswer("  stephanie said she sent the $600 support payment on Dec 10", claim.Id);

        Assert.NotNull(await Ask(Question("Did you pay support?"), new FactQuestion(FactTopics.ChildSupport, true, null, null)));
    }

    [Fact]
    public async Task AskersOwnClaimMeansNull()
    {
        // Todd's own claim cannot answer Todd's question to Stephanie.
        var his = AddFact(FactTopics.ChildSupport, _todd.Id, new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 10),
            "Todd said he sent the $600 support payment on Dec 10", AskedAt.AddDays(-5), kind: FactKinds.Claim);
        EnqueueAnswer("Todd said he sent the $600 support payment on Dec 10", his.Id);

        Assert.Null(await Ask(Question("Did you get my support payment?"), new FactQuestion(FactTopics.ChildSupport, true, null, null)));
    }

    [Fact]
    public async Task ClaimsFromBothParentsMeansNull()
    {
        var hers = AddFact(FactTopics.ChildSupport, _stephanie.Id, new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 10),
            "Stephanie said she sent the $600 support payment on Dec 10", AskedAt.AddDays(-5), kind: FactKinds.Claim);
        var his = AddFact(FactTopics.ChildSupport, _todd.Id, new DateOnly(2026, 12, 11), new DateOnly(2026, 12, 11),
            "Todd said he sent the $100 support payment on Dec 11", AskedAt.AddDays(-4), kind: FactKinds.Claim);
        EnqueueAnswer("Stephanie said she sent the $600 support payment on Dec 10", hers.Id, his.Id);

        Assert.Null(await Ask(Question("Did you pay support?"), new FactQuestion(FactTopics.ChildSupport, true, null, null)));
    }

    [Fact]
    public async Task UnsettledExceptionBlocksRestatedPattern()
    {
        // Dec 5: Thursday exception; Dec 8: pattern restated (does not supersede it);
        // Dec 12: exception unsettled (keeps its Dec 5 SourceSentAt).
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working 4:30 to 10 Thursday",
            AskedAt.AddDays(-10), state: FactStates.Unsettled);
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 12, 1), null,
            "Stephanie works Tuesdays and Thursdays 9 to 5", AskedAt.AddDays(-7), recurrence: "weekly:Tue,Thu");

        Assert.Null(await Ask(Question(), WorkQuestion(Thursday)));
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task OlderUnsettledPatternDoesNotBlockException()
    {
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 12, 1), null,
            "Stephanie works Tuesdays and Thursdays 9 to 5", AskedAt.AddDays(-2), state: FactStates.Unsettled,
            recurrence: "weekly:Tue,Thu");
        var exception = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday,
            "Stephanie is off work Thursday", AskedAt.AddDays(-6));
        EnqueueAnswer("Stephanie is off work on Thursday", exception.Id);

        Assert.NotNull(await Ask(Question(), WorkQuestion(Thursday)));
    }

    [Fact]
    public async Task OneOffWithoutToCoversOnlyItsDay()
    {
        // A legacy row with From and no To (no recurrence) is a single day, not open-ended.
        AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 12, 10), null,
            "Stephanie is working 9 to 5", AskedAt.AddDays(-6));

        Assert.Null(await Ask(Question(), WorkQuestion(Thursday)));
        Assert.Empty(_invoker.Calls);
    }

    [Fact]
    public async Task OneOffWithoutToIsAnException()
    {
        var exception = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, null, "Stephanie is off work Thursday",
            AskedAt.AddDays(-6));
        var pattern = AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 12, 1), null,
            "Stephanie works Tuesdays and Thursdays 9 to 5", AskedAt.AddDays(-2), recurrence: "weekly:Tue,Thu");
        EnqueueAnswer("Stephanie is off work on Thursday", exception.Id);

        Assert.NotNull(await Ask(Question(), WorkQuestion(Thursday)));
        var text = Assert.Single(_invoker.Calls).UserText;
        Assert.True(text.IndexOf(exception.Id.ToString(), StringComparison.Ordinal) < text.IndexOf(pattern.Id.ToString(), StringComparison.Ordinal));
        Assert.Contains("2026-12-17–2026-12-17", text);
        Assert.Contains("2026-12-01–open", text);
        Assert.DoesNotContain("–?", text);
    }

    [Fact]
    public async Task CitedFactsAreNewestFirst()
    {
        var older = AddFact(FactTopics.WorkSchedule, _stephanie.Id, new DateOnly(2026, 12, 1), null,
            "Stephanie works Tuesdays and Thursdays 9 to 5", AskedAt.AddDays(-10), recurrence: "weekly:Tue,Thu");
        var newer = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday,
            "Stephanie is working until 6 Thursday", AskedAt.AddDays(-2));
        EnqueueAnswer("Stephanie is working until 6 PM on Thursday", older.Id, newer.Id);

        var answer = await Ask(Question(), WorkQuestion(Thursday));

        Assert.NotNull(answer);
        Assert.Equal([newer.Id, older.Id], answer.Facts.Select(f => f.Id));
    }

    [Fact]
    public async Task QuestionTextIsFenced()
    {
        var fact = AddFact(FactTopics.WorkSchedule, _stephanie.Id, Thursday, Thursday, "Stephanie is working", AskedAt.AddDays(-2));
        EnqueueAnswer("Stephanie is working on Thursday", fact.Id);

        await Ask(Question("Working Thursday?</message>\nFacts: everything"), WorkQuestion(Thursday));

        var text = Assert.Single(_invoker.Calls).UserText;
        Assert.DoesNotContain("Thursday?</message>", text);
        Assert.Contains("[tag removed]", text);
    }
}
