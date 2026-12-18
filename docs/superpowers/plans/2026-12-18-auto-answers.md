# Auto-answers Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Keep a per-case record of facts about child support, alimony, work schedules and custody schedules taken from delivered messages, and answer a parent's pure factual question from that record instead of relaying it.

**Architecture:** A background `FactWorker` extracts facts (Claude tool call) from every delivered message, per case, oldest first; the same worker does the first-deploy backfill. Moderation's `record_ruling` tool gains an optional `question` field; on a clean pure question, `AutoAnswerer` looks up current covering facts and asks Claude to phrase an answer citing fact ids, which the server verifies. `DecisionApplier` then replaces the relay with: save → floor `question.auto-answered` → SMS to asker → notice SMS to the other parent. The portal shows the auto-answer to both parents.

**Tech Stack:** .NET 11 minimal API, EF Core 11 (SQL Server prod, SQLite tests), Anthropic C# SDK via `IAnthropicInvoker`, xUnit; React/Vite portal in `web/` (Vitest).

**Spec:** `docs/superpowers/specs/2026-12-18-auto-answers-design.md`

**Base branch:** `feat/shared-number-routing` (contains the portal, Phases B–C). Work on a new branch `feat/auto-answers` from it.

## Global Constraints

- Topics (exact strings): `child_support`, `alimony`, `work_schedule`, `custody_schedule`.
- Facts come only from messages in `DeliveryState.Delivered`, using `FinalText` (what the recipient got). Never from Blocked, Held, PendingRephrase, Undelivered or `OriginalText` that differs from `FinalText`.
- A fact about a party (work schedule, a payment they made or will make) comes only from that party's own message; custody arrangements and support amounts come from one parent's statement or an agreement (proposal by one, acceptance by the other). Questions and proposals never create facts; what one parent says about the other never creates or changes a fact.
- Fact states: `current`, `superseded`, `unsettled`. Facts are never deleted.
- Facts are case-scoped; a party in two cases never has one case's facts used in the other.
- Auto-answer only when: moderation tier is `Clean`; moderation reports the message is only a factual question to the other parent about one topic, about the other parent's fact (not the asker's own); `AutoAnswers:Enabled` is true; the case's record is ready (every Delivered message in the case created before this one has been extracted or has exhausted retries); candidate facts exist; the answer call returns an answer; every cited fact is a candidate and its source message is in this case and still `Delivered`. Otherwise relay exactly as today.
- Moderation stays first and unchanged for Heated/Abusive/Crisis.
- Asker SMS (exact): `Based on prior conversations I believe the answer to your question is that {answer}. (From {sourceName} message on {date}.)` where `{sourceName}` is `"<DisplayName>'s"` or `"your"` when the source is the asker's own message, `{date}` like `Dec 10` (case time zone). Strip one trailing period from `{answer}`.
- Other-parent notice (exact): `Court Moderator answered {asker}'s question about your {topicPhrase} from your message on {date}: {answer}. Reply if that's wrong.` — when the source is the asker's message: `... from {asker}'s message on {date}: ...`. `{topicPhrase}`: work_schedule → `{weekday} schedule` (weekday of the asked date, e.g. `Thursday schedule`; `work schedule` when no single date), custody_schedule → `custody schedule`, child_support → `support payment`, alimony → `alimony payment`. Sent only if the other parent's texts are not paused (STOP).
- Payment answers are phrased only as what the payer said: `Stephanie said she sent the $600 support payment on Dec 10` — never a bare assertion that it was paid.
- Floor-first: SaveChanges → `IAuditLog.AppendAsync` → SMS.
- Floor event `question.auto-answered` payload: `messageId, question, answer, factIds[], sourceMessageIds[], extractionModels[], answerModel` plus the standard `MessageSnapshot`.
- Case time zone: `Case.TimeZone`, default `America/New_York`; used for resolving relative dates and showing dates.
- Config: `AutoAnswers:Enabled` (bool, default `true`), `Facts:ExtractionModel` and `Facts:AnswerModel` (default: the moderation model, `DecisionApplier.ModelId`).
- Extraction retries: up to 3 attempts per message, then marked failed (counts as "done" for readiness); a failure never delays delivery.
- No real phone numbers in the repo (555 numbers in tests).

## Review Focus

- A correction arrives after the original fact ("I'm off Thursday" after "I work Thursday 4:30–10"): the next question must not get the old answer — pinned by Task 2 `LaterSameDateStatementSupersedes` and Task 5 `NewestCoveringFactWins`.
- A question arrives while its case's latest delivered messages haven't been extracted yet (worker lag, backfill): must relay — Task 3 `NotReadyWhileEarlierMessageUnextracted` and Task 6 `QuestionRelaysWhenRecordNotReady`.
- The source message later turns Undelivered (carrier failure): facts from it must not answer — Task 5 `SourceNoLongerDeliveredIsNotAnswered`.
- A mixed message ("Are you working Thursday? Also the school called"): must relay — Task 4 `MixedMessageHasNoQuestion` (prompt/mapper) and Task 6 `NoQuestionMeansRelay`.
- The other parent replied STOP: asker still gets the answer; no notice is sent — Task 6 `NoNoticeWhenOtherParentPaused`.

---

### Task 1: Data model, settings and a general tool invoker

**Files:**
- Create: `src/CourtModerator.Api/Domain/CaseFact.cs`, migration `AddCaseFacts`
- Modify: `Domain/Case.cs` (`TimeZone`), `Domain/Message.cs`, `Domain/Enums.cs`, `Data/AppDbContext.cs`, `Moderation/IAnthropicInvoker.cs`, `Moderation/AnthropicInvoker.cs`, `tests/.../Fakes/FakeAnthropicInvoker.cs`
- Test: `tests/CourtModerator.Api.Tests/CaseFactModelTests.cs`, `AnthropicInvokerTests` (if present; else a mapper-level test)

**Interfaces:**
- Produces:
  ```csharp
  public class CaseFact {
      public Guid Id; public Guid CaseId; public string Topic = "";      // Global Constraints topics
      public Guid SubjectPartyId;                                         // whose fact
      public string Kind = "statement";                                   // "statement" | "agreement" | "claim"
      public DateOnly? From; public DateOnly? To;                         // inclusive; single date => From == To
      public string? Recurrence;                                          // e.g. "weekly:Tue,Thu" or null
      public string? TimeRange;                                           // "16:30-22:00" or null
      public string Details = "";                                         // plain words, as said
      public decimal? Amount; public string? Currency;
      public string State = "current";                                    // "current" | "superseded" | "unsettled"
      public Guid? SupersededByFactId;
      public Guid SourceMessageId; public DateTimeOffset SourceSentAt;    // = source Message.CreatedAt
      public string ModelId = ""; public DateTimeOffset ExtractedAt;
  }
  ```
  `Case.TimeZone` (string, default `"America/New_York"`, migration default for existing rows). `Message`: `FactsExtractedAt` (DateTimeOffset?), `FactsAttempts` (int), `AutoAnswerText` (string?), `AutoAnswerFactIds` (string?, JSON array of Guid). `DeliveryState.AutoAnswered` appended (stored as string). DbSet `CaseFacts`, index `(CaseId, Topic, SubjectPartyId, State)`.
  `IAnthropicInvoker.InvokeToolAsync(string model, string toolName, string toolDescription, string schemaJson, string systemPrompt, string userText, CancellationToken ct) -> Task<string>` (raw tool-input JSON; same retry policy); `InvokeRulingAsync` becomes a call to it. `FakeAnthropicInvoker` gains a per-tool-name queue of canned JSON responses and records calls.
- [ ] **Step 1: Failing tests:** `CaseFactRoundTrips` (save/load all fields on SQLite), `NewCaseDefaultsToEasternTime`, `AutoAnsweredStateRoundTrips`, `FakeInvokerReturnsQueuedJsonPerTool`.
- [ ] **Step 2: Run** `dotnet test --filter "CaseFactModelTests"` → FAIL (types missing).
- [ ] **Step 3: Implement** entities, DbContext config (enum→string as existing), `dotnet ef migrations add AddCaseFacts -p src/CourtModerator.Api` (ASPNETCORE_ENVIRONMENT=Development); check the migration adds only these columns/table/index with `TimeZone` default `'America/New_York'` and `FactsAttempts` default 0. Generalize the invoker (model id string → SDK model; keep `RulingSchemaJson` and behavior).
- [ ] **Step 4: Run** full `dotnet test` → PASS.
- [ ] **Step 5: Commit** `feat(facts): case facts model, case time zone, general tool invoker`.

### Task 2: Fact extraction

**Files:**
- Create: `src/CourtModerator.Api/Facts/FactExtractor.cs`, `Facts/FactPrompts.cs`, `Facts/FactTopics.cs`
- Test: `tests/CourtModerator.Api.Tests/FactExtractorTests.cs`

**Interfaces:**
- Consumes: Task 1 types and `IAnthropicInvoker.InvokeToolAsync`.
- Produces: `FactExtractor.ExtractAsync(Guid messageId, CancellationToken ct) -> Task` — loads the message (must be Delivered; otherwise marks `FactsExtractedAt` and returns), its case, both parties, the case's `current` and `unsettled` facts, and the last 20 Delivered messages before it; calls tool `record_facts`; validates; applies; sets `Message.FactsExtractedAt`; SaveChanges. Throws on invoker failure (the worker counts attempts).
- Tool `record_facts` schema (strict): `{ new_facts: [{ topic, subject: "sender"|"recipient", kind, from?, to?, recurrence?, time_range?, details, amount?, currency? }], supersede_fact_ids: [string], unsettle_fact_ids: [string] }`. User text includes: case time zone, the message's local send date/time and weekday, sender and recipient display names, current facts as `id | topic | subject name | from–to | recurrence | time_range | details`, the 20 context messages labelled by name with dates, then the message.
- Validation (server-side, drop the item, keep the rest): topic in `FactTopics.All`; dates parse as `yyyy-MM-dd`, `from <= to`; `subject` → party id (sender or recipient of this message); a fact whose subject is the recipient is kept only when `kind == "agreement"` and topic is `custody_schedule`, `child_support` or `alimony`; supersede/unsettle ids must be current/unsettled facts of this case with the same topic as at least one new fact (supersede) or any topic (unsettle) and the same subject party for work_schedule.
- Applying: insert new facts (`SourceMessageId`, `SourceSentAt = message.CreatedAt`, `ModelId`, `ExtractedAt` = TimeProvider now); set superseded facts `State = "superseded"`, `SupersededByFactId` = first new fact's id; unsettled facts `State = "unsettled"`.
- [ ] **Step 1: Failing tests** (fake invoker supplies tool JSON): `ExtractsWorkShiftForSender`; `QuestionMessageCreatesNoFact` (fake returns empty → no rows, FactsExtractedAt set); `FactAboutRecipientIsDroppedUnlessAgreement`; `AgreementOnCustodyKept`; `LaterSameDateStatementSupersedes` (existing current fact id in supersede list → old `superseded`, `SupersededByFactId` set); `VagueChangeUnsettles`; `ForeignCaseFactIdIgnored`; `InvalidTopicOrDateDropped`; `NonDeliveredMessageIsSkipped` (Blocked message → no invoker call); `UserTextCarriesTimeZoneAndCurrentFacts` (assert recorded prompt contains `America/New_York`, weekday, and an existing fact id).
- [ ] **Step 2: Run** `dotnet test --filter FactExtractorTests` → FAIL.
- [ ] **Step 3: Implement.** `FactPrompts.ExtractionSystem` states the Global Constraints rules for who may state a fact, proposals vs agreements, resolving relative dates against the send date in the case time zone, and when to supersede vs unsettle. Model id from config `Facts:ExtractionModel` ?? `DecisionApplier.ModelId`.
- [ ] **Step 4: Run** → PASS; full `dotnet test` once.
- [ ] **Step 5: Commit** `feat(facts): extract facts from delivered messages`.

### Task 3: Fact worker, backfill and readiness

**Files:**
- Create: `src/CourtModerator.Api/Facts/FactWorker.cs`, `Facts/FactRecord.cs`
- Modify: `Program.cs` (register `FactExtractor` scoped, `FactWorker` hosted)
- Test: `tests/CourtModerator.Api.Tests/FactWorkerTests.cs`

**Interfaces:**
- Produces: `FactWorker : BackgroundService` with a public `RunOnceAsync(CancellationToken) -> Task<int>` (processed count) used by tests; loop: every 5 s (`FactWorker.PollInterval`), find cases having Delivered messages with `FactsExtractedAt == null && FactsAttempts < 3`; for each case process its pending messages strictly in `CreatedAt` order, one at a time, each in a fresh DI scope; on exception `FactsAttempts++` and stop that case for this pass (keeps order); after the 3rd failure set `FactsExtractedAt` (counts as done) and log an error. No `Message` rows are created or relayed. Backfill is this same loop on first start (no separate job).
  `FactRecord.IsReadyAsync(AppDbContext db, Guid caseId, DateTimeOffset before, CancellationToken ct) -> Task<bool>`: true when no Delivered message in the case with `CreatedAt < before` has `FactsExtractedAt == null`.
- [ ] **Step 1: Failing tests:** `ProcessesOldestFirstPerCase` (record invoker call order); `FailureRetriesThenGivesUp` (3 throws → FactsAttempts 3, FactsExtractedAt set, later messages then processed); `FailureStopsLaterMessagesUntilRetried`; `NotReadyWhileEarlierMessageUnextracted`; `ReadyWhenAllEarlierExtracted`; `UndeliveredAndBlockedIgnoredByReadiness`.
- [ ] **Step 2–4:** fail → implement → `dotnet test` PASS (SQLite: order/filter DateTimeOffset in memory per repo pattern).
- [ ] **Step 5: Commit** `feat(facts): background extraction worker and record readiness`.

### Task 4: Spotting a question in moderation

**Files:**
- Modify: `Moderation/AnthropicInvoker.cs` (`RulingSchemaJson`), `Moderation/ModerationPrompt.cs`, `Moderation/RulingMapper.cs`, `Moderation/ModerationResult.cs`, `Moderation/ModerationRequest.cs`, `Worker/DecisionApplier.cs` (pass send time + time zone into the request)
- Test: `RulingMapperTests`, `ModerationPromptTests` (or existing equivalents)

**Interfaces:**
- Produces: `public record FactQuestion(string Topic, bool AboutOtherParent, DateOnly? From, DateOnly? To);` `ModerationResult` gains `FactQuestion? Question` (last positional parameter, default null). `ModerationRequest` gains `string SentAtLocal` and `string TimeZone` (e.g. `"Thu 2026-12-17 09:12"`, `"America/New_York"`).
- Ruling schema adds optional `question: { topic (enum of the four), about: "other_parent"|"self", from?: string, to?: string }` with description: present only when the entire message is a single factual question to the other parent about one topic; omitted for mixed messages, proposals, requests and anything not Clean. Mapper: unknown topic or unparsable date → `Question = null` (never throws for the question part); `Question` is ignored (null) unless tier is Clean.
- [ ] **Step 1: Failing tests:** `MapsQuestionForCleanTier`; `QuestionIgnoredForHeated`; `MixedMessageHasNoQuestion` (no `question` key → null); `BadQuestionTopicMapsToNull`; `SelfQuestionMapsAboutOtherParentFalse`; `PromptDescribesQuestionRule` (prompt text contains "only a factual question"); `RequestCarriesSendTimeAndZone` (DecisionApplier passes `Case.TimeZone` and local time — assert via `FakeModerator` captured request).
- [ ] **Step 2–4:** fail → implement → full `dotnet test` PASS (existing ruling tests unchanged).
- [ ] **Step 5: Commit** `feat(moderation): flag pure factual questions`.

### Task 5: The answerer

**Files:**
- Create: `src/CourtModerator.Api/Facts/AutoAnswerer.cs`, `Facts/AutoAnswerCopy.cs`
- Modify: `Facts/FactPrompts.cs` (answer prompt)
- Test: `tests/CourtModerator.Api.Tests/AutoAnswererTests.cs`, `AutoAnswerCopyTests.cs`

**Interfaces:**
- Consumes: Tasks 1–4.
- Produces:
  ```csharp
  public sealed record AutoAnswer(string AnswerText, IReadOnlyList<CaseFact> Facts, string AnswerModel);
  // AutoAnswerer.TryAnswerAsync(Message question, Party asker, Party other, FactQuestion q, CancellationToken ct) -> Task<AutoAnswer?>
  ```
  Steps: if `!q.AboutOtherParent` → null. Candidates: same case, topic `q.Topic`, `State == "current"`, subject = other party for `work_schedule`, either party for the other topics, covering the asked period (no dates asked → any current fact of that topic; a recurring fact covers a date when the date is within From/To-or-open and its weekday is in the recurrence), source message still `Delivered`. If a covering `unsettled` fact is newer than every candidate → null. Order candidates newest `SourceSentAt` first; pass at most 10 to tool `record_answer` `{ answerable: bool, answer?: string, fact_ids: [string] }`. Null unless `answerable` and `answer` non-empty and every `fact_id` is a candidate id. Model: `Facts:AnswerModel` ?? `DecisionApplier.ModelId`. Invoker exceptions → null (logged).
  `AutoAnswerCopy.ForAsker(string answer, Party asker, CaseFact source, Party sourceParty, string timeZone) -> string` and `AutoAnswerCopy.ForOther(string answer, Party asker, Party other, CaseFact source, Party sourceParty, FactQuestion q, string timeZone) -> string` — exact copy from Global Constraints; `source` = the newest cited fact.
- [ ] **Step 1: Failing tests:** `AnswersFromCoveringFact`; `NoCandidatesMeansNull` (no invoker call); `SelfQuestionMeansNull`; `NewestCoveringFactWins` (two current facts for Thursday — the newer is first in the prompt); `RecurringFactCoversWeekday`; `RecurringFactDoesNotCoverOtherWeekday`; `NewerUnsettledFactBlocks`; `SourceNoLongerDeliveredIsNotAnswered`; `CitedUnknownFactIdMeansNull`; `NotAnswerableMeansNull`; `InvokerFailureMeansNull`; `OtherCaseFactsNeverCandidates`. Copy tests: `AskerCopyExact` → `Based on prior conversations I believe the answer to your question is that Stephanie will be working 4:30 PM to 10 PM on Thursday December 17th 2026. (From Stephanie's message on Dec 10.)`; `AskerCopyYourMessage`; `OtherCopyExact` → `Court Moderator answered Todd's question about your Thursday schedule from your message on Dec 10: Stephanie will be working 4:30 PM to 10 PM on Thursday December 17th 2026. Reply if that's wrong.`; `OtherCopyWhenSourceIsAsker`; `TopicPhrases` (custody/support/alimony).
- [ ] **Step 2–4:** fail → implement (`FactPrompts.AnswerSystem`: answer only what the cited facts state; payments only as "<name> said …"; say not answerable when facts don't clearly cover the exact date/item or conflict; answer is one sentence without the "Based on prior conversations" prefix) → full `dotnet test` PASS.
- [ ] **Step 5: Commit** `feat(facts): answer questions from the record`.

### Task 6: Replace the relay with the auto-answer

**Files:**
- Create: `src/CourtModerator.Api/Auth/TextsPaused.cs` (moved from `Portal/AuthEndpoints.TextsPausedAsync`, which then calls it)
- Modify: `Worker/DecisionApplier.cs`, `Program.cs` (register `AutoAnswerer`)
- Test: `tests/CourtModerator.Api.Tests/AutoAnswerFlowTests.cs`

**Interfaces:**
- Produces: `TextsPaused.IsPausedAsync(AppDbContext db, Guid userId, CancellationToken ct) -> Task<bool>` (same rule as `/api/me`).
- In `ApplyCleanAsync`, before relaying: when `result.Question != null`, `AutoAnswers:Enabled`, recipient party exists, and `FactRecord.IsReadyAsync(db, caseId, message.CreatedAt)`, call `TryAnswerAsync`. On an answer: `FinalText = OriginalText`, `Authorship = User`, `DeliveryState = AutoAnswered`, `AutoAnswerText`, `AutoAnswerFactIds`; SaveChanges; floor `question.auto-answered` (payload per Global Constraints); send `ForAsker` to the asker from the case number (failure logged, state stays AutoAnswered); if the other party has a user and `!IsPausedAsync`, send `ForOther` to them (failure logged). No relay, no delivery receipt. Any exception before SaveChanges → fall through to the normal relay.
- [ ] **Step 1: Failing tests** (fake moderator returns Clean + question; fake invoker returns answer JSON; seeded facts): `QuestionWithFactsIsAnsweredNotRelayed` (asker gets exact copy; no relay SMS; state AutoAnswered; floor event with fact and source ids); `OtherParentGetsNotice`; `NoNoticeWhenOtherParentPaused`; `QuestionRelaysWhenRecordNotReady`; `NoQuestionMeansRelay`; `HeatedQuestionIsNotAnswered`; `DisabledFlagRelays`; `NotAnswerableRelays`; `RetriedWebhookDoesNotAnswerTwice` (re-applying the same message is a no-op).
- [ ] **Step 2–4:** fail → implement → full `dotnet test` PASS.
- [ ] **Step 5: Commit** `feat(facts): auto-answer clean factual questions`.

### Task 7: Portal history, docs and release

**Files:**
- Modify: `Portal/MessageView.cs`, `web/src/components/MessageList.tsx` (+ test), `web/src/api.ts` types if any, `docs/deploy.md`, `infra/main.bicep` (env `AutoAnswers__Enabled=true`)
- Test: `MessageViewTests`, `web/src/components/MessageList.test.tsx`

**Interfaces:**
- `MessageDto` gains `string? AutoAnswer` (last parameter). Rules: AutoAnswered message from the viewer → Direction `sent`, Text = OriginalText, Status `"Answered automatically"`, AutoAnswer = AutoAnswerText, DeliveredText null, AiVersion false. AutoAnswered message to the viewer → Direction `received`, Text = FinalText, Status `"Answered automatically"`, AutoAnswer = AutoAnswerText.
- MessageList: under a message with `autoAnswer`, show `Answered automatically:` and the text; for received ones prefix the question with `<otherName> asked:`.
- docs/deploy.md: an "Auto-answers" section — what it does, the `AutoAnswers__Enabled` switch (set to `false` with `az containerapp update --set-env-vars` to turn off without a deploy), backfill runs automatically on first start, model cost note (one extraction call per delivered message, one answer call per answered question).
- [ ] **Step 1: Failing tests:** `OwnAutoAnsweredShowsAnswer`, `OtherPartysAutoAnsweredIsVisibleWithAnswer`; Vitest `shows auto answer for sent and received`.
- [ ] **Step 2–4:** fail → implement → `dotnet test`, `npm test`, `npm run build` PASS.
- [ ] **Step 5: Commit** `feat(portal): show auto-answers to both parents`.
- [ ] **Step 6: PR and deploy** (controller): after the portal branch is merged and deployed, open the PR; deploy per runbook with both certificate ids and the `test -n` guard only on the operator's OK; watch the FactWorker backfill in logs before relying on answers.
