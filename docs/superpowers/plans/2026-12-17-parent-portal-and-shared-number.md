# Parent Portal and Shared-Number Routing Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Route every case over one shared platform number (sender picks the case by `#ID`, `Name:` or a numbered question), and give parents an invite-only, phone-code portal to create/join cases and read their history.

**Architecture:** The existing .NET 11 minimal API gains a user identity layer (User ↔ many Party rows), a sender-based inbound router, an OTP + cookie auth API, and case/message/admin JSON endpoints under `/api`. A React + TypeScript (Vite) app in `web/` builds into `wwwroot/app` and is served by the same container; the public static pages stay HTML, and `/signup` is wired to the API with its registered consent wording unchanged.

**Tech Stack:** .NET 11, EF Core 11 (SQL Server prod, SQLite tests), xUnit, Twilio 8.3, ASP.NET Core cookie auth + Data Protection (EF store); React 19 + TypeScript + Vite + react-router-dom, Vitest + Testing Library.

**Spec:** `docs/superpowers/specs/2026-12-17-parent-portal-and-shared-number-design.md` (builds on `docs/superpowers/specs/2026-12-14-court-moderator-bot-design.md`).

## Global Constraints

- One platform number, from configuration `Twilio:PlatformNumber` (prod `+12075315825`). Every new case gets a `CaseNumber` row with this number, so the worker, status webhook and receipts keep working unchanged.
- Never text a phone that has not opted in itself (web consent or `JOIN <code>`). No SMS is ever sent to a number typed by another user.
- Floor-first ordering stays: `SaveChanges` → audit append → side-effect SMS.
- Case floor events (`IAuditLog.AppendAsync(caseId, ...)`) only for things that belong to that case. Pre-routing events (held text, question, answer, expiry, abandonment, commands from users with ≠1 active case, unknown senders) go to the per-user `RoutingLog`, never to a case floor.
- Phone numbers stored E.164. Web input normalization: strip non-digits; 10 digits → `+1` + digits; 11 digits starting `1` → `+` + digits; anything else is invalid ("Enter a 10-digit US mobile number.").
- Codes: invitation `INV-` + 6 chars from `ABCDEFGHJKMNPQRSTUVWXYZ23456789`, single use, 14-day expiry. Join code: 6 digits, one live code per Pending case, 14-day expiry, regenerating revokes the old one. Case short ID: 4 digits (`1000`–`9999`), unique among non-Closed cases, displayed `#4821`.
- OTP: 6 digits, 10-minute expiry, single use, void after 5 wrong tries; stored only as HMAC-SHA256(code) keyed by `Auth:OtpKey`. Send limits: 1 per phone per 60 s, 5 per phone per hour, 20 per client IP per hour (counted from stored challenges, so they survive restarts).
- Sessions: cookie `cm_session`, HttpOnly, Secure, SameSite=Lax, 7-day sliding expiry; data-protection keys persisted in the database. Every state-changing `/api` call must carry header `X-Court-Moderator: 1` (else 400).
- Operator = a signed-in user whose phone is listed in `Admin:Phones` (comma-separated E.164). Never commit a real phone number: in prod it comes from Key Vault secret `admin-phones`.
- Secrets added: `Auth:OtpKey` (Key Vault `auth-otp-key`) — required outside Development/Testing. Operator creates it with `read -rs`; never printed.
- Relays are prefixed `"<sender display name>: "`. Receipts stay `The message was delivered to <Name>.`
- Exact SMS copy (defined once in `SmsCopy`, Task 3):
  - `WhichPerson`: `Do you mean to send this message to 1) Alice or 2) Stephanie? Reply with the number or name.` (3+: `1) A, 2) B or 3) C`; duplicate names append ` (#4821)`)
  - `NotJoinedYet(name)`: `Court Moderator: {name} hasn't joined yet. Your message was not sent.`
  - `NoOpenCase`: `Court Moderator: you don't have an open case, so this message was not sent.`
  - `UnknownSender`: `Court Moderator: this number is for invited members. Learn more at portal.heathrobotics.io. Reply STOP to opt out.`
  - `RoutingExpired`: `Court Moderator: your earlier message wasn't sent because we didn't hear which person it was for.`
  - `RoutingAbandoned`: `Court Moderator: your earlier message wasn't sent because you sent a new one before choosing a person.`
  - `EmptyAfterPrefix(name)`: `Court Moderator: your message to {name} was empty, so nothing was sent.`
  - `HelpMultiCaseSuffix`: ` To pick a person, start with #<case ID> or their name and a colon.` (appended to `HelpMenu` for users with 2+ active cases)
  - `JoinInvalid`: `Court Moderator: that join code isn't valid. Ask for a new one.`
  - `OptInConfirmation`: `Court Moderator: you're signed up for case messages. Msg frequency varies. Msg & data rates may apply. Reply HELP for help, STOP to opt out.`
  - `JoinedNotice(name, shortId)`: `Court Moderator: {name} joined your case #{shortId}.`
  - `SignInCode(code)`: `Court Moderator: your sign-in code is {code}. It expires in 10 minutes. If you didn't request it, ignore this text.`
  - `Relay(senderName, text)`: `{senderName}: {text}`
- Web consent label text is fixed (registered with the carrier) and lives in `ConsentText.Web` (Task 6); `/signup` must render exactly it (pinned by a Task 7 test).
- Work on a feature branch; one PR per phase (A: Tasks 1–6, B: Tasks 7–10, C: Tasks 11–14) so production can take the SMS routing before the portal.

## Review Focus

