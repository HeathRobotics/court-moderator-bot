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
        // Fenced, speaker-labelled user text (see ModerationPrompt.BuildUserText)
        var userText = ModerationPrompt.BuildUserText(request);

        // Call the Anthropic API; any exception propagates to the caller (worker turns it into Held)
        var toolInputJson = await _invoker.InvokeRulingAsync(ModerationPrompt.System, userText, ct);

        return RulingMapper.Map(toolInputJson);
    }
}
