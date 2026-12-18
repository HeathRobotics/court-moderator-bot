using CourtModerator.Api.Inbound;

namespace CourtModerator.Api.Worker;

/// <summary>
/// Canonical outgoing-message copy for moderation responses.
/// Wording is kept clear, non-judgmental, and action-oriented.
/// </summary>
public static class SmsCopy
{
    /// <summary>
    /// Body of a relayed text. All cases share one platform number, so the recipient needs to see
    /// who wrote it.
    /// </summary>
    public static string Relay(string senderName, string text) => $"{senderName}: {text}";

    // ── Shared-number routing ──

    /// <summary>
    /// Asks which person a text is for. Names shared by several options get the case ID appended so
    /// the options stay distinguishable.
    /// </summary>
    public static string WhichPerson(IReadOnlyList<CaseOption> ordered)
    {
        var labels = ordered
            .Select((o, i) => ordered.Count(x => string.Equals(x.OtherName, o.OtherName, StringComparison.OrdinalIgnoreCase)) > 1
                ? $"{i + 1}) {o.OtherName} (#{o.ShortId})"
                : $"{i + 1}) {o.OtherName}")
            .ToList();
        var list = labels.Count == 1
            ? labels[0]
            : $"{string.Join(", ", labels.Take(labels.Count - 1))} or {labels[^1]}";
        return $"Do you mean to send this message to {list}? Reply with the number or name.";
    }

    public static string NotJoinedYet(string name) =>
        $"Court Moderator: {name} hasn't joined yet. Your message was not sent.";

    public const string NoOpenCase =
        "Court Moderator: you don't have an open case, so this message was not sent.";

    public const string UnknownSender =
        "Court Moderator: this number is for invited members. Learn more at portal.heathrobotics.io. Reply STOP to opt out.";

    public const string RoutingExpired =
        "Court Moderator: your earlier message wasn't sent because we didn't hear which person it was for.";

    public const string RoutingAbandoned =
        "Court Moderator: your earlier message wasn't sent because you sent a new one before choosing a person.";

    public static string EmptyAfterPrefix(string name) =>
        $"Court Moderator: your message to {name} was empty, so nothing was sent.";

    /// <summary>Appended to <see cref="HelpMenu"/> for users with two or more active cases.</summary>
    public const string HelpMultiCaseSuffix =
        " To pick a person, start with #<case ID> or their name and a colon.";

    public const string JoinInvalid =
        "Court Moderator: that join code isn't valid. Ask for a new one.";

    public const string OptInConfirmation =
        "Court Moderator: you're signed up for case messages. Msg frequency varies. Msg & data rates may apply. Reply HELP for help, STOP to opt out.";

    public static string JoinedNotice(string name, string shortId) =>
        $"Court Moderator: {name} joined your case #{shortId}.";

    public static string SignInCode(string code) =>
        $"Court Moderator: your sign-in code is {code}. It expires in 10 minutes. If you didn't request it, ignore this text.";

    // ── Delivery receipts: every sender is told whether each relayed message arrived. ──

    /// <summary>Sent to the sender once the carrier confirms the relay reached the recipient.</summary>
    public static string Delivered(string recipientName) => $"The message was delivered to {recipientName}.";

    /// <summary>Sent to the sender when the relay failed, with a short, plain explanation.</summary>
    public static string NotDelivered(string recipientName, int? errorCode) =>
        $"Not delivered to {recipientName}: {DeliveryProblem(errorCode)}";

    /// <summary>Sent to the sender when the message could not be processed on our side.</summary>
    public static string NotDeliveredTemporary(string recipientName) =>
        $"Not delivered to {recipientName}: a temporary problem on our end. Please try sending it again.";

    /// <summary>Plain-language reason for a Twilio / carrier error code.</summary>
    private static string DeliveryProblem(int? errorCode) => errorCode switch
    {
        // Unregistered A2P 10DLC (30034) or unverified toll-free (30032) sending number.
        30034 or 30032 => "this number is still being registered with phone carriers. Please try again later.",
        30003 => "their phone is unreachable (it may be off or out of service). Please try again later.",
        30004 => "the message was blocked by their phone or carrier.",
        30005 => "their number is unknown or no longer in service.",
        30006 => "their number can't receive texts (it may be a landline).",
        30007 => "their carrier filtered it as spam.",
        21610 => "they have opted out of texts from this number.",
        21211 or 21614 => "their number is not a valid mobile number.",
        _ => "their carrier could not deliver it. Please try again later.",
    };

    /// <summary>
    /// Crisis / domestic-violence safety resources sent when a Crisis-tier message is detected.
    /// The recipient gets NOTHING; only the sender sees this.
    /// </summary>
    public const string CrisisResources =
        "If you are in danger, call 911. National DV Hotline: call 1-800-799-7233 or text START to 88788. Suicide & Crisis Lifeline: call or text 988.";

    /// <summary>Options for a blocked (Abusive) message: it can never be sent as written.</summary>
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

    /// <summary>
    /// Reply to HELP / INFO. Carriers require the program name, a help contact and the STOP
    /// instruction (A2P 10DLC); the wording matches the SMS program terms at /terms.
    /// </summary>
    public const string HelpMenu =
        "Court Moderator by HashRate LLC: messages sent to this number are moderated and relayed to the other parent. " +
        "Help: portal.heathrobotics.io. Msg & data rates may apply. Reply STOP to opt out. " +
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
    /// Sent to the sender when a message is blocked (Abusive tier).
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