1. **STOP/HELP while a recipient question is open** → handled as the keyword; the question stays open and is neither re-asked nor consumed. (Task 5 test `KeywordWhileQuestionOpenLeavesQuestionOpen`)
2. **Single-case user whose text starts with an unrelated `Word:`** (`Note: pickup at 5`, `Re: Friday`) → relayed intact, nothing stripped. (Task 3 test `UnrelatedColonPrefixIsNotStripped`)
3. **Twilio retries the same MessageSid** while a question is open, or for the answer → no second question, no double relay. (Task 5 test `RetriedAnswerSidRoutesOnce`)
4. **A Pending case's invitee party has an empty phone and no user** → never matched as a sender or recipient; a text from the inviter whose only case is Pending gets `NotJoinedYet`. (Task 4 test `PendingCaseIsNeverARoutingTarget`)
5. **A signed-in user requests another family's case or messages by id** → 404, identical to a non-existent id. (Task 9 test `OtherUsersCaseIsNotFound`)

---

## Phase A — shared-number routing (SMS only)

### Task 1: Identity and routing data model + migration

**Files:**
- Create: `src/CourtModerator.Api/Domain/User.cs`, `Domain/ConsentRecord.cs`, `Domain/InvitationCode.cs`, `Domain/JoinCode.cs`, `Domain/PendingRouting.cs`, `Domain/RoutingLogEntry.cs`, `Domain/OtpChallenge.cs`, `Domain/UnknownSenderReply.cs`
- Modify: `Domain/Party.cs`, `Domain/Case.cs`, `Domain/Enums.cs`, `Domain/Message.cs`, `Data/AppDbContext.cs`, `Floor/MessageSnapshot.cs`
- Create: migration `AddUsersAndSharedNumber` (via `dotnet ef migrations add`)
- Test: `tests/CourtModerator.Api.Tests/PersistenceTests.cs`, `SnapshotAssert.cs`

**Interfaces:**
- Produces (all `public class`, `Guid Id` keys unless noted):
  - `User { Guid Id; string PhoneE164; string DisplayName; DateTimeOffset CreatedAt; }` — unique `PhoneE164`.
  - `Party` gains `Guid? UserId; User? User;` — unique `(CaseId, UserId)` where `UserId` not null.
  - `CaseStatus` gains `Pending` (stored as string).
  - `Case` gains `string ShortId` (4 digits) and `Guid? CreatedByUserId` — unique `ShortId` filtered `[Status] <> 'Closed'`.
  - `CaseNumber.TwilioNumberE164` index becomes **non-unique** (many cases share the platform number).
  - `Message` gains `string? RoutedBy` (`"only-case" | "case-id" | "name" | "question"`); `MessageSnapshot` emits `routedBy`.
  - `ConsentRecord { Guid Id; Guid UserId; string Method /* "web" | "sms-join" */; string ConsentTextVersion; DateTimeOffset At; string? ClientIp; string? UserAgent; }`
  - `InvitationCode { string Code /*PK*/; string? Note; DateTimeOffset CreatedAt; DateTimeOffset ExpiresAt; Guid? UsedByUserId; DateTimeOffset? UsedAt; Guid? CaseId; }`
  - `JoinCode { string Code /*PK*/; Guid CaseId; DateTimeOffset CreatedAt; DateTimeOffset ExpiresAt; DateTimeOffset? RevokedAt; DateTimeOffset? UsedAt; }`
  - `PendingRouting { Guid Id; Guid UserId; string Body; string MessageSid; string FromE164; string ToE164; DateTimeOffset ReceivedAt; DateTimeOffset ExpiresAt; string OptionCaseIdsJson; bool Reasked; DateTimeOffset? ResolvedAt; string? Resolution /* "routed" | "expired" | "abandoned" */; Guid? RoutedCaseId; }`
  - `RoutingLogEntry { long Id /*identity*/; Guid UserId; string EventType; string PayloadJson; DateTimeOffset At; }` — index on `UserId`.
  - `OtpChallenge { Guid Id; string PhoneE164; string CodeHash; string Purpose /* "signin" | "signup" */; string? SignupJson; DateTimeOffset CreatedAt; DateTimeOffset ExpiresAt; int FailedAttempts; DateTimeOffset? ConsumedAt; string? ClientIp; }` — index `(PhoneE164, CreatedAt)`.
  - `UnknownSenderReply { string PhoneE164 /*PK*/; DateTimeOffset LastRepliedAt; }`
  - `AppDbContext` DbSets: `Users, ConsentRecords, InvitationCodes, JoinCodes, PendingRoutings, RoutingLog, OtpChallenges, UnknownSenderReplies`.

- [ ] **Step 1: Write failing tests** in `PersistenceTests`:
  - `UserCanBePartyInTwoCases` — one `User`, two cases each with a `Party{UserId=user.Id}`; reload; `Assert.Equal(2, db.Parties.Count(p => p.UserId == user.Id))`.
  - `UserCannotBeBothPartiesInOneCase` — two parties, same case, same `UserId` → `Assert.ThrowsAsync<DbUpdateException>`.
  - `TwoCasesCanShareThePlatformNumber` — two `CaseNumber` rows with `"+15550001000"` save without error.
  - `ShortIdIsUniqueAmongOpenCases` — two Active cases with `ShortId="4821"` → `DbUpdateException`; one Closed + one Active with `"4821"` → saves.
  - `SnapshotIncludesRoutedBy` — extend `SnapshotAssert` field list with `routedBy`; `Message{RoutedBy="name"}` → snapshot `["routedBy"] == "name"`.
