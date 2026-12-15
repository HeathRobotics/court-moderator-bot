using System.Text.Json;
using CourtModerator.Api.Domain;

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

        return EnforceRelevance(new ModerationResult(tier, relevant, rationale, suggestedRewrite));
    }

    /// <summary>
    /// Only relevant messages may be delivered or offered "send as written": an irrelevant
    /// Clean or Heated ruling is treated as OffTopic. Abusive, OffTopic and Crisis are kept.
    /// </summary>
    public static ModerationResult EnforceRelevance(ModerationResult result) =>
        !result.Relevant && result.Tier is MessageTier.Clean or MessageTier.Heated
            ? result with { Tier = MessageTier.OffTopic }
            : result;
}
