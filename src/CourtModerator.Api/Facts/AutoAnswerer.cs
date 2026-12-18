using System.Globalization;
using System.Text;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Facts;

/// <summary>A checked answer from the case record; <see cref="Facts"/> are the cited facts, newest first.</summary>
public sealed record AutoAnswer(string AnswerText, IReadOnlyList<CaseFact> Facts, string AnswerModel);

/// <summary>
/// Answers a parent's factual question about the other parent from the case record. Conservative:
/// any doubt (no covering fact, a newer unsettled fact, an uncited or unknown fact, a failed call)
/// returns null and the question is relayed as usual.
/// </summary>
public sealed class AutoAnswerer
{
    public const string ToolName = "record_answer";
    private const string ToolDescription =
        "Record whether the listed facts clearly answer the question, the one-sentence answer, and the ids of the facts it relies on.";
    internal const int MaxCandidates = 10;
    internal const int MaxTokens = 512;
    /// <summary>With no date asked, a payment claim older than this (by date and by statement) is too old to answer.</summary>
    internal const int RecentClaimDays = 31;

    internal const string RecordAnswerSchemaJson = """
        {
            "type": "object",
            "properties": {
                "answerable": { "type": "boolean", "description": "True only when the listed facts clearly and consistently answer the exact question." },
                "answer": { "type": "string", "description": "One sentence answering the question, stating only what the cited facts say. Omit when not answerable." },
                "fact_ids": { "type": "array", "description": "Ids of the listed facts the answer relies on.", "items": { "type": "string" } }
            },
            "required": ["answerable","fact_ids"],
            "additionalProperties": false
        }
        """;

    private readonly AppDbContext _db;
    private readonly IAnthropicInvoker _invoker;
    private readonly ILogger<AutoAnswerer> _logger;
    private readonly string _model;

    public AutoAnswerer(AppDbContext db, IAnthropicInvoker invoker, IConfiguration config, ILogger<AutoAnswerer> logger)
    {
        _db = db;
        _invoker = invoker;
        _logger = logger;
        var configured = config["Facts:AnswerModel"];
        _model = string.IsNullOrWhiteSpace(configured) ? DecisionApplier.ModelId : configured;
    }

    public async Task<AutoAnswer?> TryAnswerAsync(Message question, Party asker, Party other, FactQuestion q,
        CancellationToken ct)
    {
        if (!q.AboutOtherParent || !FactTopics.All.Contains(q.Topic))
            return null;
        if (asker.Id == other.Id || question.FromPartyId != asker.Id
            || asker.CaseId != question.CaseId || other.CaseId != question.CaseId)
            return null;

        // Asked period: From only means a single date; To before From is not a usable period.
        (DateOnly Start, DateOnly End)? period = null;
        if (q.From is { } start)
        {
            var end = q.To ?? start;
            if (end < start) return null;
            period = (start, end);
        }
        else if (q.To is not null)
            return null;

        // A party's work schedule comes only from that party; custody and support facts may be about either parent.
        var subjects = q.Topic == FactTopics.WorkSchedule ? new[] { other.Id } : new[] { other.Id, asker.Id };

        var @case = await _db.Cases.AsNoTracking().SingleAsync(c => c.Id == question.CaseId, ct);
        var zone = FactExtractor.ResolveZone(@case.TimeZone);
        var askedOn = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(question.CreatedAt, zone).DateTime);

        // SQLite cannot compare DateOnly/DateTimeOffset reliably, so coverage and ordering run in memory.
        var facts = await _db.CaseFacts.AsNoTracking()
            .Where(f => f.CaseId == question.CaseId && f.Topic == q.Topic && subjects.Contains(f.SubjectPartyId)
                        && (f.State == FactStates.Current || f.State == FactStates.Unsettled))
            .ToListAsync(ct);
        facts = facts.Where(f => period is { } p ? Covers(f, p.Start, p.End) : AppliesNow(f, askedOn, zone)).ToList();
        if (facts.Count == 0)
            return null;

        var sourceIds = facts.Select(f => f.SourceMessageId).Distinct().ToList();
        var sourceSenders = (await _db.Messages.AsNoTracking()
                .Where(m => sourceIds.Contains(m.Id) && m.CaseId == question.CaseId && m.DeliveryState == DeliveryState.Delivered)
                .Select(m => new { m.Id, m.FromPartyId })
                .ToListAsync(ct))
            .ToDictionary(m => m.Id, m => m.FromPartyId);

