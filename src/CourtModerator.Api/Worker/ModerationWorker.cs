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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in _queue.DequeueAllAsync(stoppingToken))
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var applier = scope.ServiceProvider.GetRequiredService<DecisionApplier>();
                await applier.ApplyAsync(job.MessageId, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(
                    ex,
                    "Unhandled error processing relay job for message {MessageId}. Job skipped.",
                    job.MessageId);
            }
        }
    }
}