- [ ] **Step 2:** `dotnet test --filter PersistenceTests` → FAIL (types missing).
- [ ] **Step 3: Implement** entities and `OnModelCreating` config above (`HasConversion<string>()` for enums; `HasIndex(...).IsUnique().HasFilter(...)` as listed). Existing test seeds that create cases must set `ShortId` — give `Case.ShortId` a default of `string.Empty` and update seeds in `SmsWebhookTests`, `SmsStatusWebhookTests`, `DecisionApplierTests`, `RephraseHandlerTests`, `PersistenceTests` to set distinct `ShortId`s.
- [ ] **Step 4: Generate migration** `dotnet ef migrations add AddUsersAndSharedNumber -p src/CourtModerator.Api`. Append to its `Up` (after the schema changes) SQL that backfills existing data:
  - one `Users` row per distinct `Parties.PhoneE164` (DisplayName = that party's DisplayName, CreatedAt = SYSUTCDATETIME()), then `Parties.UserId` set by phone;
  - every existing `Cases.ShortId` set to a distinct 4-digit value (`1000 + ROW_NUMBER()` ordered by `CreatedAt`).
- [ ] **Step 5:** `dotnet test` → all pass.
- [ ] **Step 6: Commit** `feat(identity): users, codes, routing state and shared platform number`.

### Task 2: Sender label on every relay

**Files:**
- Modify: `Worker/SmsCopy.cs`, `Worker/DecisionApplier.cs` (relay at ~186), `Worker/RephraseHandler.cs` (relays at ~92, ~141)
- Test: `SmsCopyTests.cs`, `DecisionApplierTests.cs`, `RephraseHandlerTests.cs`

**Interfaces:**
- Produces: `SmsCopy.Relay(string senderName, string text) => $"{senderName}: {text}"`. Every relay-delivered floor event (`message.delivered`, `message.delivered.heated`, `message.delivered.ai`) adds snapshot extra `("relayedText", <exact body sent>)`.

- [ ] **Step 1: Failing tests:**
  - `SmsCopyTests.RelayPrefixesTheSenderName` — `Assert.Equal("Stephanie: Can we switch pickup to 5:30?", SmsCopy.Relay("Stephanie", "Can we switch pickup to 5:30?"))`.
  - `DecisionApplierTests.CleanRelayIsPrefixedWithSenderName` — clean message from "Bob" → FakeSmsSender relay body `"Bob: <original>"`; floor `message.delivered` payload `relayedText` equals that body; `FinalText` stays the unprefixed original.
  - `RephraseHandlerTests.SendAsWrittenIsPrefixed` and `AiVersionIsPrefixed` — same assertion for both paths.
- [ ] **Step 2:** run → FAIL.
- [ ] **Step 3:** implement; sender name = sending `Party.DisplayName`.
- [ ] **Step 4:** `dotnet test` → pass (update any existing assertions that compared the raw relay body).
- [ ] **Step 5: Commit** `feat(relay): prefix relayed texts with the sender's name`.

### Task 3: Recipient choice parsing and routing copy (pure)

**Files:**
- Create: `Inbound/RecipientChoice.cs`
- Modify: `Worker/SmsCopy.cs` (all copy listed in Global Constraints)
- Test: `tests/CourtModerator.Api.Tests/RecipientChoiceTests.cs`, `SmsCopyTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public sealed record CaseOption(Guid CaseId, string ShortId, string OtherName);
  public sealed record PrefixMatch(CaseOption Option, string Remainder, string RoutedBy); // "case-id" | "name"
  public static class RecipientChoice
  {
      public static IReadOnlyList<CaseOption> Order(IEnumerable<CaseOption> options);      // by OtherName (ordinal ignore case), then ShortId
      public static PrefixMatch? ParsePrefix(string body, IReadOnlyList<CaseOption> options);
      public static CaseOption? MatchAnswer(string reply, IReadOnlyList<CaseOption> ordered);
  }
  ```
  `SmsCopy.WhichPerson(IReadOnlyList<CaseOption> ordered)` plus the constants/functions in Global Constraints.
- Rules `ParsePrefix`: trim start. `#dddd` (exactly 4 digits) followed by whitespace or end and equal to an option's `ShortId` → `case-id`. Else `^(?<name>[^:\n]{1,40}):` whose trimmed name equals (OrdinalIgnoreCase) exactly one option's `OtherName` → `name`. Remainder = rest, trimmed. No match → `null` (body untouched).
- Rules `MatchAnswer`: normalize = trim, collapse whitespace, lower-invariant. Accept `"{n}"`, `"{n})"`, `"{name}"`, `"{n}) {name}"`, `"{n} {name}"` for option n (1-based). A name shared by two options matches only with its number.

- [ ] **Step 1: Failing tests** (`RecipientChoiceTests`, options Alice `#4821`, Stephanie `#1234`):
  - `CaseIdPrefixSelectsCase` — `"#1234 running late"` → Stephanie, remainder `"running late"`, `case-id`.
  - `NamePrefixSelectsCaseIgnoringCase` — `"alice: running late"` → Alice, `"running late"`, `name`.
  - `UnrelatedColonPrefixIsNotStripped` — `"Note: pickup at 5"` → `null`; and with a single option list `[Alice]` → `null`.
  - `UnknownCaseIdIsNotAMatch` — `"#9999 hi"` → `null`.
  - `AnswersAcceptNumberNameAndBoth` — for `"1"`, `"1)"`, `"Alice"`, `" ALICE "`, `"1) Alice"`, `"1 alice"` → Alice; `"2"` → Stephanie; `"3"`, `"Bob"`, `"Alcie"` → `null`.
  - `DuplicateNamesNeedTheNumber` — two options named Alice → `"Alice"` → `null`, `"2"` → second.
  - `SmsCopyTests.WhichPersonListsOptionsInOrder` — two options → exact string from Global Constraints; three → `"... 1) A, 2) B or 3) C? Reply with the number or name."`; duplicates show ` (#4821)`.
  - One test per remaining copy item asserting the exact string.
- [ ] **Step 2:** run → FAIL. **Step 3:** implement. **Step 4:** pass.
- [ ] **Step 5: Commit** `feat(routing): parse case prefixes and recipient answers`.

### Task 4: Sender-based router

**Files:**
- Modify: `Inbound/InboundRouter.cs` (replace `ResolveAsync`), `Inbound/PendingRephrase.cs`
- Create: `Inbound/RoutingLog.cs`
- Test: `tests/CourtModerator.Api.Tests/InboundRouterTests.cs`

**Interfaces:**
- Consumes: Task 1 entities, Task 3 `RecipientChoice`.
- Produces:
  ```csharp
  public abstract record RouteDecision
  {
      public sealed record Routed(Case Case, Party From, Party To, string Body, string RoutedBy) : RouteDecision;
      public sealed record Ask(User User, IReadOnlyList<CaseOption> Options) : RouteDecision;
      public sealed record EmptyAfterPrefix(User User, string OtherName) : RouteDecision;
      public sealed record OnlyPending(User User, string OtherName) : RouteDecision;
      public sealed record NoOpenCase(User User) : RouteDecision;
  }
  public sealed class InboundRouter
  {
      public Task<User?> FindUserAsync(AppDbContext db, string fromE164, CancellationToken ct);
      public Task<IReadOnlyList<CaseOption>> ActiveOptionsAsync(AppDbContext db, Guid userId, CancellationToken ct);
      public Task<RouteDecision> DecideAsync(AppDbContext db, User user, string body, CancellationToken ct);
      public Task<(Case Case, Party From, Party To)> LoadRouteAsync(AppDbContext db, Guid caseId, Guid userId, CancellationToken ct);
  }
  public static class RoutingLog { public static Task AppendAsync(AppDbContext db, Guid userId, string eventType, object payload, CancellationToken ct); } // saves immediately
  public static partial class PendingRephrase { public static Task<Message?> FindForUserAsync(AppDbContext db, Guid userId, CancellationToken ct); } // latest pending across all the user's parties, same eligibility rules as FindAsync
  ```
- `DecideAsync`: active = cases with `Status == Active` where user is a party. 0 active → `OnlyPending(other name)` if the user has a Pending case (other party = the one that is not the user's), else `NoOpenCase`. 1 active → `ParsePrefix` against that one option; strip only on match; `RoutedBy` = match kind or `"only-case"`. 2+ → `ParsePrefix`; match → `Routed` (or `EmptyAfterPrefix` if remainder empty); no match → `Ask(Order(options))`. 1 active with a matching prefix but empty remainder → `EmptyAfterPrefix`.

- [ ] **Step 1: Failing tests** (`InboundRouterTests`, SQLite in-memory like `PersistenceTests`; Ryan with cases vs Alice `#4821` and Stephanie `#1234`):
  - `SingleActiveCaseRoutesWithoutPrefix` → `Routed`, body unchanged, `only-case`.
  - `SingleCaseStripsMatchingNamePrefix` → `"Alice: hi"` → body `"hi"`, `name`.
  - `MultipleCasesWithoutPrefixAsks` → `Ask` with options `[Alice, Stephanie]`.
  - `MultipleCasesCaseIdRoutes` / `MultipleCasesNameRoutes`.
  - `PrefixOnlyIsEmpty` → `"#1234"` → `EmptyAfterPrefix("Stephanie")`.
  - `PendingCaseIsNeverARoutingTarget` — Ryan's only case is Pending (invitee party `PhoneE164=""`, `UserId=null`, DisplayName "Dana") → `OnlyPending("Dana")`; and `FindUserAsync(db, "")` → `null`.
  - `ClosedCasesAreIgnored` → user with only a Closed case → `NoOpenCase`.
  - `FindForUserAcrossCases` — pending rephrase in case 2 found by `FindForUserAsync`.
- [ ] **Step 2–4:** fail → implement → pass.
- [ ] **Step 5: Commit** `feat(routing): route by sender and active cases`.

### Task 5: Webhook integration — questions, notices, keywords

**Files:**
- Modify: `Inbound/SmsWebhook.cs`
- Test: `SmsWebhookTests.cs` (extend `SmsWebhookFactory.SeedAsync` to create `User` rows and set `Party.UserId`; add a `SeedMultiCaseAsync` giving Party A a second Active case with a third user "Party C")

**Interfaces:**
- Consumes: Task 4 router, Task 3 copy, Task 1 `PendingRouting`, `UnknownSenderReply`.
- Inbound order (replaces steps 4–6 of `HandleAsync`; dedupe step 3 unchanged, and Sids for non-relayed texts are claimed with `ProcessedInboundSid` using `CaseId = Guid.Empty` when there is no case):
  1. `user = FindUserAsync(from)`. If null: `JOIN` handling (Task 6) else unknown-sender reply at most once per 24 h per phone (`UnknownSenderReply`), log via `ILogger`, return.
  2. **Lazy expiry**: unresolved `PendingRouting` for user with `ExpiresAt <= now` → `Resolution="expired"`, routing log `routing.expired`, send `RoutingExpired`. Continue.
  3. **Reserved keywords** (`CommandParser.Keywords`) → as today, but audited to the case floor only when the user has exactly one active case, else to `RoutingLog` (`command.<kw>`). HELP body = `HelpMenu` + (`HelpMultiCaseSuffix` when 2+ active). Open questions are untouched.
  4. **Open recipient question** (unresolved `PendingRouting`): `MatchAnswer` → resolve `routed`, create the Message from the held text (`CreatedAt = ReceivedAt`, `ProviderMessageSid = held MessageSid`, `RoutedBy = "question"`), log `routing.answered`, enqueue. No match and `reply.Trim().Length <= 20` and `!Reasked` → resend `WhichPerson`, `Reasked = true`, log `routing.reasked`. Otherwise → `abandoned`, log `routing.abandoned`, send `RoutingAbandoned`, then continue to 6 with this text.
  5. **Open rephrase offer** (`FindForUserAsync`) → existing `CommandParser.Classify` / rephrase-reply path, using that message's case.
  6. `DecideAsync` → `Routed`: existing persist + abandon-pending-rephrase + enqueue (set `RoutedBy`). `Ask`: save `PendingRouting` (`ExpiresAt = now + 30 min`, options' case ids in order), log `routing.asked`, send `WhichPerson`. `EmptyAfterPrefix` / `OnlyPending` / `NoOpenCase`: send the copy, log to `RoutingLog`.
  - All notices are sent **from the inbound `To` number**.
  - Only one open question per user: creating a `PendingRouting` abandons any open rephrase offer for that user (existing `rephrase.abandoned` event, on that offer's case).

- [ ] **Step 1: Failing tests** (single-case tests that exist must still pass unchanged apart from seeding):
  - `MultiCaseTextWithoutPrefixAsksAndHolds` → FakeSmsSender sent `WhichPerson` to Party A; no `Messages` row; `PendingRoutings` has 1 unresolved.
  - `AnswerByNumberRoutesHeldText` → then `"2"` → one Message to the right party, `RoutedBy="question"`, `OriginalText` = held text, queue has its job.
  - `AnswerByNameRoutesHeldText`.
  - `ShortTypoReasksOnce` → `"Alcie"` → second `WhichPerson`; `"Alcei"` again → abandoned + `RoutingAbandoned` + the typo treated as a new message (asks again).
  - `LongReplyAbandonsAndIsANewMessage`.
  - `AskingAbandonsAnOpenRephraseOffer`.
  - `KeywordWhileQuestionOpenLeavesQuestionOpen` → `"HELP"` → help sent (with multi-case suffix), `PendingRouting` still unresolved, `Reasked == false`.
  - `ExpiredQuestionIsReportedOnNextText` → set `ExpiresAt` in the past, send `"hi"` → `RoutingExpired` sent before `WhichPerson`.
  - `RetriedAnswerSidRoutesOnce` → post the answer twice with the same MessageSid → one Message, one job.
  - `CaseIdPrefixRoutesDirectly` / `OnlyPendingCaseGetsNotJoinedYet` / `NoCaseGetsNoOpenCase` / `UnknownPhoneGetsOneReplyPerDay` (second text within 24 h sends nothing).
- [ ] **Step 2–4:** fail → implement → `dotnet test` all pass.
- [ ] **Step 5: Commit** `feat(routing): ask which person, hold, expire and abandon on the shared number`.

### Task 6: Case membership service and `JOIN` by text

**Files:**
- Create: `Cases/CodeGenerator.cs`, `Cases/CaseMembership.cs`, `Auth/ConsentText.cs`
- Modify: `Inbound/SmsWebhook.cs` (JOIN before unknown-sender and, for known users, right after keywords), `Program.cs` (register `CaseMembership` scoped)
- Test: `tests/CourtModerator.Api.Tests/CaseMembershipTests.cs`, `SmsWebhookTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public static class ConsentText
  {
      public const string Version = "2026-12-16";
      public const string Web = "I agree to receive text messages from Court Moderator (HashRate LLC) at this number about my case, including messages relayed from the other parent, delivery receipts, moderation notices and one-time login codes. Message frequency varies. Msg & data rates may apply. Reply HELP for help, STOP to opt out.";
  }
  public static class CodeGenerator
  {
      public static string Invitation();   // "INV-" + 6 from the restricted alphabet
      public static string Join();         // 6 digits, RandomNumberGenerator
      public static string ShortId();      // "1000".."9999"
  }
  public sealed record CreatedCase(Case Case, string JoinCode);
  public enum JoinOutcome { Joined, InvalidCode, AlreadyInCase }
  public sealed record JoinResult(JoinOutcome Outcome, Case? Case = null);
  public sealed class CaseMembership(AppDbContext db, IAuditLog audit, ISmsSender sms, IConfiguration config, TimeProvider clock)
  {
      public Task<CreatedCase> CreateAsync(User inviter, string otherParentName, string invitationCode, CancellationToken ct); // throws InvalidOperationException("invalid invitation") if unusable
      public Task<JoinResult> JoinAsync(User joiner, string joinCode, string consentMethod, CancellationToken ct);
      public Task<string> RegenerateJoinCodeAsync(Case @case, User requester, CancellationToken ct);
  }
  ```
- `CreateAsync`: validate invitation (exists, unused, not expired); Case `Status=Pending`, unique `ShortId` (retry on collision), inviter Party (Role Inviter, user's phone/name, UserId), invitee Party (Role Invitee, `DisplayName=otherParentName`, `PhoneE164=""`, `UserId=null`), `CaseNumber` with `Twilio:PlatformNumber`; mark invitation used; new `JoinCode` (14 days). Save → floor `case.created { inviterPartyId, shortId }`. No SMS.
- `JoinAsync`: code exists, not used/revoked/expired, case Pending, joiner not already a party → invitee Party gets `UserId`, `PhoneE164 = joiner.PhoneE164`; case Active; code used. Save → floor `case.joined { inviteePartyId, consentMethod }` → SMS from platform number: joiner `OptInConfirmation`, inviter `JoinedNotice(invitee DisplayName, ShortId)`.
- SMS `JOIN <code>` (regex `^\s*JOIN\s+(\d{6})\s*$`, case-insensitive): unknown phone → create `User { PhoneE164 = from, DisplayName = <invitee party's DisplayName> }` and `ConsentRecord { Method="sms-join", ConsentTextVersion=ConsentText.Version }` **only if the code is valid**; invalid → `JoinInvalid` (one reply, no user created).

- [ ] **Step 1: Failing tests:**
  - `CodeGeneratorFormats` — `Invitation()` matches `^INV-[ABCDEFGHJKMNPQRSTUVWXYZ23456789]{6}$`; `Join()` `^\d{6}$`; `ShortId()` 1000–9999.
  - `CreateMakesPendingCaseWithJoinCode` / `UsedInvitationIsRejected` / `ExpiredInvitationIsRejected`.
  - `JoinActivatesCaseAndNotifiesBoth` — exact `OptInConfirmation` to joiner and `"Court Moderator: Dana joined your case #4821."` to inviter.
  - `InviterCannotJoinOwnCase` → `AlreadyInCase`.
  - `RegeneratedCodeRevokesOld`.
  - Webhook: `JoinTextFromUnknownPhoneJoins` (user + consent `sms-join` created), `InvalidJoinTextCreatesNoUser`.
- [ ] **Step 2–4:** fail → implement → pass.
- [ ] **Step 5: Commit** `feat(cases): create and join cases; JOIN by text`.
- [ ] **Step 6: Phase A PR** — update `docs/deploy.md` (`Twilio__PlatformNumber` env var in `infra/main.bicep`, value `+12075315825`, not secret); push, open PR "Shared-number routing", deploy per the runbook (both certificate ids, `test -n`), then verify with a signed test post that `/sms/inbound` answers 200.

## Phase B — sign-in and portal API

### Task 7: Consent text, phone normalization and OTP service

**Files:**
- Create: `Auth/PhoneNumbers.cs`, `Auth/OtpService.cs`
- Modify: `Configuration/RequiredSecrets.cs` (add `Auth:OtpKey`), `Program.cs` (register `OtpService` scoped, `TimeProvider.System` singleton if absent), `infra/main.bicep` (Key Vault secrets `auth-otp-key` → `Auth__OtpKey` and `admin-phones` → `Admin__Phones`, same pattern as `anthropic-api-key`), `docs/deploy.md` (the two `read -rs` commands; `openssl rand -base64 32` for the OTP key)
- Test: `ConsentTextTests.cs`, `PhoneNumbersTests.cs`, `OtpServiceTests.cs`, `StartupSecretsTests.cs`

**Interfaces:**
- Consumes: `ConsentText` (Task 6).
- Produces:
  ```csharp
  public static class PhoneNumbers { public static string? NormalizeUs(string? input); }
  public enum OtpRequestOutcome { Sent, Throttled }
  public sealed class OtpService(AppDbContext db, ISmsSender sms, IConfiguration config, TimeProvider clock)
  {
      public Task<OtpRequestOutcome> RequestAsync(string phoneE164, string purpose, string? signupJson, string? clientIp, CancellationToken ct);
      public Task<OtpChallenge?> VerifyAsync(string phoneE164, string code, CancellationToken ct); // the consumed challenge, or null
  }
  ```
- Limits and lifetimes exactly as Global Constraints; SMS `SignInCode(code)` sent from `Twilio:PlatformNumber`. `VerifyAsync` uses the newest unconsumed, unexpired challenge for the phone; constant-time hash compare; wrong code increments `FailedAttempts`; 5 → challenge void.

- [ ] **Step 1: Failing tests:**
  - `ConsentTextTests.SignupPageShowsTheRegisteredConsentExactly` — GET `/signup` HTML contains `ConsentText.Web` with `&` encoded as `&amp;`.
  - `PhoneNumbersTests` — `"(603) 343-6597"`, `"603-343-6597"`, `"+1 603 343 6597"`, `"16033436597"` → `"+16033436597"`; `"343-6597"`, `"+44 20 7946 0000"`, `""`, `null` → `null`.
  - `OtpServiceTests` (FakeTimeProvider-style manual clock): `SendsSixDigitCodeWithRegisteredWording`; `StoresOnlyAHash` (stored `CodeHash` ≠ code, no 6-digit substring); `SecondRequestWithinAMinuteIsThrottled`; `SixthRequestInAnHourIsThrottled`; `TwentyFirstRequestFromOneIpIsThrottled`; `CorrectCodeVerifiesOnce`; `ExpiredCodeFails` (10 min + 1 s); `FiveWrongTriesVoidTheCode` (correct code afterwards → null).
  - `StartupSecretsTests.ProductionRequiresOtpKey`.
- [ ] **Step 2–4:** fail → implement → pass.
- [ ] **Step 5: Commit** `feat(auth): consent text, phone normalization and sign-in codes`.

### Task 8: Auth API, sessions and CSRF header

**Files:**
- Create: `Portal/AuthEndpoints.cs`, `Portal/PortalAuth.cs`
- Modify: `Program.cs`, `Data/AppDbContext.cs` (implement `IDataProtectionKeyContext`: `DbSet<DataProtectionKey> DataProtectionKeys`), csproj (add `Microsoft.AspNetCore.DataProtection.EntityFrameworkCore` 11.0.x), new migration `AddDataProtectionKeys`
- Test: `tests/CourtModerator.Api.Tests/AuthEndpointsTests.cs` (+ shared `PortalFactory` in `PortalFactory.cs`: SQLite, FakeSmsSender, config `Auth:OtpKey`, `Twilio:PlatformNumber=+15550001000`, `Admin:Phones=+15550007777`)

**Interfaces:**
- Produces:
  - `PortalAuth.AddPortalAuth(this IServiceCollection, IConfiguration)` — cookie scheme as Global Constraints, `LoginPath` none (API returns 401, no redirects), policy `"Operator"` requires claim `cm:operator == "true"`; `PortalAuth.UserId(ClaimsPrincipal) -> Guid`.
  - Endpoint filter `RequireAppHeader` on all POSTs under `/api` (missing `X-Court-Moderator: 1` → 400).
  - `POST /api/auth/code` body `{ phone, mode: "signin"|"signup", code?, name?, consent? }`:
    - invalid phone → 400 `{ error: "Enter a 10-digit US mobile number." }`;
    - signin: user exists → `RequestAsync`; always 200 `{ message: "If this number has an account, we texted a code." }`; throttled → 429 `{ error: "Please wait a minute and try again." }`;
    - signup: `name` 1–40 chars, `consent == true`, `code` is a usable invitation or join code, else 400 with `"Enter your name."` / `"Please agree to receive text messages to continue."` / `"That code isn't valid."`; then `RequestAsync(purpose "signup", signupJson {name, code})` → 200 `{ message: "We texted you a code." }`.
  - `POST /api/auth/verify` `{ phone, otp }` → 401 `{ error: "That code didn't work." }` or 200 `{ next: "/app/" | "/app/new?invite=INV-XXXXXX" }` and the cookie. Signup verify: create `User` if missing (DisplayName = name), `ConsentRecord{Method="web", Version, ClientIp, UserAgent}`; join code → `CaseMembership.JoinAsync(..., "web")`; invitation code → `next` points to new-case screen.
  - `POST /api/auth/logout` → 204. `GET /api/me` → 401 or `{ name, phone, isOperator, textsPaused }` (`textsPaused` = latest `command.stop`/`command.start` RoutingLog or floor event for the user is STOP).

- [ ] **Step 1: Failing tests:** `SigninForUnknownPhoneSendsNothingButLooksTheSame`; `SignupWithoutConsentIsRejected`; `SignupWithInvitationThenVerifyCreatesUserAndConsentAndPointsToNewCase`; `SignupWithJoinCodeJoinsTheCase`; `WrongOtpIs401`; `MeRequiresSession`; `PostWithoutAppHeaderIs400`; `OperatorFlagFromAdminPhones`; `CookieIsHttpOnlyAndLax` (inspect `Set-Cookie`).
- [ ] **Step 2–4:** fail → implement → pass.
- [ ] **Step 5: Commit** `feat(auth): phone sign-in API with cookie sessions`.

### Task 9: Case and message API

**Files:**
- Create: `Portal/CaseEndpoints.cs`, `Portal/MessageView.cs`
- Modify: `Worker/SmsCopy.cs` (make `DeliveryProblem(int?)` `public`)
- Test: `CaseEndpointsTests.cs`, `MessageViewTests.cs`

**Interfaces:**
- Produces (all require a session; a case the user is not a party of → 404):
  - `GET /api/cases` → `[{ id, shortId, status, otherName, role }]` (status `"pending"|"active"|"closed"`).
  - `POST /api/cases` `{ invitationCode, otherParentName }` → 201 `{ id, shortId, joinCode }`; bad invitation → 400 `{ error: "That invitation code isn't valid." }`.
  - `POST /api/cases/join` `{ joinCode }` → 200 `{ id }` / 400 `{ error: "That join code isn't valid." }`.
  - `GET /api/cases/{id}` → `{ id, shortId, status, otherName, joinCode? }` (`joinCode` only for the inviter while Pending; current live code).
  - `POST /api/cases/{id}/join-code` → `{ joinCode }` (inviter + Pending only, else 404).
  - `GET /api/cases/{id}/messages?before=<ISO-8601>` → `{ messages: [...50 oldest→newest before cursor], earlier: bool }`.
  - `MessageView.For(Message m, Guid viewerPartyId) -> MessageDto?`:
    ```csharp
    public sealed record MessageDto(Guid Id, string Direction /* "sent"|"received" */, DateTimeOffset At, string Text, string? DeliveredText, bool AiVersion, string Status);
    ```
    Sent (from viewer): `Text = OriginalText`; `DeliveredText = FinalText` when it differs; `AiVersion = Authorship == Ai`; `Status`: Delivered `"Delivered"`, Undelivered `"Not delivered: " + DeliveryProblem(code)`, Blocked `"Blocked"`, PendingRephrase `"Waiting for your choice"`, Held `"Held for review"`, Received `"Sending"`, else `"Not sent"`.
    Received (to viewer): only `Delivered` → `Status "Delivered"` or `Undelivered` → `"Not delivered to your phone"`; `Text = FinalText`; `DeliveredText = null`; `AiVersion = false`. Anything else → `null` (hidden).

- [ ] **Step 1: Failing tests:** `MessageViewTests` — one per row of the rules above, including `OtherPartysBlockedMessageIsHidden`, `OtherPartysAiVersionShowsNoLabel`, `OwnBlockedMessageShowsOriginal`. `CaseEndpointsTests` — `ListsOnlyMyCases`, `OtherUsersCaseIsNotFound` (GET case, messages, join-code all 404), `CreateCaseReturnsJoinCode`, `JoinCodeVisibleOnlyToInviterWhilePending`, `MessagesPageBy50WithEarlierFlag`.
- [ ] **Step 2–4:** fail → implement → pass.
- [ ] **Step 5: Commit** `feat(portal): case and message endpoints`.

### Task 10: Operator invitations API

**Files:** Create `Portal/AdminEndpoints.cs`; Test `AdminEndpointsTests.cs`

**Interfaces:**
- `GET /api/admin/invitations` → `[{ code, note, createdAt, expiresAt, status /* "unused"|"used"|"expired" */, usedByName?, usedAt?, caseShortId? }]` newest first.
- `POST /api/admin/invitations` `{ note? }` (note ≤ 100 chars) → 201 `{ code, expiresAt }`.
- Both require policy `"Operator"`; non-operator → 403.

- [ ] **Step 1: Failing tests:** `NonOperatorIsForbidden`, `CreateReturnsCodeValidFor14Days`, `ListShowsUsedAndExpired`.
- [ ] **Step 2–4:** fail → implement → pass.
- [ ] **Step 5: Commit** `feat(admin): invitation codes`.
- [ ] **Step 6: Phase B PR** (API only; `/signup` still shows its pilot notice). **Before deploying, the operator writes `auth-otp-key` and `admin-phones` to Key Vault** — production refuses to start without `Auth:OtpKey`. Deploy per runbook; verify `/api/me` → 401 and the signed webhook probe → 200.

## Phase C — the portal

### Task 11: Working `/signup` page

**Files:** Modify `src/CourtModerator.Api/wwwroot/signup.html`; Test `PublicPagesTests.cs`

- Keep every existing visible element, the consent label (Task 7 test pins it) and "What happens next". Replace the pilot-notice script: submit → `POST /api/auth/code` (mode `signup`, header `X-Court-Moderator: 1`) → reveal an in-page code step (input + "Confirm") → `POST /api/auth/verify` → `location = next`. Show API `error` strings in the existing `#error` element. Add a "Already signed up? Sign in" link to `/app/signin`, and below the existing hint the line `Replying STOP stops texts for all of your cases, because every case uses the same number.` (outside the consent label).
- [ ] **Step 1: Failing tests:** `SignupPostsToTheApi` (HTML contains `/api/auth/code` and `/api/auth/verify`), `SignupLinksToSignIn`, `SignupWarnsStopCoversAllCases`, and keep `SignUpShowsAnUncheckedConsentBoxAndLinksThePolicies` passing.
- [ ] **Step 2–4:** fail → implement → pass.
- [ ] **Step 5: Commit** `feat(portal): sign-up form uses the sign-in API`.

### Task 12: React app scaffold, build and serving

**Files:**
- Create: `web/package.json`, `web/tsconfig.json`, `web/vite.config.ts` (`base: "/app/"`, `build.outDir: "../src/CourtModerator.Api/wwwroot/app"`, `emptyOutDir: true`, Vitest `environment: "jsdom"`), `web/index.html`, `web/src/main.tsx`, `web/src/api.ts`, `web/src/App.tsx`, `web/src/styles.css` (import the palette/typography of `/site.css`)
- Modify: `Dockerfile` (stage `FROM node:22-alpine AS web` → `npm ci && npm run build` → copy `wwwroot/app` into the build stage before `dotnet publish`), `.gitignore` (`src/CourtModerator.Api/wwwroot/app/`, `web/node_modules/`), `.dockerignore` (`web/node_modules`), `Portal/PublicPages.cs` (GET `/app` and `/app/<anything without a file extension>` → `/app/index.html`)
- Test: `PublicPagesTests.AppRoutesFallBackToTheSpaShell` (factory with a temp web root containing `app/index.html`), `web/src/api.test.ts`

**Interfaces:**
- `api.ts`: `apiGet<T>(path)`, `apiPost<T>(path, body)` — `credentials: "same-origin"`, POST adds `X-Court-Moderator: 1` and JSON content type; non-2xx throws `ApiError { status, message }` using the response's `error`; 401 → `window.location.assign("/app/signin")` from `apiGet` only.
- Routes (`react-router-dom` `BrowserRouter basename="/app"`): `/signin`, `/` (cases), `/new`, `/cases/:id`, `/admin/invitations`.

- [ ] **Step 1: Failing tests:** C# fallback test; Vitest `postSendsAppHeader`, `errorsCarryServerMessage`.
- [ ] **Step 2–4:** fail → implement → `npm test` and `dotnet test` pass; `docker build .` succeeds locally (or `az acr build` dry run).
- [ ] **Step 5: Commit** `feat(portal): React app shell served at /app`.

### Task 13: Portal screens — sign in, cases, new case, case history

**Files:** Create `web/src/screens/SignIn.tsx`, `Cases.tsx`, `NewCase.tsx`, `CaseView.tsx`, `web/src/components/MessageList.tsx`; tests alongside (`*.test.tsx`).

- **SignIn**: phone → `POST /api/auth/code {mode:"signin"}` → code field → `POST /api/auth/verify` → navigate to `next`. Shows server messages verbatim.
- **Cases**: `GET /api/cases`; exactly one case → redirect to it; none → "You don't have a case yet" + link to `/new` if `?invite=` present; list shows `otherName`, `#shortId`, status. Banner when `me.textsPaused`: "Texts are paused because you replied STOP. Reply START to (207) 531-5825 to resume." Note under it: "Replying STOP stops texts for all of your cases."
- **NewCase**: invitation code (prefilled from `?invite=`), other parent's name → `POST /api/cases` → shows the join code and "Give this code to <name>. They can sign up at portal.heathrobotics.io/signup or text JOIN <code> to (207) 531-5825."
- **CaseView**: header `<otherName>` `#<shortId>` status; Pending → join code + "New code" button; `MessageList` from `/messages`, "Load earlier" when `earlier`, Refresh button. Sent bubbles right, received left; show `DeliveredText` under "Sent as:" with "AI-suggested version sent" when `AiVersion`; status line under each sent message.
- [ ] **Step 1: Failing tests:** `SignIn.test.tsx` (`shows code step after phone submit`, `navigates to next after verify`), `Cases.test.tsx` (`single case redirects`, `shows STOP banner`), `NewCase.test.tsx` (`shows join code after create`), `MessageList.test.tsx` (`sent message shows status and AI label`, `received message shows no status label beyond delivery`). Mock `fetch`.
- [ ] **Step 2–4:** fail → implement → `npm test` pass.
- [ ] **Step 5: Commit** `feat(portal): sign in, cases, new case and history screens`.

### Task 14: Operator screen, infra and release

**Files:**
- Create: `web/src/screens/AdminInvitations.tsx` (+ test)
- Modify: `docs/deploy.md` (portal URLs, campaign 2FA note)
- [ ] **Step 1: Failing test:** `AdminInvitations.test.tsx` — `creates a code and lists it`; non-operator (`me.isOperator=false`) sees "Not available".
- [ ] **Step 2–4:** fail → implement → `npm test` passes.
- [ ] **Step 5: Commit** `feat(admin): invitations screen; infra for sign-in secrets`.
- [ ] **Step 6: Release checklist:** agent deploys per runbook (both certificate ids, `test -n`); verify `/app/signin` loads, `/api/me` → 401, signed webhook probe → 200. **Do not invite real parents until the campaign covers 2FA** (operator moves the Messaging Service to a Low Volume Mixed campaign including 2FA).
