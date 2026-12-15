using CourtModerator.Api.Moderation;

namespace CourtModerator.Api.Tests.Fakes;

/// <summary>
/// Test double for IAnthropicInvoker. Can be configured to return canned JSON or to throw.
/// </summary>
public sealed class FakeAnthropicInvoker : IAnthropicInvoker
{
    private readonly string? _cannedJson;
    private readonly Exception? _exception;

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

    public Task<string> InvokeRulingAsync(string systemPrompt, string userText, CancellationToken ct)
    {
        LastSystemPrompt = systemPrompt;
        LastUserText = userText;

        if (_exception is not null)
            throw _exception;

        return Task.FromResult(_cannedJson!);
    }
}
