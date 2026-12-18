using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Facts;

/// <summary>
/// Turns one delivered message into case facts (four topics), superseding or unsettling older
/// facts. The model proposes; the server validates every item and drops what breaks the rules.
/// Throws when the model call fails so the caller can count the attempt and retry.
/// </summary>
public sealed partial class FactExtractor
{
    public const string ToolName = "record_facts";
    private const string ToolDescription =
        "Record the facts this message establishes about child support, alimony, work schedules and custody schedules, and which existing facts it supersedes or unsettles.";
    private const int ContextMessages = 20;
    /// <summary>Recent auto-answered questions shown so a terse "that's wrong" can reach the cited facts.</summary>
    private const int ContextAutoAnswers = 10;
    /// <summary>Dated one-off facts that ended more than this many days before the send date are not listed.</summary>
    internal const int ListedFactsDays = 60;
    private const string DefaultTimeZone = "America/New_York";
    /// <summary>Output budget for one extraction; a cut-off response throws rather than saving part of it.</summary>
    internal const int MaxTokens = 4096;

    internal const string RecordFactsSchemaJson = """
        {
            "type": "object",
            "properties": {
                "new_facts": {
                    "type": "array",
                    "description": "Facts the message establishes. Empty for questions, proposals, and anything off-topic.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "topic": { "type": "string", "enum": ["child_support","alimony","work_schedule","custody_schedule"] },
                            "subject": { "type": "string", "enum": ["sender","recipient"], "description": "Whose fact it is. recipient only for an agreement on custody_schedule, child_support or alimony." },
                            "kind": { "type": "string", "enum": ["statement","agreement","claim"] },
                            "from": { "type": "string", "description": "First date the fact applies to, yyyy-MM-dd, in the case time zone." },
                            "to": { "type": "string", "description": "Last date the fact applies to (inclusive), yyyy-MM-dd. Omit for an open-ended recurring pattern." },
                            "recurrence": { "type": "string", "description": "Repeating pattern, e.g. weekly:Tue,Thu (days Mon,Tue,Wed,Thu,Fri,Sat,Sun). Omit for one-off facts." },
                            "time_range": { "type": "string", "description": "24-hour local time range HH:mm-HH:mm, e.g. 16:30-22:00. Omit when no time is stated." },
                            "details": { "type": "string", "description": "One short third-person sentence of what was said." },
                            "amount": { "type": "number", "description": "Stated amount for a payment or support amount." },
                            "currency": { "type": "string", "description": "ISO currency code, e.g. USD." },
                            "accepts_message": { "type": "integer", "description": "For kind agreement only: the # number of the earlier delivered message from the recipient whose proposal the sender accepts. An agreement without it is not recorded." }
                        },
                        "required": ["topic","subject","kind","details"],
                        "additionalProperties": false
                    }
                },
                "supersede_fact_ids": {
                    "type": "array",
                    "description": "Ids of current facts that a new fact fully replaces (same topic, same parent, overlapping period).",
                    "items": { "type": "string" }
                },
                "unsettle_fact_ids": {
                    "type": "array",
                    "description": "Ids of current facts the message says changed without saying precisely how.",
                    "items": { "type": "string" }
                }
            },
            "required": ["new_facts","supersede_fact_ids","unsettle_fact_ids"],
            "additionalProperties": false
        }
        """;

    private readonly AppDbContext _db;
    private readonly IAnthropicInvoker _invoker;
    private readonly TimeProvider _time;
    private readonly ILogger<FactExtractor> _logger;
    private readonly string _model;

    public FactExtractor(AppDbContext db, IAnthropicInvoker invoker, TimeProvider time, IConfiguration config,
        ILogger<FactExtractor> logger)
    {
        _db = db;
        _invoker = invoker;
        _time = time;
        _logger = logger;
        var configured = config["Facts:ExtractionModel"];
        _model = string.IsNullOrWhiteSpace(configured) ? DecisionApplier.ModelId : configured;
    }

    public string Model => _model;

