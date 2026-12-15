using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace CourtModerator.Api.Inbound;

/// <summary>
/// Unbounded in-memory relay queue backed by <see cref="Channel{T}"/>.
/// Registered as a singleton.
/// </summary>
public sealed class ChannelRelayQueue : IRelayQueue
{
    private readonly Channel<RelayJob> _channel =
        Channel.CreateUnbounded<RelayJob>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
        });

    /// <inheritdoc />
    public ValueTask EnqueueAsync(RelayJob job, CancellationToken ct) =>
        _channel.Writer.WriteAsync(job, ct);

    /// <inheritdoc />
    public async IAsyncEnumerable<RelayJob> DequeueAllAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var job in _channel.Reader.ReadAllAsync(ct))
        {
            yield return job;
        }
    }
}
