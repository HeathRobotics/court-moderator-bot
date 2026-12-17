# Parent Portal and Shared-Number Routing — Design

Date: 2026-12-17
Status: Draft, pending approval
Builds on: `2026-12-14-court-moderator-bot-design.md` (the "base spec"). Where this document
differs from the base spec, this document wins.

## Intent and the why

Parents need to see the conversation they have been having through the case line, and new
families need a way in that does not depend on the operator seeding the database by hand.
The base spec planned this as Plan 2 (identity and provisioning) and Plan 3 (user portal).

Two things learned on 2026-12-16/17 reshape that plan:

- **Buying a number per case is not practical.** A2P 10DLC registration, brand vetting and
  per-number linking made provisioning numbers on demand a liability. The requester's call:
  the platform has **one or more numbers configured in the system**, and for now exactly
  **one**: (207) 531-5825.
- **Carrier compliance is a product requirement.** The campaign (HashRate LLC brand, Standard,
  approved; campaign Customer Care, verified) was approved on the strength of the public
  pages and an opt-in flow where **each person consents for themselves**. The portal must
  keep that promise exactly as the public pages describe it.

## Goals

1. **Sign up and sign in by phone.** Phone number + a 6-digit code texted to it. No passwords,
   no email (base spec).
2. **Invite-only.** The operator issues single-use **invitation codes**; only an invited person
   can create a case. Anyone may sign up to **join** a case with a **join code** the first
   parent gives them.
3. **Create a case and invite the other parent.** The first parent names the other parent and
   receives a join code to pass on themselves. The system never texts anyone who has not
   opted in.
4. **Join a case** on the portal (sign-up form with the join code), or by texting
   `JOIN <code>` to the platform number.
5. **Shared-number routing.** All cases share the platform number. A text is routed by the
   sender's phone and their **active** cases:
   - one active case: it goes there;
   - several: the sender can start the text with the case ID (`#4821 …`) or the other
     person's name and a colon (`Alice: …`); otherwise the system holds the text and asks
     "Do you mean to send this message to 1) Alice or 2) Stephanie? Reply with the number or
     name." Replies `1`, `Alice` or `1) Alice` (any case, extra spaces ignored) all work.
6. **Sender label on every relay.** With one number, a recipient in several cases cannot tell
   senders apart, so every relayed text is prefixed `Name: ` (e.g. `Stephanie: Can we switch
   pickup to 5:30?`).
7. **Case picker and message history** in the portal, scoped to the signed-in user.
8. **Operator page** to create and list invitation codes.
9. The portal is served at `https://portal.heathrobotics.io` (already bound, with the public
   pages).

## Non-goals (this round)

- Dual-consent configuration changes, evidence export, the full admin portal (base spec
  Plan 4). They remain planned.
- Buying, picking or releasing phone numbers. The number-pick screen is dropped.
- More than one platform number in practice. The data model allows several; routing across
  several numbers is not built.
- Closing a case, deleting an account, changing a display name. (Close/delete requests go
  to the support email listed on the policies.)
- Real-time updates in the portal. History refreshes on load and on a Refresh button.

## Anti-goals (failure even if it "works")

- **Texting someone who did not opt in themselves.** No invitation SMS to a number typed in
  by the other parent. This is what the campaign was approved on.
- **A message reaching the wrong person.** Routing must never guess between two cases; any
  ambiguity is a question back to the sender.
- **One case's record revealing another case.** A text Ryan meant for Stephanie must never
  appear in Alice's case, its floor, or Alice's portal view.
- **The other parent's blocked abuse being shown to the recipient**, or a sender's blocked
  attempt disappearing from the sender's own record.
- **The public sign-up page drifting from what was registered.** The consent wording,
  the `/signup` URL and the HELP/STOP behavior stay as published.

## Constraints

- **One platform number, shared.** STOP to that number opts the person out of *every* case
  (Twilio enforces opt-out per number). The portal should say so near the consent box.
- **Campaign scope.** The campaign was registered as **Customer Care**. Sign-in codes are
  verification (2FA) traffic; before codes are sent to real users, the operator should add
  2FA coverage (switch to a Mixed / Low Volume Mixed campaign, which a Messaging Service
  holds only one of). This gates go-live of sign-in, not the build.
- **Evidence floor is per case** (base spec, hash-chained). Anything recorded before a text
  is routed to a case goes to a **per-user** log instead (see Routing).
- **Hosting:** the existing container app (scales to zero, max 1 replica). The first request
  after 30 idle minutes waits for a cold start (~5–10 s). The app cannot run timers while
  scaled to zero.
- **Twilio webhook must answer fast.** Routing decisions are DB lookups only; moderation
  stays on the background queue.
- **Secrets** stay in Key Vault; no new secret is required except the OTP hashing key
  (`Auth:OtpKey`) — generated by the operator with `read -rs`, never in chat.

## Approaches considered

### Where the portal runs (decided 2026-12-16)
1. **Inside the existing app, React build served from `wwwroot`. — CHOSEN** One origin, so a
   secure HttpOnly cookie carries the session; one deploy; no extra cost; scales to zero.
   Cost: cold start on the first visit after idle.
