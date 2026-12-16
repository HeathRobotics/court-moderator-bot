using CourtModerator.Api.Sms;

namespace CourtModerator.Api.Tests.Fakes;

/// <summary>
/// Test double for <see cref="ISmsSender"/>.
/// Records every send (notices and relays) as (from, to, body) tuples, records relays
/// separately, and returns a provider SID ("SMfake1", "SMfake2", ...) for each send.
/// </summary>
public sealed class FakeSmsSender : ISmsSender
{
    private readonly List<(string From, string To, string Body)> _sent = [];
    private readonly List<string> _relayedTo = [];

    public IReadOnlyList<(string From, string To, string Body)> Sent => _sent;

    /// <summary>Recipients of RelayAsync calls (delivery-tracked sends) only.</summary>
    public IReadOnlyList<string> RelayedTo => _relayedTo;

    /// <summary>The provider SID returned by the most recent relay.</summary>
    public string? LastRelaySid { get; private set; }

    /// <summary>When set, sends throw this exception instead of recording the send.</summary>
    public Exception? ThrowOnSend { get; set; }

    /// <summary>When set, only RelayAsync throws this exception; notices still go out.</summary>
    public Exception? ThrowOnRelay { get; set; }

    public Task<string?> SendAsync(string fromE164, string toE164, string body, CancellationToken ct)
    {
        if (ThrowOnSend is not null) throw ThrowOnSend;
        _sent.Add((fromE164, toE164, body));
        return Task.FromResult<string?>($"SMfake{_sent.Count}");
    }

    public async Task<string?> RelayAsync(string fromE164, string toE164, string body, CancellationToken ct)
    {
        if (ThrowOnRelay is not null) throw ThrowOnRelay;
        var sid = await SendAsync(fromE164, toE164, body, ct);
        _relayedTo.Add(toE164);
        LastRelaySid = sid;
        return sid;
    }
}
