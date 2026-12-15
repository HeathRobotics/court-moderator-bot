namespace CourtModerator.Api.Inbound;

/// <summary>
/// Unbounded queue for inbound relay jobs. Implementations must be thread-safe.
/// </summary>
public interface IRelayQueue
{
    /// <summary>Enqueues a relay job for processing.</summary>
    ValueTask EnqueueAsync(RelayJob job, CancellationToken ct);

    /// <summary>Dequeues all available relay jobs as an async stream.</summary>
    IAsyncEnumerable<RelayJob> DequeueAllAsync(CancellationToken ct);
}
