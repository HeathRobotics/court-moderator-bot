namespace CourtModerator.Api.Moderation;

/// <summary>
/// Production <see cref="IModerator"/> that delegates to Claude via
/// <see cref="IAnthropicInvoker"/> and maps the tool-input JSON using
/// <see cref="RulingMapper"/>.
/// </summary>
public sealed class ClaudeModerator : IModerator
{
    private readonly IAnthropicInvoker _invoker;

    public ClaudeModerator(IAnthropicInvoker invoker)
    {
        _invoker = invoker;
    }

    public async Task<ModerationResult> ModerateAsync(ModerationRequest request, CancellationToken ct)
    {
        // Build the user text with optional recent-context preamble
        var userText = BuildUserText(request);

        // Call the Anthropic API; any exception propagates to the caller (worker turns it into Held)
        var toolInputJson = await _invoker.InvokeRulingAsync(ModerationPrompt.System, userText, ct);

        return RulingMapper.Map(toolInputJson);
    }

    private static string BuildUserText(ModerationRequest request)
    {
        if (request.RecentContext.Count == 0)
            return request.Text;

        var context = string.Join("\n", request.RecentContext.Select((m, i) => $"[{i + 1}] {m}"));
        return $"Recent context:\n{context}\n\nMessage to moderate:\n{request.Text}";
    }
}
