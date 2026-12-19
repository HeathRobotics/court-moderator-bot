using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Inbound;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Worker;

/// <summary>
/// Long-running background service that drains the <see cref="IRelayQueue"/> and
/// dispatches each job to a scoped <see cref="DecisionApplier"/>.
///
/// Each job runs in its own DI scope so EF Core's scoped <see cref="Data.AppDbContext"/>
/// is isolated per message. A poison job (any unhandled exception from the applier) is
/// logged and skipped so the worker never dies from a single bad message.
/// </summary>
public sealed class ModerationWorker : BackgroundService
{
    private readonly IRelayQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ModerationWorker> _logger;

    public ModerationWorker(
        IRelayQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<ModerationWorker> logger)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// Re-enqueues every message still in <see cref="DeliveryState.Received"/>: jobs held only in
    /// the in-memory queue are lost on restart, and Twilio retries are deduplicated, so without
    /// this sweep such messages would never be moderated.
    /// </summary>
    public async Task RequeueReceivedAsync(CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ids = await db.Messages
            .Where(m => m.DeliveryState == DeliveryState.Received)
            .Select(m => m.Id)
            .ToListAsync(ct);

        foreach (var id in ids)
            await _queue.EnqueueAsync(new RelayJob(id), ct);

        if (ids.Count > 0)
            _logger.LogInformation("Re-enqueued {Count} Received message(s) on startup", ids.Count);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RequeueReceivedAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // Never let the sweep kill the worker; new jobs must still drain.
            _logger.LogError(ex, "Startup sweep of Received messages failed");
        }

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<DecisionApplier>().RelayUnsentAnswersAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Startup sweep of unconfirmed auto-answers failed");
        }

        await foreach (var job in _queue.DequeueAllAsync(stoppingToken))
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var applier = scope.ServiceProvider.GetRequiredService<DecisionApplier>();
                await applier.ApplyAsync(job, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(
                    ex,
                    "Unhandled error processing relay job for message {MessageId}. Job skipped.",
                    job.MessageId);
            }
        }
    }
}
