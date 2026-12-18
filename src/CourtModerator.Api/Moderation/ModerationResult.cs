using CourtModerator.Api.Domain;

namespace CourtModerator.Api.Moderation;

/// <summary>
/// A message that is entirely one factual question to the other parent about one fact topic.
/// <paramref name="AboutOtherParent"/> is false when the asker asks about their own facts.
/// </summary>
public record FactQuestion(string Topic, bool AboutOtherParent, DateOnly? From, DateOnly? To);

public record ModerationResult(
    MessageTier Tier,
    bool Relevant,
    string Rationale,
    string? SuggestedRewrite,
    FactQuestion? Question = null);
