using System.Globalization;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Moderation;

namespace CourtModerator.Api.Facts;

/// <summary>Exact SMS copy for an auto-answered question (asker reply and other-parent notice).</summary>
public static class AutoAnswerCopy
{
    /// <summary>The reply to the asker. <paramref name="source"/> is the newest cited fact.</summary>
    public static string ForAsker(string answer, Party asker, CaseFact source, Party sourceParty, string timeZone)
    {
        var sourceName = sourceParty.Id == asker.Id ? "your" : $"{sourceParty.DisplayName}'s";
        return $"Based on prior conversations I believe the answer to your question is that {Clean(answer)}. " +
               $"(From {sourceName} message on {Date(source, timeZone)}.)";
    }

    /// <summary>The notice to the other parent, sent only when their texts are not paused.</summary>
    public static string ForOther(string answer, Party asker, Party other, CaseFact source, Party sourceParty,
        FactQuestion q, string timeZone)
    {
        var from = sourceParty.Id == asker.Id ? $"{asker.DisplayName}'s" : "your";
        return $"Court Moderator answered {asker.DisplayName}'s question about your {TopicPhrase(q)} " +
               $"from {from} message on {Date(source, timeZone)}: {Clean(answer)}. Reply if that's wrong.";
    }

    /// <summary>Where the answer came from, shown with it in the portal history for both parents.</summary>
    public static string SourceNote(CaseFact source, Party sourceParty, string timeZone) =>
        $"(from {FactExtractor.OneLine(sourceParty.DisplayName).Trim()}'s message on {Date(source, timeZone)})";

    internal static string TopicPhrase(FactQuestion q) => q.Topic switch
    {
        FactTopics.WorkSchedule when q.From is { } d && (q.To is null || q.To == d) =>
            $"{d.DayOfWeek.ToString()} schedule",
        FactTopics.WorkSchedule => "work schedule",
        FactTopics.CustodySchedule => "custody schedule",
        FactTopics.ChildSupport => "support payment",
        FactTopics.Alimony => "alimony payment",
        _ => "schedule",
    };

    private static string Date(CaseFact source, string timeZone) =>
        TimeZoneInfo.ConvertTime(source.SourceSentAt, FactExtractor.ResolveZone(timeZone))
            .ToString("MMM d", CultureInfo.InvariantCulture);

    /// <summary>The answer as it appears in the copy: one line, exactly one trailing period removed (the copy supplies its own).</summary>
    internal static string Clean(string answer)
    {
        var a = FactExtractor.OneLine(answer).Trim();
        return a.EndsWith('.') ? a[..^1] : a;
    }
}
