# Court Moderator Bot — Design

Date: 2026-12-14
Status: Draft, pending approval

## Intent and the why

Two people who cannot communicate civilly — the motivating case is a friend
being worn down by an ex-spouse's abusive texts during a divorce — need a way
to exchange the messages they *must* exchange (support, alimony, the children,
logistics) without the abuse and without escalating each other.

The system is an **AI moderator sitting in the middle of an SMS channel**. It
does not merely soften tone; it **rules on whether a message is admitted at
all**, on one bar: is it civil? Polite messages pass on any topic (revised
2026-12-16; topic was originally a second bar). Heated ones get a coaching
rewrite. Abusive messages, including grievances raised to wound, are
**blocked**. They do not reach the other person, and the sender is asked to
rephrase or accept a cleaned version. If a message cannot be made civil, it
does not go through.

The channel itself refuses to carry abuse, so one party cannot wear the other
down by brute force, and neither has to see the other's real phone number.

## Goals

- A phone-number-addressable SMS relay between two parties in a case, routed
  through **one shared Twilio number per case**.
- AI moderation on every outbound message with a three-tier outcome:
  - **Clean** (polite, on any topic) → relayed as-is.
  - **Heated / rude** → AI offers a rephrase; sender may still send their own
    (non-abusive) wording.
  - **Abusive** (including grievances raised to wound) → **blocked**; sender
    must rephrase or accept the AI's cleaned version, or it is not delivered.
