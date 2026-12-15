namespace CourtModerator.Api.Moderation;

/// <summary>
/// Testability seam: abstracts the Anthropic API call. Returns the raw record_ruling
/// tool-input JSON string on success; throws on failure (after retries).
/// </summary>
public interface IAnthropicInvoker
{
    Task<string> InvokeRulingAsync(string systemPrompt, string userText, CancellationToken ct);
}
