using CourtModerator.Api.Domain;

namespace CourtModerator.Api.Moderation;

public record ModerationResult(MessageTier Tier, bool Relevant, string Rationale, string? SuggestedRewrite);
