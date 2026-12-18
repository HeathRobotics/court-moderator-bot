namespace CourtModerator.Api.Moderation;

/// <summary>Who wrote a context message, relative to the sender of the message under review.</summary>
public enum Speaker
{
    Sender,
    OtherParent,
}

/// <summary>A prior, delivered message shown to the moderator as conversation context.</summary>
public record ContextMessage(Speaker Speaker, string Text);

/// <summary>
/// <paramref name="SentAtLocal"/> is the send time in the case time zone (e.g. "Thu 2026-12-17 09:12"),
/// so relative dates such as "Thursday" can be resolved; empty when unknown.
/// </summary>
public record ModerationRequest(
    string Text,
    IReadOnlyList<ContextMessage> RecentContext,
    string SentAtLocal = "",
    string TimeZone = "America/New_York");
