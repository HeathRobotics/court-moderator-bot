namespace CourtModerator.Api.Moderation;

public record ModerationRequest(string Text, IReadOnlyList<string> RecentContext);
