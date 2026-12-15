# Court Moderator Backend Core Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the moderated SMS relay core — inbound text in, a Claude ruling on tone and relevance, and a delivered / rewritten / blocked / held outcome recorded to a tamper-evident floor.

**Architecture:** One ASP.NET Core Web API (monolith). The Twilio inbound webhook validates the request, resolves the case and sender, enqueues the message on an in-process channel, and returns immediately. A hosted background worker drains the queue, calls the moderator, applies the admit/block/hold/rephrase decision, relays via Twilio, and appends to an append-only hashed audit log. External services (Claude, Twilio) sit behind interfaces and are faked in tests.

**Tech Stack:** .NET 11, ASP.NET Core, EF Core 11 (Azure SQL; SQLite for tests), `System.Threading.Channels` + `BackgroundService`, Twilio .NET SDK, Anthropic HTTP API (model `claude-opus-4-8`), xUnit + `WebApplicationFactory`.

**Spec:** `docs/superpowers/specs/2026-12-14-court-moderator-bot-design.md`

## Global Constraints

- Target framework: **net11.0** (matches installed SDK 11.0.100). Nullable reference types **enabled**; warnings-as-errors on.
- Exactly **two parties per case**; **one shared Twilio number per case**.
- All phone numbers stored and compared in **E.164** format.
- Secrets (Twilio auth token, Anthropic API key, DB connection) are read from configuration bound to **Azure Key Vault** in production; never hard-coded, never committed.
- Moderation model id: **`claude-opus-4-8`**.
- Moderation tiers: **Clean, Heated, Abusive, OffTopic, Crisis**.
- Evidentiary floor is **append-only and hashed**; delivered messages and blocked abusive/crisis attempts are always recorded; nothing is ever deleted or updated in the floor.
- Fail mode: if moderation cannot complete, the message is **Held**, never delivered unmoderated.
- A blocked message produces **no notification to the recipient**.
- Relevance scope: support, alimony, children, scheduling/logistics. Rule: a past fact bearing on a current obligation passes; a past wrong raised to wound is blocked.

## Review Focus

- **Twilio signature invalid/missing** on `/sms/inbound` → request rejected `403`, nothing enqueued (Task 7).
- **Inbound `From` not a party on that case line** → not relayed, logged, no crash (Task 7).
- **Moderator throws/times out after retries** → message ends in `Held`, recipient and sender channels receive nothing abusive (Task 8).
- **Duplicate Twilio webhook delivery** (same `MessageSid`) → message processed once, not relayed twice (Task 7).
- **Audit entry written then the row's payload altered in the DB** → hash-chain verification reports tampering (Task 3).

---

### Task 1: Solution scaffold + health endpoint

**Files:**
- Create: `CourtModerator.sln`, `src/CourtModerator.Api/CourtModerator.Api.csproj`, `src/CourtModerator.Api/Program.cs`
- Test: `tests/CourtModerator.Api.Tests/CourtModerator.Api.Tests.csproj`, `tests/CourtModerator.Api.Tests/HealthEndpointTests.cs`

**Interfaces:**
- Produces: a runnable `WebApplication`; `GET /health` → `200` body `"ok"`. `Program` is `public partial class` so `WebApplicationFactory<Program>` can host it.

- [ ] **Step 1:** Write `HealthEndpointTests.ReturnsOk` using `WebApplicationFactory<Program>`: `GET /health` returns `200` and body `"ok"`.
- [ ] **Step 2:** Run it; expect FAIL (no app yet).
- [ ] **Step 3:** Scaffold the solution, API project (nullable + warnings-as-errors), map `GET /health`, add the test project referencing the API.
- [ ] **Step 4:** Run; expect PASS.
- [ ] **Step 5:** Commit `chore: scaffold API solution with health endpoint`.

---

### Task 2: Domain entities + DbContext + initial migration

**Files:**
- Create: `src/CourtModerator.Api/Domain/Case.cs`, `Party.cs`, `CaseNumber.cs`, `Message.cs`, `ModerationDecision.cs`, `Enums.cs`
- Create: `src/CourtModerator.Api/Data/AppDbContext.cs`
- Test: `tests/CourtModerator.Api.Tests/PersistenceTests.cs`

