namespace CourtModerator.Api.Worker;

/// <summary>
/// Canonical outgoing-message copy for moderation responses.
/// Wording is kept clear, non-judgmental, and action-oriented.
/// </summary>
public static class SmsCopy
{
    /// <summary>
    /// Crisis / domestic-violence safety resources sent when a Crisis-tier message is detected.
    /// The recipient gets NOTHING; only the sender sees this.
    /// </summary>
    public const string CrisisResources =
        "If you are in danger, call 911. " +
        "24/7 support: 1-800-799-7233 (National DV Hotline). " +
        "Text START to 88788 (Crisis Text Line).";

    /// <summary>
    /// Sent to the sender when a Heated message is held for voluntary rephrasing.
    /// Includes the AI-suggested rewrite when one is available.
    /// </summary>
    public static string RephraseOffer(string? suggestedRewrite)
    {
        const string intro =
            "Your message was flagged for tone. " +
            "Please consider rephrasing before it is forwarded.";

        return suggestedRewrite is { Length: > 0 }
            ? $"{intro}\n\nSuggested rewrite: \"{suggestedRewrite}\""
            : intro;
    }

    /// <summary>
    /// Sent to the sender when a message is blocked (Abusive or OffTopic tier).
    /// Includes the AI-suggested rewrite when one is available.
    /// </summary>
    public static string BlockedRephrase(string? suggestedRewrite)
    {
        const string intro =
            "Your message was not forwarded because it did not meet communication guidelines. " +
            "You are welcome to send a revised message.";

        return suggestedRewrite is { Length: > 0 }
            ? $"{intro}\n\nSuggested rewrite: \"{suggestedRewrite}\""
            : intro;
    }
}
