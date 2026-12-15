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
        "If you are in danger, call 911. National DV Hotline: call 1-800-799-7233 or text START to 88788. Suicide & Crisis Lifeline: call or text 988.";

    public const string RephraseOptions =
        "Reply 1 to write your own message, or 2 to send the suggested version.";

    /// <summary>Sent to the sender when the suggested version fails its own moderation check.</summary>
    public const string RewriteNotSent =
        "The suggested version could not be sent. Please write your own message.";

    public const string WriteYourOwn = "OK \u2014 send your rewritten message now.";

    public const string HelpMenu =
        "Messages sent to this number are moderated and relayed to the other parent. " +
        "Reply STOP to opt out. " +
        "For your safety, block the other parent's personal number on your phone " +
        "and keep all contact on this number.";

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
            ? $"{intro}\n\nSuggested rewrite: \"{suggestedRewrite}\"\n\n{RephraseOptions}"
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
            ? $"{intro}\n\nSuggested rewrite: \"{suggestedRewrite}\"\n\n{RephraseOptions}"
            : intro;
    }
}
