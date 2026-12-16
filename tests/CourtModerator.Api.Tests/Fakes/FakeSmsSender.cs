using CourtModerator.Api.Sms;

namespace CourtModerator.Api.Tests.Fakes;

/// <summary>
/// Test double for <see cref="ISmsSender"/>.
/// Records all send calls as (from, to, body) tuples for later assertion and returns a
/// provider SID ("SMfake1", "SMfake2", ...) for each send.
/// </summary>
public sealed class FakeSmsSender : ISmsSender
{
    private readonly List<(string From, string To, string Body)> _sent = [];

    public IReadOnlyList<(string From, string To, string Body)> Sent => _sent;

    /// <summary>The provider SID returned by the most recent send.</summary>
    public string? LastSid { get; private set; }

    /// <summary>When set, SendAsync throws this exception instead of recording the send.</summary>
    public Exception? ThrowOnSend { get; set; }

    public Task<string?> SendAsync(string fromE164, string toE164, string body, CancellationToken ct)
    {
        if (ThrowOnSend is not null) throw ThrowOnSend;
        _sent.Add((fromE164, toE164, body));
        LastSid = $"SMfake{_sent.Count}";
        return Task.FromResult<string?>(LastSid);
    }
}
