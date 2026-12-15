namespace CourtModerator.Api.Moderation;

/// <summary>Who wrote a context message, relative to the sender of the message under review.</summary>
public enum Speaker
{
    Sender,
    OtherParent,
}

/// <summary>A prior, delivered message shown to the moderator as conversation context.</summary>
public record ContextMessage(Speaker Speaker, string Text);

public record ModerationRequest(string Text, IReadOnlyList<ContextMessage> RecentContext);
