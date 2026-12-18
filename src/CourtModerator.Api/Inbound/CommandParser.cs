namespace CourtModerator.Api.Inbound;

public enum InboundKind
{
    Command,
    RephraseReply,
    NewMessage,
}

public static class CommandParser
{
    /// <summary>
    /// Reserved keywords (case-insensitive, whole trimmed body): Twilio's opt-out/opt-in
    /// keywords plus HELP and INFO. They are commands and are never moderated or relayed.
    /// </summary>
    public static readonly IReadOnlySet<string> Keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "STOP", "STOPALL", "UNSUBSCRIBE", "CANCEL", "END", "QUIT", "START", "UNSTOP", "INFO", "HELP",
    };

    /// <summary>Twilio's opt-out keywords (case-insensitive, whole trimmed body).</summary>
    public static readonly IReadOnlySet<string> OptOutKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "STOP", "STOPALL", "UNSUBSCRIBE", "CANCEL", "END", "QUIT",
    };

    /// <summary>True when the text is an opt-out keyword: nothing may be texted back.</summary>
    public static bool IsOptOut(string body) => OptOutKeywords.Contains(body.Trim());

    /// <summary>True for keywords answered with the help menu (HELP, INFO).</summary>
    public static bool IsHelp(string body)
    {
        var text = body.Trim();
        return text.Equals("HELP", StringComparison.OrdinalIgnoreCase)
            || text.Equals("INFO", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Exact replies accepted while a rephrase offer is pending.</summary>
    private static readonly HashSet<string> RephraseOptions = ["1", "2", "3"];

    /// <summary>
    /// Reserved <see cref="Keywords"/> are commands and are never relayed.
    /// While the sender has a pending rephrase offer, only an exact (trimmed) "1", "2" or "3"
    /// is a rephrase reply; any other text is a new message and is moderated normally, so a
    /// pending offer can never swallow a real message.
    /// </summary>
    public static InboundKind Classify(string body, bool hasPendingForSender)
    {
        var text = body.Trim();
        if (Keywords.Contains(text))
        {
            return InboundKind.Command;
        }

        return hasPendingForSender && RephraseOptions.Contains(text)
            ? InboundKind.RephraseReply
            : InboundKind.NewMessage;
    }
}
