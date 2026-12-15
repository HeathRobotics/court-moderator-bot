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
                    "enum": ["Clean","Heated","Abusive","OffTopic","Crisis"]
                },
                "relevant": { "type": "boolean" },
                "rationale": { "type": "string" },
                "suggested_rewrite": {
                    "type": "string",
                    "description": "Neutral, in-scope rewrite the sender may send instead. Provide for Heated, Abusive and OffTopic; omit for Clean and never for Crisis."
                }
            },
            "required": ["tier","relevant","rationale"],
            "additionalProperties": false
        }
        """;

    private static readonly Tool RecordRulingTool = BuildTool();
    private static readonly ToolChoice ForceRecordRuling = new(new ToolChoiceTool { Name = "record_ruling" });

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

    private static Tool BuildTool()
    {
        using var schemaDoc = JsonDocument.Parse(RulingSchemaJson);
        var schemaDict = schemaDoc.RootElement
            .EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone());

        return new Tool
        {
            Name = "record_ruling",
            Description = "Record the moderation ruling for the message being evaluated.",
            InputSchema = InputSchema.FromRawUnchecked(schemaDict),
            Strict = true
        };
    }

    public async Task<string> InvokeRulingAsync(string systemPrompt, string userText, CancellationToken ct)
    {

        Exception? lastException = null;

        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            try
            {
                var response = await _client.Messages.Create(
                    new MessageCreateParams
                    {
                        Model = Model.ClaudeOpus4_8,
                        MaxTokens = 1024,
                        System = systemPrompt,
                        Messages = [new UserMessageParam(userText)],
                        Tools = [RecordRulingTool],
                        ToolChoice = ForceRecordRuling
                    },
                    ct);

                // Guard against refusal stop reason
                if (response.StopReason == StopReason.Refusal)
                    throw new InvalidOperationException("Anthropic refused to process the message.");

                // Find the record_ruling tool-use block
                foreach (var block in response.Content)
                {
                    if (block.TryPickToolUse(out var toolUse) && toolUse.Name == "record_ruling")
                    {
                        // toolUse.Input is IReadOnlyDictionary<string, JsonElement>
                        return JsonSerializer.Serialize(toolUse.Input);
                    }
                }

                throw new InvalidOperationException(
                    $"Anthropic response contained no 'record_ruling' tool-use block. StopReason={response.StopReason}");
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