**Interfaces:**
- Produces:
  - `enum PartyRole { Inviter, Invitee }`
  - `enum MessageTier { Clean, Heated, Abusive, OffTopic, Crisis }`
  - `enum Authorship { User, Ai }`
  - `enum DeliveryState { Delivered, Blocked, Held, PendingRephrase }`
  - `Case { Guid Id; DateTimeOffset CreatedAt; CaseStatus Status; List<Party> Parties; CaseNumber Number; }`
  - `Party { Guid Id; Guid CaseId; string DisplayName; string PhoneE164; PartyRole Role; }`
  - `CaseNumber { Guid Id; Guid CaseId; string TwilioNumberE164; string MessagingServiceSid; }`
  - `Message { Guid Id; Guid CaseId; Guid FromPartyId; Guid? ToPartyId; string? ProviderMessageSid; string OriginalText; string? FinalText; Authorship Authorship; MessageTier? Tier; DeliveryState DeliveryState; DateTimeOffset CreatedAt; DateTimeOffset? DeliveredAt; }`
  - `ModerationDecision { Guid Id; Guid MessageId; MessageTier Tier; bool Relevant; string Rationale; string? SuggestedRewrite; string ModelId; string RawJson; DateTimeOffset CreatedAt; }`
  - `AppDbContext` with `DbSet`s for all of the above; unique index on `CaseNumber.TwilioNumberE164` and on `Message.ProviderMessageSid`.

- [ ] **Step 1:** Write `PersistenceTests.CanRoundTripCaseWithTwoPartiesAndNumber` against SQLite (`Microsoft.Data.Sqlite` in-memory): save a `Case` with two `Party` rows (Inviter + Invitee, distinct `PhoneE164`) and a `CaseNumber`; reload and assert all fields.
- [ ] **Step 2:** Write `PersistenceTests.DuplicateProviderSidRejected`: two `Message` rows with the same non-null `ProviderMessageSid` → `SaveChanges` throws.
- [ ] **Step 3:** Run both; expect FAIL (types missing).
- [ ] **Step 4:** Add entities, enums, `AppDbContext` with the indexes above, and register `AppDbContext` (Azure SQL provider in `Program`, overridable in tests).
- [ ] **Step 5:** Run; expect PASS.
- [ ] **Step 6:** Add the initial EF migration (`InitialCreate`).
- [ ] **Step 7:** Commit `feat: domain model and EF Core context`.

---

### Task 3: Append-only hashed audit floor

**Files:**
- Create: `src/CourtModerator.Api/Floor/AuditEntry.cs`, `IAuditLog.cs`, `HashChainAuditLog.cs`
- Test: `tests/CourtModerator.Api.Tests/AuditLogTests.cs`

**Interfaces:**
- Produces:
  - `AuditEntry { long Seq; string EventType; string PayloadJson; string PrevHash; string Hash; DateTimeOffset CreatedAt; }` (DbSet added to `AppDbContext`; migration updated).
  - `interface IAuditLog { Task<AuditEntry> AppendAsync(string eventType, object payload, CancellationToken ct); Task<bool> VerifyAsync(CancellationToken ct); IAsyncEnumerable<AuditEntry> ReadAsync(Guid caseId, CancellationToken ct); }`
  - `HashChainAuditLog`: `Hash = SHA256(PrevHash + Seq + EventType + PayloadJson + CreatedAt)`; first entry's `PrevHash` = `"GENESIS"`. No update/delete paths exist.

- [ ] **Step 1:** Write `AuditLogTests.AppendChainsHashes`: append three events; each `PrevHash` equals the prior `Hash`; `Seq` is monotonic.
- [ ] **Step 2:** Write `AuditLogTests.VerifyDetectsTampering`: append two; mutate the first row's `PayloadJson` directly; `VerifyAsync` returns `false`.
- [ ] **Step 3:** Write `AuditLogTests.VerifyPassesWhenIntact`: append two; `VerifyAsync` returns `true`.
- [ ] **Step 4:** Run; expect FAIL.
- [ ] **Step 5:** Implement `AuditEntry`, `IAuditLog`, `HashChainAuditLog`; add DbSet + migration; register in DI.
- [ ] **Step 6:** Run; expect PASS.
- [ ] **Step 7:** Commit `feat: append-only hashed audit floor`.

