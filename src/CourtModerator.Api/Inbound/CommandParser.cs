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
    /// Reserved keywords (HELP, STOP; case-insensitive) are commands and are never relayed.
    /// Any other body is a rephrase reply when the sender is awaiting a rephrase action,
    /// otherwise a new message.
    /// </summary>
    public static InboundKind Classify(string body, bool hasPendingForSender)
    {
        var text = body.Trim();
        if (text.Equals("HELP", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("STOP", StringComparison.OrdinalIgnoreCase))
        {
            return InboundKind.Command;
        }

        return hasPendingForSender ? InboundKind.RephraseReply : InboundKind.NewMessage;
    }
}