2. Azure Static Web Apps for the front end. Instant page load, but cross-origin auth plumbing
   or a $9/month tier, and data still waits for the cold API. Rejected.
3. Blazor. Base spec chose React; no reason to reverse. Rejected.

### How messages find their case (decided 2026-12-17)
1. **One number per case** (base spec). Clean routing, but needs on-demand number purchase and
   A2P linking per number. **Rejected by the requester** after registration experience.
2. **One shared number; sender selects the case when ambiguous. — CHOSEN** Prefix `#ID` or
   `Name:`, else a numbered question. Works with one number; extends to n numbers later.
3. One shared number, name prefix required on every text. Simpler, but burdens the common
   single-case user. Rejected.

## The parts of the how, as decided

### Identity and consent
- **User**: one row per phone (E.164, unique), display name, created time. `Party` gains
  `UserId`; a user may be a party in many cases, never twice in one case.
- **Existing data**: the seeded case's parties get users created by phone in the migration.
- **Consent record** per user: method (`web` or `sms-join`), the exact consent text version,
  time, and for web the IP and user agent. Written before any text is sent to them. Also
  appended to the floor of the case they create or join.
- **STOP/START**: Twilio enforces; the app already records `command.stop` / `command.start`.
  The portal shows "texts paused (you replied STOP)" if the latest command is STOP.

### Sign-in codes
- 6 digits, valid 10 minutes, single use, at most 5 wrong tries then the code is void.
- Stored only as HMAC-SHA256(code, `Auth:OtpKey`).
- Send limits: 1 per phone per 60 s, 5 per phone per hour, 20 per client IP per hour.
- Text: `Court Moderator: your sign-in code is 482913. It expires in 10 minutes. If you didn't
  request it, ignore this text.` (as registered).