        var covering = facts
            .Where(f => f.State == FactStates.Current && sourceSenders.ContainsKey(f.SourceMessageId))
            .OrderBy(f => Specificity(f, period))
            .ThenByDescending(f => f.SourceSentAt)
            .ThenBy(f => f.Id)
            .ToList();
        if (covering.Count == 0)
            return null;

        // The two parents' statements are never weighed against each other: what each one said about
        // the period asked stays current (neither can supersede the other), so "newest wins" would
        // quietly side with whoever spoke last. Unless every covering fact is an agreement, facts from
        // both parents' messages mean a possible dispute: relay.
        if (covering.Select(f => sourceSenders[f.SourceMessageId]).Distinct().Count() > 1
            && !covering.All(f => f.Kind == FactKinds.Agreement))
        {
            _logger.LogInformation("Question {MessageId} not auto-answered: covering {Topic} facts come from both parents.",
                question.Id, q.Topic);
            return null;
        }

        var candidates = covering.Take(MaxCandidates).ToList();
        var winner = candidates[0];
        // An unsettled fact keeps its original SourceSentAt (nothing records when it was unsettled),
        // so block whenever a covering unsettled fact would rank at or ahead of the winner. Unsettled
        // facts whose source is no longer Delivered still block: deliberately conservative.
        if (facts.Any(f => f.State == FactStates.Unsettled && RanksAtOrAhead(f, winner, period)))
        {
            _logger.LogInformation("Question {MessageId} not auto-answered: an unsettled {Topic} fact covers it.",
                question.Id, q.Topic);
            return null;
        }

        // A message given up by extraction after the winning fact may have changed it: a hole.
        if (await FactRecord.GivenUpBetweenAsync(_db, question.CaseId, winner.SourceSentAt, question.CreatedAt, ct))
        {
            _logger.LogInformation("Question {MessageId} not auto-answered: a newer message could not be read for facts.",
                question.Id);
            return null;
        }

        var userText = BuildUserText(@case, question, asker, other, q, period, candidates, sourceSenders);

        string json;
        try
        {
            json = await _invoker.InvokeToolAsync(_model, ToolName, ToolDescription, RecordAnswerSchemaJson,
                FactPrompts.AnswerSystem, userText, ct, MaxTokens);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Answer call failed for question {MessageId}; relaying instead.", question.Id);
            return null;
        }

        if (!TryParse(json, out var answerable, out var answer, out var factIds))
        {
            _logger.LogWarning("Answer call for question {MessageId} returned malformed output; relaying instead.", question.Id);
            return null;
        }
        if (!answerable || string.IsNullOrWhiteSpace(answer) || factIds.Count == 0)
            return null;

