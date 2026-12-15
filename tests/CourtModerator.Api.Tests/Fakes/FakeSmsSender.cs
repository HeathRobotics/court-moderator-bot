using CourtModerator.Api.Sms;

namespace CourtModerator.Api.Tests.Fakes;

/// <summary>
/// Test double for <see cref="ISmsSender"/>.
/// Records all send calls as (from, to, body) tuples for later assertion.
/// </summary>
public sealed class FakeSmsSender : ISmsSender
{
    private readonly List<(string From, string To, string Body)> _sent = [];

    public IReadOnlyList<(string From, string To, string Body)> Sent => _sent;

    public Task SendAsync(string fromE164, string toE164, string body, CancellationToken ct)
    {
        _sent.Add((fromE164, toE164, body));
        return Task.CompletedTask;
    }
}