    public async Task ExtractAsync(Guid messageId, CancellationToken ct)
    {
        var message = await _db.Messages.SingleOrDefaultAsync(m => m.Id == messageId, ct);
        if (message is null || message.FactsExtractedAt is not null)
            return; // already done: a second run must never re-insert an older message's facts

        // Not (or no longer) Delivered: leave it pending, unmarked. The worker selects only Delivered
        // messages, so it is extracted if a late carrier callback makes it Delivered again.
        if (message.DeliveryState != DeliveryState.Delivered)
            return;
        if (string.IsNullOrWhiteSpace(message.FinalText))
        {
            await MarkExtractedAsync(message, ct);
            return;
        }

        var @case = await _db.Cases.AsNoTracking().SingleAsync(c => c.Id == message.CaseId, ct);
        var parties = await _db.Parties.AsNoTracking().Where(p => p.CaseId == message.CaseId).ToListAsync(ct);
        var sender = parties.SingleOrDefault(p => p.Id == message.FromPartyId);
        var recipient = message.ToPartyId is { } toId ? parties.SingleOrDefault(p => p.Id == toId) : null;
        if (sender is null || recipient is null)
        {
            _logger.LogWarning("Message {MessageId} sender or recipient is not a party of its case; no facts extracted.", message.Id);
            await MarkExtractedAsync(message, ct);
            return;
        }

        var zone = ResolveZone(@case.TimeZone);
        var sendDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(message.CreatedAt, zone).DateTime);

        // Recent questions answered from the record, so a reply like "That's wrong" can reach the
        // facts the answer cited. SQLite cannot order or compare DateTimeOffset: filtered in memory.
        var autoAnswers = (await _db.Messages.AsNoTracking()
                .Where(m => m.CaseId == message.CaseId && m.DeliveryState == DeliveryState.AutoAnswered
                            && m.AutoAnswerText != null)
                .Select(m => new { m.FromPartyId, m.FinalText, m.OriginalText, m.AutoAnswerText, m.AutoAnswerFactIds, m.CreatedAt })
                .ToListAsync(ct))
            .Where(m => m.CreatedAt < message.CreatedAt)
            .OrderByDescending(m => m.CreatedAt)
            .Take(ContextAutoAnswers)
            .Reverse()
            .Select(m => new AutoAnswerContext(m.FromPartyId, m.FinalText ?? m.OriginalText, m.AutoAnswerText!,
                ParseFactIds(m.AutoAnswerFactIds), m.CreatedAt))
            .ToList();
        var citedIds = autoAnswers.SelectMany(a => a.FactIds).ToHashSet();

        // Only facts stated before this message: an older message (retried or extracted out of order)
        // must never see, supersede or unsettle a newer fact. Past one-off facts that ended long ago
        // are left out (a schedule message cannot meaningfully replace them) unless a recent answer
        // cited them. SQLite cannot compare DateTimeOffset, so the filters run in memory.
        var listedFrom = sendDate.AddDays(-ListedFactsDays);
        var openFacts = (await _db.CaseFacts
                .Where(f => f.CaseId == message.CaseId && f.SourceMessageId != message.Id
                            && (f.State == FactStates.Current || f.State == FactStates.Unsettled))
                .ToListAsync(ct))
            .Where(f => f.SourceSentAt <= message.CreatedAt)
            .Where(f => f.Recurrence is not null || f.From is null || (f.To ?? f.From) >= listedFrom || citedIds.Contains(f.Id))
            .ToList();

        // SQLite cannot order or compare DateTimeOffset, so the window is chosen in memory.
        var context = (await _db.Messages.AsNoTracking()
                .Where(m => m.CaseId == message.CaseId && m.Id != message.Id && m.DeliveryState == DeliveryState.Delivered)
                .Select(m => new { m.Id, m.FromPartyId, m.FinalText, m.CreatedAt })
                .ToListAsync(ct))
            .Where(m => m.CreatedAt < message.CreatedAt && !string.IsNullOrWhiteSpace(m.FinalText))
            .OrderByDescending(m => m.CreatedAt)
            .Take(ContextMessages)
            .Reverse()
            .Select(m => new ContextMessage(m.Id, m.FromPartyId, m.FinalText!, m.CreatedAt))
            .ToList();

        var userText = BuildUserText(@case, zone, message, sender, recipient, parties, openFacts, context, autoAnswers);
        var json = await _invoker.InvokeToolAsync(_model, ToolName, ToolDescription, RecordFactsSchemaJson,
            FactPrompts.ExtractionSystem, userText, ct, MaxTokens);

        var output = Parse(json);
        var now = _time.GetUtcNow();

