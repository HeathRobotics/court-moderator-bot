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
all**, on two bars: civil enough, and relevant to their actual situation.
Clean messages pass. Heated ones get a coaching rewrite. Abusive or
off-topic/grievance messages are **blocked** — they do not reach the other
person — and the sender is asked to rephrase or accept a cleaned version. If a
message cannot be made civil *and* relevant, it does not go through.

The channel itself refuses to carry abuse, so one party cannot wear the other
down by brute force, and neither has to see the other's real phone number.

## Goals

- A phone-number-addressable SMS relay between two parties in a case, routed
  through **one shared Twilio number per case**.
- AI moderation on every outbound message with a three-tier outcome:
  - **Clean** → relayed as-is.
  - **Heated / rude** → AI offers a rephrase; sender may still send their own
    (non-abusive) wording.
  - **Abusive, or off-topic/grievance** → **blocked**; sender must rephrase or
    accept the AI's cleaned version, or it is not delivered.
- Relevance scope: support, alimony, the children, and scheduling/logistics.
  The moderator keeps them on these topics.
- Relevance rule for the past: **a past fact that bears on a current
  obligation passes** ("you missed last month's support payment"); **a past
  wrong raised to wound or score points is blocked** ("you cheated and wrecked
  this family").
- Every stored message is tagged by authorship: **user-written** vs
  **AI-generated/cleaned**.
- Logging defaults to **everything in the database**; users may decrease the
  level, but not below an **evidentiary floor** (see Constraints). This is
  decision **A** from brainstorming.
- Phone-only identity: **registration and login by phone number + a 2FA code**
  texted to that number. No email/password login anywhere.
- A user can **invite the other party** to their case.
- A user can **pick a phone number** in or near their area code at setup
  (Twilio number search + provision).
- A **user SPA** and a separate **admin portal**.
- A texted **`help` / config menu**: a user can see and change their config
  over SMS without the app.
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
  - **Open for approval:** who sets the case-level floor configuration at
    creation — the inviting user, or fixed by the system for all cases. (My
    recommendation: fixed by the system, so it cannot be negotiated away. See
    "Open questions".)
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
- **Moderation outcome model:** three tiers (clean / heated / abusive-or-
  off-topic) as above. Heated allows the sender's own non-abusive wording;
  abusive/off-topic is a hard block with rephrase-or-accept-cleanup.
- **Authorship tagging:** every stored message records whether its final text
  was user-written or AI-generated.
- **Logging:** default everything to the DB; user-lowerable above the fixed
  evidentiary floor (decision A).
- **Auth:** phone + texted 2FA for both registration and login; no passwords.
- **Over-SMS control:** a `help` command and config menu usable entirely by
  text.

## Recommended additional features (for requester sign-off, not yet in scope)

The requester invited suggestions. These are proposals; each is product scope
and needs an explicit yes before it enters the build:

- **Crisis / safety detection.** Treat threats of violence or self-harm as
  their own category: block as a hostile message, surface crisis/DV hotline
  resources to the sender and/or recipient, and record the attempt in the
  non-lowerable floor. Strongly recommended given the domestic-abuse context.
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

## Open questions (for approval)

1. **Who sets the case-level evidentiary floor?** Recommendation: fixed by the
   system for all cases, so neither party can negotiate it away. (Alternative:
   the inviting user sets it.)
2. **Which recommended additional features (if any) are in scope for v1?** My
   strong recommendation is to include **crisis/safety detection** from the
   start given the context; the rest can wait.
