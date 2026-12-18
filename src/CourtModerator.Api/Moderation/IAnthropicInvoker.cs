namespace CourtModerator.Api.Moderation;

/// <summary>
/// Testability seam: abstracts the Anthropic API call. Returns the raw record_ruling
/// tool-input JSON string on success; throws on failure (after retries).
/// </summary>
public interface IAnthropicInvoker
{
    Task<string> InvokeRulingAsync(string systemPrompt, string userText, CancellationToken ct);

    /// <summary>
    /// Forces a single call to the named strict tool and returns its raw input JSON.
    /// Same retry policy as <see cref="InvokeRulingAsync"/>.
    /// </summary>
    Task<string> InvokeToolAsync(string model, string toolName, string toolDescription, string schemaJson,
        string systemPrompt, string userText, CancellationToken ct);
}
