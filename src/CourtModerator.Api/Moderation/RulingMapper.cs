using System.Text.Json;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Facts;

namespace CourtModerator.Api.Moderation;

/// <summary>
/// Pure static mapper: parses the record_ruling tool-input JSON into a ModerationResult.
/// </summary>
public static class RulingMapper
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Parses the tool-input JSON produced by the record_ruling tool call.
    /// </summary>
    /// <param name="toolInputJson">
    /// JSON string with shape:
    /// { tier, relevant, rationale, suggested_rewrite }
    /// </param>
    /// <returns>A fully populated <see cref="ModerationResult"/>.</returns>
    /// <exception cref="InvalidOperationException">When the JSON is missing required fields or the tier is unrecognised.</exception>
    public static ModerationResult Map(string toolInputJson)
    {
        using var doc = JsonDocument.Parse(toolInputJson);
        var root = doc.RootElement;

        var tierStr = root.GetProperty("tier").GetString()
            ?? throw new InvalidOperationException("record_ruling JSON missing 'tier'.");

        if (!Enum.TryParse<MessageTier>(tierStr, ignoreCase: true, out var tier))
            throw new InvalidOperationException($"Unrecognised tier value: '{tierStr}'.");

        var relevant = root.GetProperty("relevant").GetBoolean();
        var rationale = root.GetProperty("rationale").GetString()
            ?? throw new InvalidOperationException("record_ruling JSON missing 'rationale'.");

        string? suggestedRewrite = null;
        if (root.TryGetProperty("suggested_rewrite", out var rwEl)
            && rwEl.ValueKind == JsonValueKind.String)
        {
            var rw = rwEl.GetString();
            if (!string.IsNullOrEmpty(rw))
                suggestedRewrite = rw;
        }

        // A Crisis message is never rewritten for sending; discard any rewrite the model gave.
        if (tier == MessageTier.Crisis)
            suggestedRewrite = null;

        // Relevance is recorded but no longer decides delivery: tone alone sets the tier.
        var question = tier == MessageTier.Clean ? MapQuestion(root) : null;
        return new ModerationResult(tier, relevant, rationale, suggestedRewrite, question);
    }

    // Never throws: anything malformed simply means "no question".
    private static FactQuestion? MapQuestion(JsonElement root)
    {
        if (!root.TryGetProperty("question", out var q) || q.ValueKind != JsonValueKind.Object)
            return null;

        var topic = Str(q, "topic");
        if (topic is null || !FactTopics.All.Contains(topic))
            return null;

        var about = Str(q, "about");
        if (about is not ("other_parent" or "self"))
            return null;

        if (!TryDate(q, "from", out var from) || !TryDate(q, "to", out var to))
            return null;

        if (from > to) (from, to) = (to, from);

        return new FactQuestion(topic, about == "other_parent", from, to);
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    // Absent/empty is fine (null date); present but unparsable fails.
    private static bool TryDate(JsonElement o, string name, out DateOnly? date)
    {
        date = null;
        var s = Str(o, name);
        if (string.IsNullOrWhiteSpace(s)) return true;
        if (!DateOnly.TryParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var d))
            return false;
        date = d;
        return true;
    }
}
