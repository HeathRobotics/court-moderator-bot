using System.Net.Http;
using Anthropic;
using Anthropic.Models.Messages;
using Microsoft.Extensions.Configuration;

namespace CourtModerator.Api.Moderation;

/// <summary>
/// Production implementation of <see cref="IAnthropicInvoker"/>.
/// Calls the Anthropic Messages API, forces a single <c>record_ruling</c> tool call,
/// and returns the raw tool-input JSON string.
/// Performs up to 2 retries on transient failures before throwing.
/// </summary>
public sealed class AnthropicInvoker : IAnthropicInvoker
{
    private const int MaxRetries = 2;

    // JSON schema for the record_ruling tool input. The tool is strict, and strict tool use
    // requires "additionalProperties": false on every object. suggested_rewrite stays optional
    // (absent from "required"), which strict mode permits.
    internal const string RulingSchemaJson = """
        {
            "type": "object",
            "properties": {
                "tier": {
                    "type": "string",
                    "enum": ["Clean","Heated","Abusive","Crisis"]
                },
                "relevant": { "type": "boolean" },
                "rationale": { "type": "string" },
                "suggested_rewrite": {
                    "type": "string",
                    "description": "Neutral, polite rewrite the sender may send instead. Provide for Heated and Abusive; omit for Clean and never for Crisis."
                },
                "question": {
                    "type": "object",
                    "description": "Present only when the entire message is a single factual question to the other parent about one topic. Omit for mixed messages, proposals, requests and anything not Clean.",
                    "properties": {
                        "topic": {
                            "type": "string",
                            "enum": ["child_support","alimony","work_schedule","custody_schedule"]
                        },
                        "about": {
                            "type": "string",
                            "enum": ["other_parent","self"],
                            "description": "Whose fact is asked about: the other parent's, or the asker's own."
                        },
                        "from": { "type": "string", "description": "First date asked about, YYYY-MM-DD, in the case time zone. Omit if no date." },
                        "to": { "type": "string", "description": "Last date asked about, YYYY-MM-DD. Omit for a single date or no date." }
                    },
                    "required": ["topic","about"],
                    "additionalProperties": false
                }
            },
            "required": ["tier","relevant","rationale"],
            "additionalProperties": false
        }
        """;

    private const string RulingModel = "claude-opus-4-8";
    private const string RulingToolName = "record_ruling";
    private const string RulingToolDescription = "Record the moderation ruling for the message being evaluated.";

    // Reuse the client across calls; AnthropicClient is thread-safe.
    private readonly AnthropicClient _client;

    /// <summary>
    /// Builds the client from configuration (Anthropic:ApiKey, e.g. bound from Key Vault).
    /// When the key is absent (Development only; startup validation rejects it elsewhere) the
    /// SDK's default credential resolution (ANTHROPIC_API_KEY, ...) is used.
    /// </summary>
    public AnthropicInvoker(IConfiguration configuration)
    {
        var apiKey = configuration["Anthropic:ApiKey"];
        _client = string.IsNullOrWhiteSpace(apiKey) ? new AnthropicClient() : new AnthropicClient { ApiKey = apiKey };
    }

    internal AnthropicClient Client => _client;

    private static Tool BuildTool(string name, string description, string schemaJson)
    {
        using var schemaDoc = JsonDocument.Parse(schemaJson);
        var schemaDict = schemaDoc.RootElement
            .EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone());

        return new Tool
        {
            Name = name,
            Description = description,
            InputSchema = InputSchema.FromRawUnchecked(schemaDict),
            Strict = true
        };
    }

    public Task<string> InvokeRulingAsync(string systemPrompt, string userText, CancellationToken ct) =>
        InvokeToolAsync(RulingModel, RulingToolName, RulingToolDescription, RulingSchemaJson, systemPrompt, userText, ct);

    public async Task<string> InvokeToolAsync(string model, string toolName, string toolDescription, string schemaJson,
        string systemPrompt, string userText, CancellationToken ct, int maxTokens = 1024)
    {
        var tool = BuildTool(toolName, toolDescription, schemaJson);
        var toolChoice = new ToolChoice(new ToolChoiceTool { Name = toolName });

        Exception? lastException = null;

        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            try
            {
                var response = await _client.Messages.Create(
                    new MessageCreateParams
                    {
                        Model = model,
                        MaxTokens = maxTokens,
                        System = systemPrompt,
                        Messages = [new UserMessageParam(userText)],
                        Tools = [tool],
                        ToolChoice = toolChoice
                    },
                    ct);

                // Guard against refusal stop reason
                if (response.StopReason == StopReason.Refusal)
                    throw new InvalidOperationException("Anthropic refused to process the message.");

                // A response cut off at the token limit may carry a partial tool input; never return it.
                if (response.StopReason == StopReason.MaxTokens)
                    throw new InvalidOperationException($"Anthropic response for '{toolName}' hit the {maxTokens}-token limit.");

                foreach (var block in response.Content)
                {
                    if (block.TryPickToolUse(out var toolUse) && toolUse.Name == toolName)
                    {
                        // toolUse.Input is IReadOnlyDictionary<string, JsonElement>
                        return JsonSerializer.Serialize(toolUse.Input);
                    }
                }

                throw new InvalidOperationException(
                    $"Anthropic response contained no '{toolName}' tool-use block. StopReason={response.StopReason}");
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < MaxRetries)
            {
                lastException = ex;
                // Simple exponential back-off: 500 ms, 1000 ms
                await Task.Delay(TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt)), ct);
            }
        }

        throw new InvalidOperationException("Anthropic API failed after retries.", lastException);
    }

    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or TimeoutException;
}
