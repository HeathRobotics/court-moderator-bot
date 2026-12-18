# Auto-answers from what the parents already said — design

Status: draft for approval (2026-12-18).

## Intent

Co-parents ask each other the same factual questions over and over: "Are you working
Thursday?", "Who has the kids this weekend?", "Did you send the support payment?". Every such
question is another contact between two people who are trying to have less of it, and in a
high-conflict case each contact is a chance for a fight.

Court Moderator already reads every message. This feature lets it keep track, for each
family, of what the parents have told each other about four things — **child support,
alimony payments, work schedules and child custody schedules** — and answer a question about
them itself, instead of passing the question to the other parent:

> Based on prior conversations I believe the answer to your question is that Stephanie will be
> working 4:30 PM to 10 PM on Thursday December 17th 2026. (From Stephanie's message on Dec 10.)

Success: fewer of these questions reach the other parent, and the answers given are right.

## Goals

- Keep a per-case record of facts about the four topics, taken only from messages that were
  delivered between the two parents.
- Answer a factual question about those topics from that record, when — and only when — the
  record clearly covers what was asked.
- A confident answer **replaces** the question: it is not relayed, and there is no "send it
  anyway" option (decided by the operator).
- Every auto-answer is **shown to both parents**: in both portal histories, and the other
  parent also gets a short text naming the question and the source message, so they can spot and
  correct a wrong answer (operator's choice, since many parents may never open the portal).
- Every auto-answer is recorded on the case's evidence floor.

## Non-goals

- Legal or financial advice; working out amounts owed, arrears or what a court order says.
- Facts from anywhere but delivered messages (no documents, court orders or portal forms yet).
- A portal page showing the stored record (a natural follow-up; this design keeps it possible).
- Topics beyond the four named.
- Answering questions that aren't questions to the other parent about those topics
  (e.g. "how does this service work?"). Questions about the asker's own facts ("when do I have
  the kids?") are relayed as today (builder-check call). Messages only arrive by SMS; the portal
  cannot send messages, so answers always go back by SMS.

## Anti-goals (failures even if it "works")

- An answer the other parent can't see.
- An answer built from something the asker was never told: blocked, held or never-delivered
  messages, moderation notes, or the other parent's original wording before an AI rewrite.
- A guess. When in doubt, the question goes to the other parent exactly as it does today.
- A wrong answer that looks certain: every answer names where it came from and when.

## Constraints

- Moderation stays first and unchanged: a heated, abusive or crisis message is handled exactly
  as today and is never auto-answered.
- Single-case and multi-case routing (Phase A) is unchanged; auto-answering happens after the
  message is routed to a case.
- Floor-first ordering as elsewhere: save, append to the floor, then send SMS.
- The other parent gets exactly one notice text per auto-answer, and only if they have not
  opted out (STOP); no reply is expected.
- Opt-in rules unchanged: both parents are opted-in parties of the case.
- Copy is plain and short; times are shown in the case's time zone.

## Approaches considered

- **A. Keep a running record (chosen by the operator).** Extract facts from each delivered message into a structured
  record; answer only from the record. Traceable and cheap per question, enables a portal page;
  a wrongly extracted fact persists until something newer replaces it.
- **B. Look it up when asked.** No record; at question time Claude reads recent delivered
  history and answers with a citation or declines. Simplest, never stale, but cost grows with
  history, nothing to show in the portal, and older arrangements fall out of the window.
- **C. Both.** Keep the record as in A, and before answering verify the candidate facts against
  everything delivered since they were stated. Safest; about twice the work and model cost of A.
  The operator first picked C, then chose A.

## Design

### 1. The record (case facts)

After a message reaches `Delivered`, the worker asks Claude to extract any facts about the four
topics from the text **the recipient actually received** (`FinalText`), with the message's
date/time and the sender's name as context. Each fact stores:

- case, topic (`child_support` | `alimony` | `work_schedule` | `custody_schedule`),
- whose fact it is (party) — e.g. whose work schedule, who pays, who has the children,
- when it applies: a specific date/time range, or a recurring pattern with a start (and optional
  end) date, resolved to absolute dates in the case's time zone relative to when the message was
  sent ("this Thursday" in a message sent Dec 15 → Dec 17),
- the details in plain words, plus structured amount/currency for payments where stated,
- whether it is a statement of fact/plan or only a proposal (only statements and agreed proposals
  are answerable — "can I have them Saturday?" is not a custody fact until agreed),
- the source message, the model, when it was extracted,
- superseded-by: when a later fact covers the same topic, party and period, the older one is
  marked superseded (kept, never deleted).

Extraction rules (builder-check calls):

- **Context.** The extraction call sees the new message plus the case's current facts and the
  last 20 delivered messages, so it can link an agreement ("Saturday works") to the proposal it
  accepts and resolve a vague change ("never mind, I swapped shifts", "cancel that") to the fact
  it changes.
- **Who can state a fact.** A fact about a party (their work schedule, a payment they made or will
  make) comes only from that party's own message. A custody arrangement or support amount comes
  from one parent's statement or from an agreement (one proposes, the other accepts). What one
  parent says about the other ("you're working Thursday") never creates or changes a fact, and
  questions and proposals never do.
- **Supersession by overlap.** A new fact supersedes current facts on the same topic and party
  whose periods overlap it. A single-date exception to a recurring pattern supersedes the pattern
  only for that date (the pattern still answers other dates). A change that the extractor can tie
  to a fact but can't state precisely ("the plan changed") marks that fact *unsettled*: it is no
  longer answerable until a newer fact covers the period.

Extraction runs off the relay path: a failure or slow model never delays delivery; it is retried
and logged. Extraction output is validated (topic in the list, dates parse, party belongs to the
case) and invalid facts are dropped. Facts are case-scoped: a parent in two cases never has
facts from one case used in the other.

On first deploy, a one-time backfill extracts facts from each case's existing delivered
messages, oldest first. A case answers no questions until its backfill has finished (per-case
flag); questions in the meantime are relayed (builder-check call).

### 2. Spotting a question

The moderation call is extended to also report whether the message is **only** a factual
question to the other parent about one of the four topics, the topic, whose fact it asks about,
and the date/period asked about (resolved to absolute dates). A message that mixes a question
with anything else ("Are you working Thursday? Also the school called") is relayed as today.

### 3. Answering (from the record)

Only for a message moderation rated clean and flagged as a pure question:

1. Find candidate facts: same case and topic, the party asked about, current (not superseded),
   covering the asked date/period.
2. If none → relay the question as today.
3. Answer call: give Claude the question and the candidate facts only (no message history).
   Claude returns either an answer citing the fact(s) it used, or "not sure" — required when the
   facts don't clearly cover the exact date or item, or when candidate facts conflict.
4. The server checks the answer: every cited fact was a candidate, and each cited fact's source
   message belongs to this case and was delivered. Any check failing → relay the question as
   today.
5. A confident, checked answer replaces the relay:
   - save the outcome (message state `AutoAnswered`, the answer text, cited facts and messages),
   - append `question.auto-answered` to the case floor with message id, question, answer, fact
     ids, source message ids and model ids,
   - text the asker: `Based on prior conversations I believe the answer to your question is that
     <answer>. (From <name>'s message on <date>.)` (`<name>` is "your" when the source is the
     asker's own message).
   - `<answer>` restates the cited fact as said, attributed when it is a claim rather than a plan
     — e.g. "Stephanie said she sent the $600 support payment on Dec 10" — never a conclusion the
     fact doesn't state (builder-check call: payment questions are answered only as "X said …").
     "You"/"your" in a question means the other parent; whose fact is asked about comes from the
     asker's identity plus the question.

   - text the other parent (unless they've replied STOP):
     `Court Moderator answered <asker>'s question about your <topic phrase> from your message on
     <date>: <answer>. Reply if that's wrong.` (`<topic phrase>`: "Thursday schedule",
     "custody schedule", "support payment", "alimony payment"; when the source is the asker's own
     message, "from <asker>'s message on <date>".)

The asker's question itself is never relayed in that case. The other parent's reply ("that's
wrong, I'm off Thursday") is an ordinary message: moderated and relayed like any other, and it
becomes a newer fact if it states one.

### 4. Portal history (shown to both)

- Asker sees their question with status "Answered automatically" and the answer beneath it.
- Other parent sees an entry (and has already had the notice text): "<Asker> asked: <question as delivered-quality text>. The service
  answered: <answer> (from your message on <date>)." — so they can correct it by texting.
- The question text shown is the moderated text (the same text that would have been relayed),
  never anything moderation would have blocked.

### 5. Corrections

There is no special correction command: if the other parent sees a wrong answer and texts a
correction ("No, I'm off Thursday"), that delivered message becomes a newer fact that supersedes
the old one, and the next question gets the new answer. Because there is no re-check against
later messages, supersession during extraction is what keeps the record current: extraction of
every delivered message must mark older facts on the same topic, party and period superseded.

### 6. Settings

- Case time zone: new case setting, default `America/New_York` (all current families are
  Eastern); used for resolving relative dates and showing times.
- Feature switch: config `AutoAnswers:Enabled` (default on in production once shipped) so it can
  be turned off without a deploy.
- Models: extraction and answering use configurable model ids (`Facts:ExtractionModel`,
  `Facts:AnswerModel`), defaulting to the moderation model.

## Left to the builder

Exact table and column names; prompt wording (with test cases for each topic and for proposals vs
agreements, relative dates, supersession, and "not sure"); retry/backoff for extraction; how the
moderation JSON is extended; portal component layout for the new history entry; backfill
batching.
