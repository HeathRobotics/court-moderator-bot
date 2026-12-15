# Court Moderator Bot

An AI-moderated SMS relay for two people who can't communicate civilly — for
example, co-parents or an ex-couple working through a divorce. Each party texts
a shared phone number; an AI moderator sits in the middle and rules on every
message before it is delivered.

> **Why this exists.** When one party uses messaging to abuse or wear the other
> down, the exchanges escalate and the messages that actually matter (support,
> alimony, the children, scheduling) get lost. This tool refuses to carry abuse
> and keeps both sides on what's relevant — while preserving an evidentiary
> record that can't be quietly erased.

## What it does

Every outbound message clears two bars — **civil enough** and **relevant** —
with four outcomes:

- **Clean** → delivered as-is.
- **Heated / rude** → the AI offers a rephrase; the sender may still send their
  own non-abusive wording.
- **Abusive, or off-topic / a past grievance** → **blocked**. The sender must
  rephrase or accept the AI's cleaned version, or it isn't delivered. The
  recipient is not notified of a blocked attempt.
- **Crisis** (threats of violence or self-harm) → blocked, with crisis/DV
  hotline resources surfaced to the sender.

Relevance scope is support, alimony, the children, and scheduling/logistics.
The rule on the past: a past fact bearing on a current obligation passes
("you missed last month's support payment"); a past wrong raised to wound is
blocked ("you cheated and wrecked this family").

### Key design decisions

- **Hard moderation gate** — there is no "send anyway" for anything flagged
  abusive.
- **Evidentiary floor** — delivered messages and blocked abusive attempts are
  always retained in an append-only, hash-chained (tamper-evident) log, set by
  the system and lowerable by no one. Either party or an admin can export it;
  nobody can delete or alter it.
- **Every message is tagged by authorship** — user-written vs. AI-generated.
- **Phone-only identity** — registration and login by phone number + a texted
  2FA code. No email/password.
- **Multiple cases per user** — a user's identity is their phone number and can
  belong to many cases (each with its own number); a case picker is shown after
  login.
- **Dual-consent config changes** — once both parties are established, a change
  to a shared setting is applied only when both confirm it.
- **Channel-exclusivity guidance** — onboarding recommends the protected party
  block the other party's personal number so all contact routes through the bot.

## Architecture

A single ASP.NET Core Web API (a modular monolith). Moderation runs **off** the
Twilio webhook's request path so slow/failed LLM calls can't stall it:

```
Inbound SMS ──► Twilio webhook ──► validate + route + enqueue ──► 200 OK
                                                │
                                                ▼
                                   in-process queue (Channel)
                                                │
                                                ▼
                        background worker: moderate (Claude) ─► decide
                        ─► relay via Twilio / block / hold / crisis
                        ─► append to the evidentiary floor
```

If moderation can't complete (LLM errors/timeouts after retries), the message
is **held**, never delivered unmoderated.

## Tech stack

- **.NET 11** / ASP.NET Core Web API
- **EF Core 11** on **Azure SQL** (SQLite in-memory for tests)
- **Claude** (Anthropic API, model `claude-opus-4-8`) for moderation
- **Twilio** for SMS and per-case number provisioning
- **Azure Key Vault** for secrets (via managed identity)
- Planned: **React + TypeScript** SPA (user portal) and admin portal
- Tests: **xUnit** + `WebApplicationFactory`

## Repository layout

```
src/CourtModerator.Api/        ASP.NET Core API (domain, data, moderation, floor, worker)
tests/CourtModerator.Api.Tests/  xUnit tests
docs/superpowers/specs/        Design docs
docs/superpowers/plans/        Implementation plans
```

## Build & test

Requires the .NET 11 SDK.

```bash
dotnet build CourtModerator.sln          # build (warnings are errors)
dotnet test CourtModerator.sln           # run all tests
# run a single test:
dotnet test --filter "FullyQualifiedName~HealthEndpointTests.ReturnsOk"
```

## Status

Under active development. Work is sequenced into plans, each shipping working,
tested software on its own:

- **Plan 1 — Backend moderation-relay core** *(in progress)*: domain model,
  append-only floor, moderation contract + Claude moderator, Twilio sender,
  inbound webhook, background worker + decision application, the rephrase state
  machine, and `HELP` command handling.
- **Plan 2 — Identity & provisioning**: phone + 2FA auth, invites, Twilio number
  search/provision, case creation, dual-consent config changes.
- **Plan 3 — User SPA**: post-login case picker, message history, config,
  evidence export, onboarding guidance.
- **Plan 4 — Admin portal**: case oversight, held-message review, number
  management, moderation audit, floor verification/export.

See the design and plans under [`docs/superpowers/`](docs/superpowers/).

> This is a private tool, not an official or court-operated system, and is not a
> substitute for a lawyer, mediator, or therapist.