- Relevance (support, alimony, the children, scheduling/logistics) is
  **recorded** on every ruling but does not decide delivery: a polite
  off-topic message is delivered (requester's call, 2026-12-16).
- Relevance rule for the past: **a past fact that bears on a current
  obligation passes** ("you missed last month's support payment"); **a past
  wrong raised to wound or score points is not polite**: Heated at least, and
  blocked as Abusive when it attacks ("you cheated and wrecked this family").
- **Delivery is confirmed, not assumed** (added 2026-12-16): each relay asks
  Twilio for a status callback (`POST /sms/status`). The carrier's final verdict
  (delivered / undelivered / failed, with error code) is stored on the message
  and appended to the evidence floor; an undelivered relay becomes
  **Undelivered**, so the record never claims the other parent received a text
  the carrier rejected.
- **Every sender gets a receipt** (added 2026-12-16): "The message was delivered to <name>."
  once the carrier confirms, or "Not delivered to <name>: <short reason>" when
  the carrier rejects it, the provider refuses the send (e.g. opted out), or
  moderation fails on our side. Blocked / heated / crisis outcomes already
  reply to the sender and are unchanged. The receipt text is recorded in the
  floor event before it is sent.
- Every stored message is tagged by authorship: **user-written** vs
  **AI-generated/cleaned**.
- Logging defaults to **everything in the database**; users may decrease the
  level, but not below an **evidentiary floor** (see Constraints). This is
  decision **A** from brainstorming.
- Phone-only identity: **registration and login by phone number + a 2FA code**
  texted to that number. No email/password login anywhere.
- **Multiple cases per user.** A user's identity is their phone number, and
  that one identity can belong to **many cases** (e.g. Alice has a case with
  you and a separate case with Ryan). Each case has its **own** Twilio number,
  distinct from every other case's. After authenticating, a user who is in
  more than one case **selects which case** to view/configure. A user is
  represented as a separate party membership within each case; the two parties
  within any single case still have distinct phone numbers.
- A user can **invite the other party** to their case.
- A user can **pick a phone number** in or near their area code at setup
  (Twilio number search + provision).
- A **user SPA** and a separate **admin portal**.
- A texted **`help` / config menu**: a user can see their config over SMS
  without the app, and request changes (subject to the dual-consent rule
  below).
- **Config changes require both parties' confirmation.** Once both parties
  are established (both registered and joined the case), any change to a
  case/shared setting must be confirmed by **both** parties before it takes
  effect; a proposed change stays pending until the other party approves, and
  either party can reject it. Before the second party has joined, the inviter
  may set the initial configuration unilaterally (there is no one yet to
  approve).
- Gentle reminders to stay focused on the still-relevant matters (support,
  alimony, children).
- Hosted in the user's **Azure** subscription; secrets in **Azure Key Vault**.

## Non-goals

- Email/password authentication (explicitly excluded).
- More than two parties per case (one case = exactly two people).
- Being an official or court-operated system. This is a private tool; "court
  moderator" is a metaphor for its behavior, not a legal status.
- Replacing a lawyer, mediator, or therapist.
- Rich multimedia messaging (MMS/images) in the first version — text only.

## Anti-goals (these make it a failure even if it "works")

- **Letting the abuser suppress evidence.** If a party can turn logging down
  far enough to erase the record of their own blocked abuse, the tool has been
  turned against the person it exists to protect. The evidentiary floor exists
  precisely to prevent this.
- **Sanitizing incoming abuse so silently that a pattern of abuse becomes
  invisible.** Blocked attempts must remain recorded and exportable.
- **Over-blocking legitimate, relevant messages** (e.g. a genuine complaint
  about a missed payment) so that the parties route around the tool.
- **Slow or dropped moderation** under real LLM latency — the moderation must
  be reliable exactly when it matters most.

## Constraints

- **Evidentiary floor (non-lowerable), decision A.** Regardless of a user's
  chosen logging level: every **delivered message** and every **blocked
  abusive attempt** is retained, timestamped, authorship-tagged, and
  exportable. The floor is set when the case is created and cannot be lowered
  by either party afterward. Above the floor, users may choose whether to also
  keep AI-cleaned drafts, how long to retain, and (future) export/storage
  destination.
  - **Floor owner: fixed by the system** for all cases — not configurable by
    either party, so it can never be negotiated away.
  - **Immutability:** floor records are stored **append-only and hashed**
    (tamper-evident), not in an ordinary editable table.
  - **Export authorization:** **either party** in the case may export the
    shared record, and an **admin** may export; **no one can delete or alter**
    it.
  - **Retention:** indefinite by default — through the life of the case and
    after close (my call; revisit if a statutory limit is identified).
- **Dual-consent config changes.** After both parties are established, a
  change to any case/shared setting is applied only once **both** parties
  confirm it. The system records the proposed change, the proposer, and each
  party's decision; the change is pending (old value in force) until approved,
  and either party may reject. Config-change proposals and their approvals are
  themselves recorded to the evidentiary floor. (Pre-second-party, the inviter
  sets initial config unilaterally.)
- **Twilio webhook timing.** Twilio expects a fast HTTP response to inbound
  SMS; an inline multi-second LLM call risks timeouts and retries. Moderation
  must run off the webhook's request path (see Architecture).
- **Secrets** (Twilio, Anthropic, DB connection, Twilio webhook validation
  token) live only in Azure Key Vault, referenced via managed identity.
- **A2P 10DLC / carrier compliance.** US application-to-person SMS requires
  brand + campaign registration with Twilio before reliable sending. This is a
  provisioning prerequisite, not code, but it gates go-live.
- **Safety.** Messages indicating threats of violence or self-harm are a
  distinct category from ordinary abuse (see Recommended additional features).

## Approaches considered

Stack was handed to the builder by the requester (Azure, .NET API, SPA,
database, Twilio); those are fixed. The real decision was **where AI
moderation runs**, given LLM latency vs. Twilio's fast-response expectation.

1. **Synchronous monolith.** One API; the Twilio webhook calls the LLM inline,
   decides, relays, and responds. Simplest, but a slow or failed LLM call
   stalls the webhook and triggers Twilio retries — fragile at the worst
   moment. **Rejected.**
2. **Monolith API + background queue. — CHOSEN.** One API and one database.
   The inbound webhook enqueues the message and returns 200 immediately. A
   background worker runs moderation, applies the admit/block/rephrase
   decision, relays via Twilio, and writes logs. Decouples the slow AI step
   from Twilio's timeout, gives automatic retries, keeps a single deployable
   codebase. Start with an in-process queue (e.g. `System.Threading.Channels`
   + hosted `BackgroundService`); the seam exists to move to Azure Service Bus
   if volume ever requires it.
3. **Event-driven microservices.** Separate ingestion / moderation / identity /
   notification services on Functions + Service Bus. Most scalable, far more
   moving parts than a two-people-per-case tool needs. **Rejected as
   over-built.**

**Chosen: Approach 2**, selected by the requester.

## The parts of the how, as decided

- **Backend:** ASP.NET Core Web API (my call).
- **Frontend:** React + TypeScript (Vite) for both the user SPA and the admin
  portal (my call). *(Alternative noted but not chosen: Blazor, to stay
  all-.NET.)*
- **Database:** Azure SQL (my call).
- **Secrets:** Azure Key Vault via managed identity (my call).
- **Moderation brain:** Claude via the Anthropic API (my call). Use the latest
  capable model for the moderation/rewrite decision; this is the product's
  core judgment and should not be under-powered.
- **SMS + number provisioning:** Twilio (requester's call).
- **SendGrid:** deferred. Login is phone-only, so email is off the critical
  path; SendGrid can later carry lawyer/export delivery if wanted (my call).
- **Number topology:** one shared Twilio number per case; the system
  disambiguates sender by their real cell number and routes A→B / B→A over
  that single line (my call, confirmed by requester).
- **Moderation architecture:** inbound Twilio webhook → enqueue → background
  worker moderates, decides, relays, logs (Approach 2, requester's call).
- **Moderation outcome model:** three tiers (clean / heated / abusive) plus a
  distinct **crisis** category (see below). Heated allows the sender's own
  non-abusive wording; abusive is a hard block with rephrase-or-accept-cleanup.
  The original off-topic tier was dropped on 2026-12-16: tone, not topic,
  decides delivery.
- **Crisis/safety category (in v1).** Messages signaling threats of violence
  or self-harm are their own category: the message is blocked, crisis/DV
  hotline resources are surfaced to the sender, and the attempt is always
  recorded to the evidentiary floor.
- **Fail mode:** if moderation cannot complete (LLM errors/timeouts after
  retries), the message is **held** in an undelivered `held` state until
  moderation succeeds or an admin reviews it — never delivered unmoderated.
- **Blocked-attempt notification:** when a message is blocked, the recipient
  is **not** notified; the attempt is still recorded to the floor.
- **Authorship tagging:** every stored message records whether its final text
  was user-written or AI-generated.
- **Logging:** default everything to the DB; user-lowerable above the fixed
  evidentiary floor (decision A).
- **Auth:** phone + texted 2FA for both registration and login; no passwords.
- **Over-SMS control:** a `help` command and config menu usable entirely by
  text.

## Recommended additional features (for requester sign-off, not yet in scope)

The requester invited suggestions. **Crisis/safety detection was accepted into
v1** (see "The parts of the how"). The following remain proposals; each is
product scope and needs an explicit yes before it enters the build:

- **Escalation cooldown / rate limiting.** When exchanges get hot or rapid,
  the moderator can slow the cadence (e.g. a brief hold) to break the
  tit-for-tat loop.
- **Lawyer/export package.** A time-ranged export (PDF/CSV) of delivered
  messages and blocked attempts, with authorship tags and a tamper-evident
  hash, for use in proceedings.
- **Topic tagging & summaries.** Tag each thread (support / alimony / kids /
  logistics) and offer periodic digests, so the parties and counsel can find
  what matters.
- **Quiet hours.** Per-user windows where non-urgent messages are held until
  morning.
- **Channel-exclusivity guidance (recommended).** The tool only protects
  someone if the other party can't bypass it. Recommend — in onboarding, the
  texted `help` menu, and the SPA — that a user who is being abused **block
  the other party's personal number on their own phone** and route all
  contact through the case number, so every message passes through moderation.
  This is advisory content (the block happens on the user's own device,
  outside this system), ideally a one-time onboarding step with iOS/Android
  "how to block a number" instructions for the protected party. Surfaces:
  Plan 3 SPA onboarding + the `help` menu copy (Task 9 `SmsCopy.HelpMenu`).

## What's left to the builder

- Database schema (cases, users, numbers, messages + authorship + tier +
  delivery state, moderation decisions, audit log, config), migrations.
- Exact SMS conversation state machine for the rephrase/accept-cleanup flow
  (how options are presented and captured over plain SMS).
- Moderation prompt design and the admit/block/rewrite decision contract
  (structured output), plus the civility/relevance rubric encoded from the
  rules above.
- 2FA code generation, delivery, expiry, and lockout policy.
- Twilio number-search UX and provisioning flow.
- Admin portal scope (case oversight, number management, moderation audit,
  user support) — to be detailed in the plan.
- Azure deployment topology (App Service / container, Azure SQL tier, Key
  Vault wiring, managed identity), CI/CD.
- Test strategy, including moderation-decision test fixtures.

## Builder-check calls (settled by me)

Resolved during the builder review; recorded here so they can be checked:

- **Routing:** an inbound SMS is matched to a case by the `To` (case) number,
  and to a party by the `From` (real cell). A message from an unrecognized
  `From` on a case line is **not relayed** (handled/ignored, logged).
- **A user may belong to multiple cases**, each with its own case number.
- **2FA + `HELP`/config traffic** is kept off the relay: 2FA codes and
  app-level messages are sent from a **separate application number**, and on a
  case line reserved commands (`HELP`, `STOP`, etc.) are **intercepted by the
  system, never relayed** to the other party.
- **A2P 10DLC:** a **single operator-level brand + campaign** covers all case
  numbers (via a Twilio Messaging Service); the operator is the registered
  brand, not the end user. Numbers can be purchased at setup, but reliable
  sending is gated by one-time campaign approval — the "instant number pick"
  UX provisions the number immediately and attaches it to the approved
  campaign.
- Floor immutability, export authorization, and retention: see Constraints.

## Resolved (previously open)

- **Floor owner:** fixed by the system for all cases.
- **Crisis/safety detection:** in v1.
- **Fail mode:** hold, never deliver unmoderated.
- **Blocked-attempt notification:** recipient not notified.
- **Evidence export:** either party + admin; no delete/alter.
