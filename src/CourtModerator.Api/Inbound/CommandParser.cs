namespace CourtModerator.Api.Inbound;

public enum InboundKind
{
    Command,
    RephraseReply,
    NewMessage,
}

public static class CommandParser
{
    /// <summary>Exact replies accepted while a rephrase offer is pending.</summary>
    private static readonly HashSet<string> RephraseOptions = ["1", "2", "3"];

    /// <summary>
    /// Reserved keywords (HELP, STOP; case-insensitive) are commands and are never relayed.
    /// While the sender has a pending rephrase offer, only an exact (trimmed) "1", "2" or "3"
    /// is a rephrase reply; any other text is a new message and is moderated normally, so a
    /// pending offer can never swallow a real message.
    /// </summary>
    public static InboundKind Classify(string body, bool hasPendingForSender)
    {
        var text = body.Trim();
        if (text.Equals("HELP", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("STOP", StringComparison.OrdinalIgnoreCase))
        {
            return InboundKind.Command;
        }

        return hasPendingForSender && RephraseOptions.Contains(text)
            ? InboundKind.RephraseReply
            : InboundKind.NewMessage;
    }
}