---

### Task 4: Moderation contract + fake

**Files:**
- Create: `src/CourtModerator.Api/Moderation/ModerationRequest.cs`, `ModerationResult.cs`, `IModerator.cs`
- Create: `tests/CourtModerator.Api.Tests/Fakes/FakeModerator.cs`
- Test: `tests/CourtModerator.Api.Tests/ModerationContractTests.cs`

**Interfaces:**
- Produces:
  - `record ModerationRequest(string Text, IReadOnlyList<string> RecentContext);`
  - `record ModerationResult(MessageTier Tier, bool Relevant, string Rationale, string? SuggestedRewrite);`
  - `interface IModerator { Task<ModerationResult> ModerateAsync(ModerationRequest request, CancellationToken ct); }`
  - `FakeModerator` with a settable `Func<ModerationRequest, ModerationResult>` for scripted outcomes (used by later tasks' tests).

- [ ] **Step 1:** Write `ModerationContractTests.FakeReturnsScriptedResult`: configure `FakeModerator` to return a `Crisis`/not-relevant result for input `"I'll hurt you"`, assert the returned record matches.
- [ ] **Step 2:** Run; expect FAIL.
- [ ] **Step 3:** Add the records, interface, and `FakeModerator`.
- [ ] **Step 4:** Run; expect PASS.
- [ ] **Step 5:** Commit `feat: moderation contract and fake`.

---

### Task 5: Claude moderator implementation

**Files:**
- Create: `src/CourtModerator.Api/Moderation/ClaudeModerator.cs`, `ModerationPrompt.cs`
- Test: `tests/CourtModerator.Api.Tests/ClaudeModeratorTests.cs`

**Interfaces:**
- Consumes: `IModerator`, `ModerationRequest/Result` (Task 4); an injected `HttpClient` (named client `"anthropic"`).
- Produces: `ClaudeModerator : IModerator`. Calls the Anthropic Messages API with model `claude-opus-4-8`, forcing a single tool call `record_ruling` whose JSON schema is `{ tier: enum[Clean,Heated,Abusive,OffTopic,Crisis], relevant: bool, rationale: string, suggested_rewrite: string|null }`. Parses that tool input into `ModerationResult`. On HTTP/parse failure or after retries, **throws** (the worker turns that into `Held`). `ModerationPrompt.System` holds the rubric: the tiers, the relevance scope, and the past-fact-vs-past-wrong rule — exact wording copied from the spec's Goals.

- [ ] **Step 1:** Write `ClaudeModeratorTests.ParsesToolRulingIntoResult`: inject an `HttpClient` with a stub `HttpMessageHandler` returning a canned Anthropic response containing a `record_ruling` tool call (`tier:"Abusive", relevant:false`); assert the mapped `ModerationResult`.
- [ ] **Step 2:** Write `ClaudeModeratorTests.PromptContainsRelevanceRule`: assert `ModerationPrompt.System` contains the support/alimony/children/logistics scope and the past-fact-vs-past-wrong rule.
- [ ] **Step 3:** Write `ClaudeModeratorTests.ThrowsOnHttpError`: stub handler returns `500` repeatedly; `ModerateAsync` throws after its retries.
- [ ] **Step 4:** Run; expect FAIL.
- [ ] **Step 5:** Implement `ModerationPrompt`, `ClaudeModerator` (tool-forced request, retry policy, parse), register the named `HttpClient` and bind `IModerator` → `ClaudeModerator` for production.
- [ ] **Step 6:** Run; expect PASS.
- [ ] **Step 7:** Commit `feat: Claude moderator with forced-tool ruling`.

---

### Task 6: SMS sender abstraction + Twilio implementation

**Files:**
- Create: `src/CourtModerator.Api/Sms/ISmsSender.cs`, `TwilioSmsSender.cs`
- Create: `tests/CourtModerator.Api.Tests/Fakes/FakeSmsSender.cs`
- Test: `tests/CourtModerator.Api.Tests/TwilioSmsSenderTests.cs`

**Interfaces:**
- Produces:
  - `interface ISmsSender { Task SendAsync(string fromE164, string toE164, string body, CancellationToken ct); }`
  - `TwilioSmsSender` using the Twilio SDK and the case's Messaging Service; credentials from config.
  - `FakeSmsSender` recording `(from, to, body)` tuples for assertions in later tasks.

- [ ] **Step 1:** Write `TwilioSmsSenderTests.SendsViaTwilioClient`: with the Twilio HTTP client pointed at a stub handler, `SendAsync` issues one message create to the right `to`/`from`/`body`.
- [ ] **Step 2:** Run; expect FAIL.
- [ ] **Step 3:** Implement `ISmsSender`, `TwilioSmsSender`, `FakeSmsSender`; register `ISmsSender` → `TwilioSmsSender` for production.
- [ ] **Step 4:** Run; expect PASS.
- [ ] **Step 5:** Commit `feat: SMS sender abstraction and Twilio implementation`.

---

### Task 7: Inbound webhook + routing + enqueue

**Files:**
- Create: `src/CourtModerator.Api/Inbound/SmsWebhook.cs`, `InboundRouter.cs`, `IRelayQueue.cs`, `ChannelRelayQueue.cs`, `RelayJob.cs`
- Modify: `src/CourtModerator.Api/Program.cs`
- Test: `tests/CourtModerator.Api.Tests/SmsWebhookTests.cs`

**Interfaces:**
- Consumes: `AppDbContext` (Task 2), `IAuditLog` (Task 3).
- Produces:
  - `record RelayJob(Guid MessageId);`
  - `interface IRelayQueue { ValueTask EnqueueAsync(RelayJob job, CancellationToken ct); IAsyncEnumerable<RelayJob> DequeueAllAsync(CancellationToken ct); }` backed by `ChannelRelayQueue` (unbounded `Channel<RelayJob>`), singleton.
  - `InboundRouter.Resolve(toNumberE164, fromNumberE164)` → `(Case case, Party fromParty, Party toParty)?` — resolves case by `CaseNumber.TwilioNumberE164`, sender by matching `Party.PhoneE164`; returns null if number unknown or sender not a party.
  - `POST /sms/inbound` (form-encoded Twilio params): validates the `X-Twilio-Signature` via `RequestValidator`; on invalid → `403`. On valid: dedupe by `MessageSid` (ignore if a `Message.ProviderMessageSid` already exists); resolve route (null → audit `"inbound.unrecognized"`, return empty TwiML `200`, relay nothing); else persist a `Message` (`DeliveryState.PendingRephrase` placeholder, `Authorship.User`, `ProviderMessageSid=MessageSid`), enqueue `RelayJob(message.Id)`, return empty TwiML `200`.

- [ ] **Step 1:** Write `SmsWebhookTests.RejectsBadSignature` → `403`, nothing persisted.
- [ ] **Step 2:** Write `SmsWebhookTests.UnknownSenderNotRelayed`: valid signature, `From` not on the case → `200`, no `RelayJob` enqueued, one `"inbound.unrecognized"` audit entry.
- [ ] **Step 3:** Write `SmsWebhookTests.ValidInboundPersistsAndEnqueues`: valid signature, known party → a `Message` row exists and one `RelayJob` is enqueued.
- [ ] **Step 4:** Write `SmsWebhookTests.DuplicateSidProcessedOnce`: post the same `MessageSid` twice → one `Message`, one enqueue.
- [ ] **Step 5:** Run; expect FAIL.
- [ ] **Step 6:** Implement the queue, router, and endpoint; wire signature validation (auth token from config); register services.
- [ ] **Step 7:** Run; expect PASS.
- [ ] **Step 8:** Commit `feat: inbound webhook with routing, dedupe, and enqueue`.

---

### Task 8: Moderation worker + decision application

**Files:**
- Create: `src/CourtModerator.Api/Worker/ModerationWorker.cs`, `DecisionApplier.cs`, `SmsCopy.cs`
- Modify: `src/CourtModerator.Api/Program.cs` (register hosted service)
- Test: `tests/CourtModerator.Api.Tests/DecisionApplierTests.cs`

**Interfaces:**
- Consumes: `IRelayQueue` (7), `IModerator` (4), `ISmsSender` (6), `AppDbContext` (2), `IAuditLog` (3).
- Produces:
  - `ModerationWorker : BackgroundService` draining `IRelayQueue` and calling `DecisionApplier.ApplyAsync(Guid messageId, CancellationToken ct)` in a DI scope.
  - `DecisionApplier.ApplyAsync`: loads the `Message` + case parties, builds `ModerationRequest` (recent context from prior case messages), calls `IModerator`, persists a `ModerationDecision`, then per tier:
    - **Clean** → `FinalText=OriginalText`, `Authorship.User`, `ISmsSender` relays to the other party, `DeliveryState.Delivered`, audit `"message.delivered"`.
    - **Heated** → reply to the *sender* with `SmsCopy.RephraseOffer(suggestedRewrite)`, `DeliveryState.PendingRephrase` (handled in Task 9); nothing sent to recipient.
    - **Abusive / OffTopic** → `DeliveryState.Blocked`, reply to sender with `SmsCopy.BlockedRephrase(suggestedRewrite)`, audit `"message.blocked"`; **recipient gets nothing**.
    - **Crisis** → `DeliveryState.Blocked`, reply to sender with `SmsCopy.CrisisResources`, audit `"message.crisis"`; recipient gets nothing.
    - **Moderator throws** → `DeliveryState.Held`, audit `"message.held"`; neither party messaged.
  - `SmsCopy` holds the exact outgoing message text constants.

- [ ] **Step 1:** Write `DecisionApplierTests.CleanDelivers`: FakeModerator → Clean; assert `FakeSmsSender` sent original to the other party, state `Delivered`, `"message.delivered"` audited.
- [ ] **Step 2:** Write `DecisionApplierTests.AbusiveBlocksAndNotifiesSenderOnly`: → Abusive; assert the only SMS went to the *sender*, state `Blocked`, recipient received nothing, `"message.blocked"` audited.
- [ ] **Step 3:** Write `DecisionApplierTests.CrisisSurfacesResources`: → Crisis; assert sender got `SmsCopy.CrisisResources`, state `Blocked`, `"message.crisis"` audited.
- [ ] **Step 4:** Write `DecisionApplierTests.ModeratorFailureHolds`: FakeModerator throws; assert state `Held`, no SMS sent to either party, `"message.held"` audited.
- [ ] **Step 5:** Write `DecisionApplierTests.HeatedOffersRephrase`: → Heated; sender gets the rephrase offer, state `PendingRephrase`, recipient nothing.
- [ ] **Step 6:** Run; expect FAIL.
- [ ] **Step 7:** Implement `SmsCopy`, `DecisionApplier`, `ModerationWorker`; register the hosted service.
- [ ] **Step 8:** Run; expect PASS.
- [ ] **Step 9:** Commit `feat: moderation worker and decision application`.

---

### Task 9: Rephrase state machine + command interception

**Files:**
- Create: `src/CourtModerator.Api/Inbound/CommandParser.cs`, `src/CourtModerator.Api/Worker/RephraseHandler.cs`
- Modify: `src/CourtModerator.Api/Inbound/SmsWebhook.cs` (consult parser before routing), `DecisionApplier.cs` (dispatch to `RephraseHandler` when a pending message exists)
- Test: `tests/CourtModerator.Api.Tests/CommandParserTests.cs`, `tests/CourtModerator.Api.Tests/RephraseHandlerTests.cs`

**Interfaces:**
- Consumes: `AppDbContext`, `ISmsSender`, `IModerator`, `IAuditLog`.
- Produces:
  - `enum InboundKind { Command, RephraseReply, NewMessage }`
  - `CommandParser.Classify(string body, bool hasPendingForSender)` → `InboundKind`. Reserved keywords (`HELP`, `STOP`, case-insensitive) → `Command`; a reply while the sender has a `PendingRephrase`/`Blocked` message awaiting action → `RephraseReply`; else `NewMessage`. Commands are **never relayed**: `HELP` replies with `SmsCopy.HelpMenu`; `STOP` is handled by Twilio compliance and audited.
  - `RephraseHandler.HandleAsync(Party sender, Message pending, string reply, CancellationToken ct)`: `"1"` → sender supplies their own rewrite in a follow-up (re-moderated as a new message); `"2"` → send the AI `SuggestedRewrite` to the recipient with `Authorship.Ai`, state `Delivered`, audit `"message.delivered.ai"`; anything else → re-prompt with the options.

- [ ] **Step 1:** Write `CommandParserTests` for: `"HELP"`→Command, `"help"`→Command, `"2"` with a pending→RephraseReply, `"can we talk about pickup"` with no pending→NewMessage.
- [ ] **Step 2:** Write `RephraseHandlerTests.AcceptAiVersionDelivers`: reply `"2"` → recipient receives the AI rewrite, `Authorship.Ai`, state `Delivered`, `"message.delivered.ai"` audited.
- [ ] **Step 3:** Write `RephraseHandlerTests.UnknownReplyReprompts`: reply `"xyz"` → sender re-prompted, recipient nothing, state unchanged.
- [ ] **Step 4:** Write `SmsWebhookTests.HelpIsNotRelayed`: inbound `"HELP"` → sender gets `SmsCopy.HelpMenu`, no `RelayJob`, recipient nothing.
- [ ] **Step 5:** Run; expect FAIL.
- [ ] **Step 6:** Implement `CommandParser`, `RephraseHandler`; wire parser into the webhook and handler dispatch into the worker path.
- [ ] **Step 7:** Run; expect PASS.
- [ ] **Step 8:** Commit `feat: rephrase state machine and command interception`.

---

## Roadmap (later plans, not in this plan)

- **Plan 2 — Identity & provisioning:** phone-only registration + login with texted 2FA (separate app number), invite the other party, Twilio number search/provision attached to the operator A2P campaign, case creation with the system-fixed floor, and the **dual-consent config-change flow** (a proposed change stays pending until both parties confirm; either may reject; proposals + approvals recorded to the floor). Introduces the **User identity** model: one phone-number identity → **many** case memberships (`Party` rows), each case with its own Twilio number; a per-case unique constraint on party phone so the two parties in a case differ.
- **Plan 3 — User SPA:** React + TS portal with a **case picker** shown after login when the user belongs to more than one case; then message history by authorship/tier, config knobs above the floor — edits go through dual-consent, evidence export — all scoped to the selected case. Includes **onboarding channel-exclusivity guidance**: a one-time step advising the protected party to block the other party's personal number on their own phone (with iOS/Android instructions) so all contact routes through the case number.
- **Plan 4 — Admin portal:** case oversight, held-message review queue, number management, moderation audit, floor verification/export.

## Self-Review

- **Spec coverage:** moderation tiers + relevance rule (T4/T5/T8), hard block with no recipient notice (T8), crisis category (T8), fail→held (T8), one-number routing + unknown-sender drop (T7), authorship tagging (T2/T8/T9), append-only hashed floor + delivered/blocked recording (T3/T8), HELP interception (T9). Auth, number provisioning, logging-level knobs, export UI, admin → deferred to Plans 2–4 by scope decision above.
- **Review Focus:** each of the five lines has an owning test (T7 signature/unknown/dedupe, T8 held, T3 tampering).
- **Type consistency:** `ModerationResult`, `MessageTier`, `DeliveryState`, `RelayJob`, `IRelayQueue`, `ISmsSender`, `IModerator` names are used identically across T4–T9.
- **Proportion:** signatures, test names, and assertions carry the plan; bodies are left to the implementer except the hash formula and the ruling tool schema, which the implementer cannot invent.
