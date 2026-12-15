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

    /// <summary>Options for a blocked (Abusive/OffTopic) message: it can never be sent as written.</summary>
    public const string RephraseOptions =
        "Reply 1 to write your own message, or 2 to send the suggested version.";

    /// <summary>Options for a Heated message with a suggested rewrite.</summary>
    public const string HeatedOptions =
        "Reply 1 to write your own message, 2 to send the suggested version, or 3 to send yours as written.";

    /// <summary>Options for a Heated message without a suggested rewrite: never offers 2.</summary>
    public const string HeatedOptionsNoRewrite =
        "Reply 1 to write your own message, or 3 to send yours as written.";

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
    /// Sent to the sender when a Heated message is held for voluntary rephrasing. The message
    /// has not been sent; the sender may write their own, send the suggested rewrite (when one
    /// exists), or send theirs as written.
    /// </summary>
    public static string RephraseOffer(string? suggestedRewrite)
    {
        const string intro =
            "Your message was flagged for tone and has not been sent. " +
            "Please consider rephrasing it.";

        return suggestedRewrite is { Length: > 0 }
            ? $"{intro}\n\nSuggested rewrite: \"{suggestedRewrite}\"\n\n{HeatedOptions}"
            : $"{intro}\n\n{HeatedOptionsNoRewrite}";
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