        var newFacts = new List<CaseFact>();
        foreach (var item in output.NewFacts)
        {
            var fact = Validate(item, message, sender, recipient, out var reason);
            if (fact is null)
            {
                _logger.LogInformation("Dropped extracted fact for message {MessageId}: {Reason}", message.Id, reason);
                continue;
            }
            if (fact.Kind == FactKinds.Agreement)
            {
                // An agreement must accept a proposal the recipient actually sent (in this case,
                // delivered, before this message): the context lists only such messages, so the
                // index must land on one from the recipient.
                var accepted = item.AcceptsMessage is { } n && n >= 1 && n <= context.Count ? context[n - 1] : null;
                if (accepted is not null && accepted.From == recipient.Id)
                    fact.AcceptedMessageId = accepted.Id;
                else if (fact.SubjectPartyId == sender.Id)
                {
                    // Unverified, but still what the sender says about their own arrangement.
                    fact.Kind = FactKinds.Statement;
                    _logger.LogInformation("Unverified agreement for message {MessageId} kept as a statement.", message.Id);
                }
                else
                {
                    _logger.LogInformation("Dropped extracted fact for message {MessageId}: agreement about the recipient accepts no proposal of theirs", message.Id);
                    continue;
                }
            }
            fact.Id = Guid.NewGuid();
            fact.CaseId = message.CaseId;
            fact.State = FactStates.Current;
            fact.SourceMessageId = message.Id;
            fact.SourceSentAt = message.CreatedAt;
            fact.ModelId = _model;
            fact.ExtractedAt = now;
            newFacts.Add(fact);
        }

        var open = openFacts.ToDictionary(f => f.Id);
        var superseded = new HashSet<Guid>();
        foreach (var raw in output.SupersedeIds)
        {
            if (!Guid.TryParse(raw, out var id) || !open.TryGetValue(id, out var old) || superseded.Contains(id))
                continue;
            var replacement = newFacts.FirstOrDefault(n => CanSupersede(n, old, sender));
            if (replacement is null)
            {
                // The model says this message changes the fact but gave no valid replacement (dropped
                // by validation, wrong topic or parent): it must not stay current. Unsettle it when the
                // sender may; otherwise ignore the request.
                if (CanUnsettle(old, sender))
                {
                    old.State = FactStates.Unsettled;
                    _logger.LogInformation("Unsettled fact {FactId} for message {MessageId}: supersede had no valid replacement.", id, message.Id);
                }
                else
                    _logger.LogInformation("Ignored supersede of fact {FactId} for message {MessageId}: no matching new fact.", id, message.Id);
                continue;
            }
            old.State = FactStates.Superseded;
            old.SupersededByFactId = replacement.Id;
            superseded.Add(id);
        }

        foreach (var raw in output.UnsettleIds)
        {
            if (!Guid.TryParse(raw, out var id) || !open.TryGetValue(id, out var old) || superseded.Contains(id))
                continue;
            if (!CanUnsettle(old, sender))
            {
                _logger.LogInformation("Ignored unsettle of fact {FactId} for message {MessageId}: {Topic} {Kind} fact of the other party.",
                    id, message.Id, old.Topic, old.Kind);
                continue;
            }
            old.State = FactStates.Unsettled;
        }

        _db.CaseFacts.AddRange(newFacts);
        message.FactsExtractedAt = now;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The sender's own facts can be replaced by any new fact on the same topic (for work_schedule,
    /// only by one about the sender). A fact about the other parent can be replaced only by an
    /// agreement on the same custody/support topic: what one parent says about the other never
    /// changes a fact.
    /// </summary>
    private static bool CanSupersede(CaseFact replacement, CaseFact old, Party sender)
    {
        if (replacement.Topic != old.Topic)
            return false;
        if (old.SubjectPartyId == sender.Id)
            return old.Topic != FactTopics.WorkSchedule || replacement.SubjectPartyId == sender.Id;
        return replacement.Kind == FactKinds.Agreement && FactTopics.AgreementTopics.Contains(old.Topic);
    }

    /// <summary>
    /// The sender may unsettle their own facts. A fact about the other parent may be unsettled only
    /// when it is a custody arrangement (a shared plan either parent can call off), never a claim:
    /// a payment someone says they made belongs to them alone.
    /// </summary>
    private static bool CanUnsettle(CaseFact old, Party sender) =>
        old.SubjectPartyId == sender.Id
        || (old.Topic == FactTopics.CustodySchedule && old.Kind != FactKinds.Claim);

    private async Task MarkExtractedAsync(Message message, CancellationToken ct)
    {
        message.FactsExtractedAt = _time.GetUtcNow();
        await _db.SaveChangesAsync(ct);
    }

    internal static TimeZoneInfo ResolveZone(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.FindSystemTimeZoneById(DefaultTimeZone);
    }