        var byId = candidates.ToDictionary(f => f.Id.ToString(), StringComparer.OrdinalIgnoreCase);
        var cited = new List<CaseFact>();
        foreach (var id in factIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!byId.TryGetValue(id.Trim(), out var fact))
            {
                _logger.LogWarning("Answer for question {MessageId} cited fact {FactId}, which is not a candidate; relaying instead.",
                    question.Id, id);
                return null;
            }
            cited.Add(fact);
        }

        // What the asker's own message says about the other parent answers only when it is an agreement
        // the server verified (it accepts a proposal the other parent actually sent).
        if (cited.Any(f => f.SubjectPartyId == other.Id && sourceSenders[f.SourceMessageId] == asker.Id
                           && !(f.Kind == FactKinds.Agreement && f.AcceptedMessageId is not null)))
        {
            _logger.LogInformation("Answer for question {MessageId} cites the asker's own unverified word about the other parent; relaying instead.",
                question.Id);
            return null;
        }

        var text = FactExtractor.OneLine(answer).Trim();
        // A payment someone says they made is only ever reported as what they said: the answer must
        // start with "<claimant> said", and all cited claims must come from that one parent.
        var claimants = cited.Where(f => f.Kind == FactKinds.Claim).Select(f => f.SubjectPartyId).Distinct().ToList();
        if (claimants.Count > 1)
        {
            _logger.LogWarning("Answer for question {MessageId} cites claims from both parents; relaying instead.", question.Id);
            return null;
        }
        if (claimants.Count == 1 && claimants[0] == asker.Id)
        {
            // A parent's own claim cannot answer their question to the other parent.
            _logger.LogInformation("Answer for question {MessageId} cites the asker's own claim; relaying instead.", question.Id);
            return null;
        }
        // Support and alimony facts that are not agreements are also only reported as what was said.
        var attributed = cited
            .Where(f => f.Kind == FactKinds.Claim
                        || (f.Kind != FactKinds.Agreement && f.Topic is FactTopics.ChildSupport or FactTopics.Alimony))
            .Select(f => f.SubjectPartyId).Distinct().ToList();
        if (attributed.Count > 1)
        {
            _logger.LogWarning("Answer for question {MessageId} cites support statements about both parents; relaying instead.", question.Id);
            return null;
        }
        if (attributed.Count == 1)
        {
            var claimant = attributed[0] == asker.Id ? asker : other;
            var prefix = FactExtractor.OneLine(claimant.DisplayName).Trim() + " said";
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || (text.Length > prefix.Length && char.IsLetterOrDigit(text[prefix.Length])))
            {
                _logger.LogWarning("Answer for question {MessageId} states a claim without attributing it; relaying instead.", question.Id);
                return null;
            }
        }

        cited = cited.OrderByDescending(f => f.SourceSentAt).ThenBy(f => f.Id).ToList();
        return new AutoAnswer(text, cited, _model);
    }

    /// <summary>A non-recurring fact without an end date is a single day (To = From); only a recurring fact is open-ended.</summary>
    private static DateOnly? EffectiveTo(CaseFact f) => f.Recurrence is null && f.To is null ? f.From : f.To;

    /// <summary>
    /// With no date asked: a payment claim only when recent (its date and when it was said within
    /// <see cref="RecentClaimDays"/>); any other fact only when undated, an open-ended or still
    /// running pattern, or a one-off covering the question's local send date.
    /// </summary>
    internal static bool AppliesNow(CaseFact f, DateOnly askedOn, TimeZoneInfo zone)
    {
        if (f.Kind == FactKinds.Claim)
        {
            var since = askedOn.AddDays(-RecentClaimDays);
            var said = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(f.SourceSentAt, zone).DateTime);
            return said >= since && (EffectiveTo(f) ?? said) >= since;
        }
        if (f.From is not { } from)
            return true;
        if (f.Recurrence is not null)
            return f.To is not { } to || to >= askedOn;
        return from <= askedOn && EffectiveTo(f) >= askedOn;
    }

    private static bool IsSingleDate(CaseFact f) => f.Recurrence is null && f.From is { } from && EffectiveTo(f) == from;

    /// <summary>0 for a single-date exception when dates were asked (it beats a pattern regardless of age), else 1.</summary>
    private static int Specificity(CaseFact f, (DateOnly Start, DateOnly End)? period) =>
        period is not null && IsSingleDate(f) ? 0 : 1;

    private static bool RanksAtOrAhead(CaseFact f, CaseFact winner, (DateOnly Start, DateOnly End)? period)
    {
        var a = Specificity(f, period);
        var b = Specificity(winner, period);
        return a < b || (a == b && f.SourceSentAt >= winner.SourceSentAt);
    }

    /// <summary>
    /// True when the fact applies to some day in [start, end]: an undated fact never covers a date;
    /// a one-off fact covers From..To (just From when To is null); a recurring fact covers a day
    /// within its From/To (open when To is null) whose weekday recurs.
    /// </summary>
    internal static bool Covers(CaseFact f, DateOnly start, DateOnly end)
    {
        if (f.From is not { } from)
            return false;
        var lo = from > start ? from : start;
        var hi = EffectiveTo(f) is { } to && to < end ? to : end;
        if (lo > hi)
            return false;
        if (f.Recurrence is null)
            return true;

        var days = RecurrenceDays(f.Recurrence);
        for (var i = 0; i < 7; i++)
        {
            var d = lo.AddDays(i);
            if (d > hi) break;
            if (days.Contains(d.DayOfWeek)) return true;
        }
        return false;
    }

    private static HashSet<DayOfWeek> RecurrenceDays(string recurrence)
    {
        var set = new HashSet<DayOfWeek>();
        if (!recurrence.StartsWith("weekly:", StringComparison.Ordinal))
            return set; // unknown pattern: covers nothing
        foreach (var token in recurrence["weekly:".Length..].Split(','))
        {
            DayOfWeek? day = token.Trim() switch
            {
                "Mon" => DayOfWeek.Monday, "Tue" => DayOfWeek.Tuesday, "Wed" => DayOfWeek.Wednesday,
                "Thu" => DayOfWeek.Thursday, "Fri" => DayOfWeek.Friday, "Sat" => DayOfWeek.Saturday,
                "Sun" => DayOfWeek.Sunday, _ => null,
            };
            if (day is { } d) set.Add(d);
        }
        return set;
    }

    private static string BuildUserText(Case @case, Message question, Party asker, Party other, FactQuestion q,
        (DateOnly Start, DateOnly End)? period, List<CaseFact> candidates, Dictionary<Guid, Guid> sourceSenders)
    {
        var zone = FactExtractor.ResolveZone(@case.TimeZone);
        static string Clean(string s) => FactExtractor.NeutralizeFence(FactExtractor.OneLine(s));
        string Name(Guid partyId) => Clean(
            partyId == asker.Id ? asker.DisplayName : partyId == other.Id ? other.DisplayName : "unknown");
        static string Date(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "none";
        static string ToDate(CaseFact f) => EffectiveTo(f) is { } t ? Date(t) : f.From is null ? "none" : "open";
        static string Day(DateOnly d) => d.ToString("dddd yyyy-MM-dd", CultureInfo.InvariantCulture);

        var askerName = Clean(asker.DisplayName);
        var otherName = Clean(other.DisplayName);
        var sb = new StringBuilder();
        sb.AppendLine($"Case time zone: {zone.Id}");
        sb.AppendLine($"Question sent: {TimeZoneInfo.ConvertTime(question.CreatedAt, zone).ToString("dddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} (case local time)");
        sb.AppendLine($"Asker: {askerName}");
        sb.AppendLine($"Other parent: {otherName}");
        sb.AppendLine($"Topic: {q.Topic}");
        sb.AppendLine(period switch
        {
            null => "Asked about: no specific date",
            var (s, e) when s == e => $"Asked about: {Day(s)}",
            var (s, e) => $"Asked about: {Day(s)} to {Day(e)}",
        });
        sb.AppendLine($"In the question, \"you\"/\"your\" means {otherName} and \"I\"/\"me\"/\"my\" means {askerName}.");
        sb.AppendLine();

        sb.AppendLine("Candidate facts in order of precedence (when facts conflict, the FIRST listed takes precedence):");
        sb.AppendLine("id | subject | kind | from–to | recurrence | time_range | amount | details | stated by | stated on");
        foreach (var f in candidates)
        {
            var amount = f.Amount is { } a ? $"{a.ToString(CultureInfo.InvariantCulture)} {Clean(f.Currency ?? "")}" : "-";
            var stated = TimeZoneInfo.ConvertTime(f.SourceSentAt, zone).ToString("ddd yyyy-MM-dd", CultureInfo.InvariantCulture);
            sb.AppendLine($"{f.Id} | {Name(f.SubjectPartyId)} | {f.Kind} | {Date(f.From)}–{ToDate(f)} | " +
                          $"{f.Recurrence ?? "-"} | {f.TimeRange ?? "-"} | {amount} | " +
                          $"{Clean(f.Details)} | {Name(sourceSenders[f.SourceMessageId])} | {stated}");
        }
        sb.AppendLine();

        sb.AppendLine($"Question from {askerName} to {otherName}:");
        sb.AppendLine("<message>");
        sb.AppendLine(FactExtractor.NeutralizeFence(question.FinalText ?? question.OriginalText));
        sb.AppendLine("</message>");
        return sb.ToString();
    }

    private static bool TryParse(string json, out bool answerable, out string? answer, out List<string> factIds)
    {
        answerable = false;
        answer = null;
        factIds = [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("answerable", out var a) || a.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("fact_ids", out var ids) || ids.ValueKind != JsonValueKind.Array)
                return false;
            answerable = a.GetBoolean();
            if (root.TryGetProperty("answer", out var ans) && ans.ValueKind == JsonValueKind.String)
                answer = ans.GetString();
            foreach (var id in ids.EnumerateArray())
            {
                if (id.ValueKind != JsonValueKind.String) return false;
                factIds.Add(id.GetString()!);
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