- Sign-in for a phone with no account answers exactly like a real one ("If this number has an
  account, we texted a code") and sends nothing, so the form cannot be used to probe numbers.

### Sessions
- ASP.NET Core cookie auth: HttpOnly, Secure, SameSite=Lax, 7-day sliding expiry.
- Data-protection keys persisted to the database (container restarts must not sign everyone
  out).
- State-changing API calls require a custom request header (`X-Court-Moderator: 1`) in
  addition to the cookie, as CSRF defense.

### Codes
- **Invitation code** (operator → first parent): `INV-` + 6 letters/digits without lookalikes,
  single use, expires in 14 days. One code creates one case.
- **Join code** (first parent → second parent): 6 digits, one active code per pending case,
  expires in 14 days, can be regenerated from the portal (old one stops working).
- **Case ID**: 4 digits, unique among non-closed cases, shown as `#4821`.

### Case lifecycle
- Created by a signed-in user with an invitation code and the other parent's display name.
  Status **Pending** until the second parent joins, then **Active**.
- Texts from a parent whose only case is Pending get: `Court Moderator: <Name> hasn't joined
  yet. Your message was not sent.` Pending cases never count as routing targets.
- The other parent's phone is never entered by the first parent; it is learned when they
  join.

### Joining
- **Web**: `/signup` with the join code, name, phone, the consent box, then the sign-in code.
- **SMS**: `JOIN 731846` from any phone. Valid code: the sender becomes the case's second
  party (their display name is the one the first parent entered), consent recorded as
  `sms-join`, case becomes Active, both parents are notified:
  - joiner: the registered opt-in confirmation text;
  - first parent: `Court Moderator: <Name> joined your case #4821.`
  Invalid or expired code: `Court Moderator: that join code isn't valid. Ask for a new one.`
  After 5 failed JOIN attempts from one phone within 24 hours, further JOIN texts from that
  phone are ignored for the rest of the window, even with a valid code (added during build, to
  stop codes being guessed).
- A phone that is already the other party in that case, or is the first parent, cannot join
  it.

### Routing on the shared number (inbound)
Evaluated in this order for a text from phone P:
1. **Reserved keywords** (HELP, STOP, …) are checked first, so STOP or HELP never answers or
   cancels an open question (revised during planning).
2. **Open question** for P's user (at most one at a time across all their cases): a rephrase
   offer (existing `1`/`2`/`3`) or a recipient question (new). A reply that answers it is
   handled. A non-answer is treated as a new message and **cancels** the open question
   (rephrase: existing `rephrase.abandoned`; recipient question: `routing.abandoned`, the
   held text is not sent and the sender is told `Court Moderator: your earlier message wasn't
   sent because you sent a new one before choosing a person.`). HELP for a user with several
   active cases adds: `To pick a person, start with #<case ID> or their name and a colon.`
3. **`JOIN <code>`**.
4. **Unknown phone**: one reply per 24 h: `Court Moderator: this number is for invited
   members. Learn more at portal.heathrobotics.io. Reply STOP to opt out.` Logged, not
   relayed.
5. **Active cases** of P's user:
   - 0: `Court Moderator: you don't have an open case, so this message was not sent.`
   - 1: route there; a leading `#ID` or `Name:` matching that case is stripped too.
   - 2+: leading `#ID` of one of their active cases → that case. Leading `<Name>:` matching
     exactly one other party's display name (case-insensitive, trimmed) → that case. Prefix
     stripped; if nothing is left, reply `Court Moderator: your message to <Name> was empty,
     so nothing was sent.` Otherwise hold the text and ask the
     recipient question; options ordered alphabetically by name; duplicate names show the
     case ID too (`1) Alice (#4821)`).
- **Recipient question answers**: the option number, the name, or `n) Name`, case- and
  space-insensitive; `#4821` and `Alice (#4821)` also work. An unmatched single word of
  20 characters or fewer (likely a typo such as `Alcie`) repeats the question once; anything
  else (e.g. `be there at 5`) cancels the question with the abandoned notice and is handled
  as a new message (revised during build).
- **Options change while a question is open**: if any case shown in the question is no longer
  active, the question expires; a reply that would have answered it is dropped, never routed
  to the remaining case (revised during build).
- **Newest question wins**: if a rephrase offer is sent while a recipient question is open,
  the question is cancelled with the abandoned notice first, so `1`/`2`/`3` then answer the
  offer (revised during build).
- **Expiry**: a held text expires after 30 minutes. The app may be scaled to zero, so expiry
  is noticed lazily: the next time the sender texts, they are told `Court Moderator: your
  earlier message wasn't sent because we didn't hear which person it was for.` before the new
  text is handled. (Changes the earlier proposal of an immediate notice — no timers run while
  idle.)
- **Records**: the held text, the question, the answer and any expiry/abandonment go to a
  **per-user routing log** (not any case floor). When a text is routed, its message records
  `routedBy` (`only-case`, `case-id`, `name`, `question`) and the original receive time, and
  every floor snapshot of that message carries `routedBy` (revised during planning: there is
  no `message.received` floor event).

### Outbound
- Relays are prefixed `<sender display name>: ` — applies to clean messages, "send as
  written" and accepted AI versions. The floor records the exact text sent (`relayedText`).
- All system texts begin `Court Moderator:` except relays and receipts, which are already
  self-explanatory. Receipts keep `The message was delivered to <Name>.`

### Portal (React + TypeScript, Vite)
- Source in `web/`; the Docker build runs `npm ci && npm run build` and copies the output into
  `wwwroot/app`. The public static pages (`/`, `/privacy`, `/terms`) remain plain HTML.
  `/signup` becomes the working form with **identical consent wording**.
- Screens: Sign in (phone → code), Sign up (code, name, phone, consent → code), Cases (picker;
  skipped when the user has one case), Case (header with the other parent's name, `#ID`,
  status, join code if Pending; message history), Operator: Invitations.
- **What each parent sees in history**:
  - Their own messages: the text as they typed it; the text actually delivered when different
    (labelled "AI-suggested version sent" when authorship is AI); status in plain words
    (delivered, not delivered + reason, blocked, waiting for your choice, held for review,
    not sent).
  - The other parent's messages: only those relayed to them (delivered, or not delivered by
    the carrier), showing the delivered text only. No tier, no authorship, no blocked or
    held attempts.
  - Newest at the bottom; 50 at a time with "Load earlier".
- Operator is any signed-in user whose phone is in `Admin:Phones` (configuration). Operator
  page: create invitation code (optional note), list codes with status (unused, used by
  whom/when, expired).

### API (all under `/api`, JSON)
- `POST /auth/code` — `{ phone, mode: "signin" | "signup", code?, name?, consent? }`
- `POST /auth/verify` — `{ phone, otp }` → session cookie
- `POST /auth/logout`, `GET /me`
- `GET /cases`, `POST /cases` `{ invitationCode, otherParentName }`,
  `POST /cases/join` `{ joinCode }`, `POST /cases/{id}/join-code`
- `GET /cases/{id}/messages?before=<cursor>`
- `GET /admin/invitations`, `POST /admin/invitations` `{ note? }`

## What's left to the builder

- Table and column design for users, consent records, codes, routing log, data-protection
  keys, platform numbers; the migration that moves the seeded case onto users and the shared
  number.
- How `CaseNumber` becomes a platform-number table, and how `InboundRouter` changes.
- Rate-limit implementation (ASP.NET rate limiter vs. DB counters; must survive restarts for
  the per-phone limits).
- Front-end component structure, styling consistent with the public pages, front-end tests.
- Exact copy for portal screens (the SMS copy above is fixed).

## Calls made by the designer (for the requester to check)

- Join by SMS uses the name the first parent typed; the joiner can't set their own name yet.
- The recipient never sees whether a message was AI-suggested or moderated.
- Held-text expiry is reported on the sender's next text, not immediately.
- A single-word unmatched reply (≤ 20 characters) re-asks once; anything else is a new message
  and cancels the question (the held text is not sent, and the sender is told).
- Unknown phones get one informational reply per day.
- Sessions last 7 days of inactivity.