    private sealed record ContextMessage(Guid Id, Guid From, string Text, DateTimeOffset At);

    private sealed record AutoAnswerContext(Guid Asker, string Question, string Answer, List<Guid> FactIds, DateTimeOffset At);

    private static List<Guid> ParseFactIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<Guid>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static string BuildUserText(Case @case, TimeZoneInfo zone, Message message, Party sender, Party recipient,
        List<Party> parties, List<CaseFact> openFacts, List<ContextMessage> context, List<AutoAnswerContext> autoAnswers)
    {
        string Name(Guid partyId) => OneLine(parties.FirstOrDefault(p => p.Id == partyId)?.DisplayName ?? "unknown");
        static string Date(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "?";

        var local = TimeZoneInfo.ConvertTime(message.CreatedAt, zone);
        var sb = new StringBuilder();
        sb.AppendLine($"Case time zone: {zone.Id}");
        sb.AppendLine($"Message sent: {local.ToString("dddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} (case local time)");
        sb.AppendLine($"Sender: {OneLine(sender.DisplayName)}");
        sb.AppendLine($"Recipient: {OneLine(recipient.DisplayName)}");
        sb.AppendLine();

        void AppendFacts(string heading, IEnumerable<CaseFact> facts)
        {
            sb.AppendLine($"{heading} (id | topic | subject | from–to | recurrence | time_range | details):");
            var any = false;
            foreach (var f in facts.OrderBy(f => f.From ?? DateOnly.MinValue).ThenBy(f => f.Topic))
            {
                any = true;
                sb.AppendLine($"{f.Id} | {f.Topic} | {Name(f.SubjectPartyId)} | {Date(f.From)}–{Date(f.To)} | " +
                              $"{f.Recurrence ?? "-"} | {f.TimeRange ?? "-"} | {OneLine(f.Details)}");
            }
            if (!any) sb.AppendLine("(none)");
            sb.AppendLine();
        }

        AppendFacts("Current facts", openFacts.Where(f => f.State == FactStates.Current));
        AppendFacts("Unsettled facts (not answerable until restated)", openFacts.Where(f => f.State == FactStates.Unsettled));

        sb.AppendLine($"Earlier delivered messages, oldest first (last {ContextMessages}), numbered for accepts_message:");
        if (context.Count == 0) sb.AppendLine("(none)");
        for (var i = 0; i < context.Count; i++)
        {
            var m = context[i];
            var at = TimeZoneInfo.ConvertTime(m.At, zone).ToString("ddd yyyy-MM-dd", CultureInfo.InvariantCulture);
            sb.AppendLine($"#{i + 1} [{at}] {Name(m.From)}: {NeutralizeFence(OneLine(m.Text))}");
        }
        sb.AppendLine();

        sb.AppendLine($"Questions Court Moderator answered from the record, oldest first (last {ContextAutoAnswers}):");
        if (autoAnswers.Count == 0) sb.AppendLine("(none)");
        foreach (var a in autoAnswers)
        {
            var at = TimeZoneInfo.ConvertTime(a.At, zone).ToString("ddd yyyy-MM-dd", CultureInfo.InvariantCulture);
            var ids = a.FactIds.Count == 0 ? "none" : string.Join(", ", a.FactIds);
            sb.AppendLine($"[{at}] Court Moderator answered {Name(a.Asker)}'s question \"{NeutralizeFence(OneLine(a.Question))}\" " +
                          $"with: {NeutralizeFence(OneLine(a.Answer))} (cited fact ids: {ids})");
        }
        sb.AppendLine();

        sb.AppendLine($"Message to record facts from ({OneLine(sender.DisplayName)} to {OneLine(recipient.DisplayName)}):");
        sb.AppendLine("<message>");
        sb.AppendLine(NeutralizeFence(message.FinalText ?? ""));
        sb.AppendLine("</message>");
        return sb.ToString();
    }

    // A sender cannot close the <message> fence to forge the header lines (send date, names, facts).
    private static readonly Regex MessageFence = new(@"<\s*/?\s*message\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string NeutralizeFence(string text) => MessageFence.Replace(text, "[tag removed]");

    internal static string OneLine(string s) => s.ReplaceLineEndings(" ");

    // ---------------------------------------------------------------- parsing & validation

    private sealed record RawFact(string? Topic, string? Subject, string? Kind, string? From, string? To,
        string? Recurrence, string? TimeRange, string? Details, decimal? Amount, string? Currency, int? AcceptsMessage);

    private sealed record RawOutput(List<RawFact> NewFacts, List<string> SupersedeIds, List<string> UnsettleIds);

    private static RawOutput Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        // The schema is strict: a missing top-level array means malformed or truncated output.
        // Throw so the attempt is retried, rather than saving new facts without their supersedes.
        var arr = RequiredArray(root, "new_facts");
        var facts = new List<RawFact>();
        foreach (var e in arr.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            facts.Add(new RawFact(Str(e, "topic"), Str(e, "subject"), Str(e, "kind"), Str(e, "from"), Str(e, "to"),
                Str(e, "recurrence"), Str(e, "time_range"), Str(e, "details"),
                e.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetDecimal(out var d) ? d : null,
                Str(e, "currency"),
                e.TryGetProperty("accepts_message", out var am) && am.ValueKind == JsonValueKind.Number && am.TryGetInt32(out var n) ? n : null));
        }
        return new RawOutput(facts, Ids(root, "supersede_fact_ids"), Ids(root, "unsettle_fact_ids"));

        static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static List<string> Ids(JsonElement root, string name) =>
            RequiredArray(root, name).EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();

        static JsonElement RequiredArray(JsonElement root, string name) =>
            root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v
                : throw new InvalidOperationException($"{ToolName} output is missing the '{name}' array.");
    }

    [GeneratedRegex(@"^([01]\d|2[0-3]):[0-5]\d-([01]\d|2[0-4]):[0-5]\d$")]
    private static partial Regex TimeRangePattern();

    [GeneratedRegex(@"^weekly:(Mon|Tue|Wed|Thu|Fri|Sat|Sun)(,(Mon|Tue|Wed|Thu|Fri|Sat|Sun))*$")]
    private static partial Regex RecurrencePattern();

    private static CaseFact? Validate(RawFact raw, Message message, Party sender, Party recipient, out string reason)
    {
        reason = string.Empty;
        if (raw.Topic is null || !FactTopics.All.Contains(raw.Topic)) { reason = $"topic '{raw.Topic}'"; return null; }
        if (raw.Kind is null || !FactKinds.All.Contains(raw.Kind)) { reason = $"kind '{raw.Kind}'"; return null; }
        if (string.IsNullOrWhiteSpace(raw.Details)) { reason = "empty details"; return null; }

        Guid subject;
        if (raw.Subject == "sender") subject = sender.Id;
        else if (raw.Subject == "recipient")
        {
            // What one parent says about the other never creates a fact; only an agreement on
            // custody or support can make the recipient the subject.
            if (raw.Kind != FactKinds.Agreement || !FactTopics.AgreementTopics.Contains(raw.Topic))
            {
                reason = $"recipient subject with kind '{raw.Kind}' on {raw.Topic}";
                return null;
            }
            subject = recipient.Id;
        }
        else { reason = $"subject '{raw.Subject}'"; return null; }

        if (!TryDate(raw.From, out var from) || !TryDate(raw.To, out var to)) { reason = "unparseable date"; return null; }
        if (from is not null && to is not null && from > to) { reason = "from after to"; return null; }
        if (to is not null && from is null) { reason = "to without from"; return null; }

        var timeRange = Blank(raw.TimeRange);
        if (timeRange is not null && !TimeRangePattern().IsMatch(timeRange)) { reason = $"time_range '{timeRange}'"; return null; }

        var recurrence = Blank(raw.Recurrence);
        if (recurrence is not null)
        {
            if (!RecurrencePattern().IsMatch(recurrence)) { reason = $"recurrence '{recurrence}'"; return null; }
            if (from is null) { reason = "recurrence without a start date"; return null; }
        }
        else if (from is not null && to is null)
            to = from; // a one-off fact without an end date is a single day, never open-ended

        if (raw.Amount is < 0) { reason = "negative amount"; return null; }
        var currency = Blank(raw.Currency)?.ToUpperInvariant();

        return new CaseFact
        {
            Topic = raw.Topic,
            SubjectPartyId = subject,
            Kind = raw.Kind,
            From = from,
            To = to,
            Recurrence = recurrence,
            TimeRange = timeRange,
            Details = raw.Details.Trim(),
            Amount = raw.Amount,
            Currency = raw.Amount is null ? null : currency ?? "USD",
        };
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static bool TryDate(string? s, out DateOnly? date)
    {
        date = null;
        if (string.IsNullOrWhiteSpace(s)) return true;
        if (!DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return false;
        date = d;
        return true;
    }
}
