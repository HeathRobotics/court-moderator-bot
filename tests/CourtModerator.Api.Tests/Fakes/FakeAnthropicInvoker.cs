using CourtModerator.Api.Moderation;

namespace CourtModerator.Api.Tests.Fakes;

/// <summary>
/// Test double for IAnthropicInvoker. Can be configured to return canned JSON or to throw.
/// Generic tool calls are served from a per-tool-name queue and recorded in <see cref="Calls"/>.
/// </summary>
public sealed class FakeAnthropicInvoker : IAnthropicInvoker
{
    public sealed record Call(string Model, string ToolName, string SystemPrompt, string UserText, int MaxTokens = 1024);

    private readonly string? _cannedJson;
    private readonly Exception? _exception;
    private readonly Dictionary<string, Queue<string>> _queues = new();

    public FakeAnthropicInvoker(string cannedJson)
    {
        _cannedJson = cannedJson;
    }

    public FakeAnthropicInvoker(Exception exception)
    {
        _exception = exception;
    }

    public string? LastSystemPrompt { get; private set; }
    public string? LastUserText { get; private set; }
    public List<Call> Calls { get; } = new();

    /// <summary>Queues a canned response for the next call to <paramref name="toolName"/>.</summary>
    public void Enqueue(string toolName, string json)
    {
        if (!_queues.TryGetValue(toolName, out var q))
            _queues[toolName] = q = new Queue<string>();
        q.Enqueue(json);
    }

    public Task<string> InvokeRulingAsync(string systemPrompt, string userText, CancellationToken ct)
    {
        LastSystemPrompt = systemPrompt;
        LastUserText = userText;

        if (_exception is not null)
            throw _exception;

        return Task.FromResult(_cannedJson!);
    }

    public Task<string> InvokeToolAsync(string model, string toolName, string toolDescription, string schemaJson,
        string systemPrompt, string userText, CancellationToken ct, int maxTokens = 1024)
    {
        Calls.Add(new Call(model, toolName, systemPrompt, userText, maxTokens));

        if (_exception is not null)
            throw _exception;

        if (_queues.TryGetValue(toolName, out var q) && q.Count > 0)
            return Task.FromResult(q.Dequeue());

        throw new InvalidOperationException($"No canned response queued for tool '{toolName}'.");
    }
}
