using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Facts;

/// <summary>
/// Extracts case facts from delivered messages, oldest first within each case, retrying failures.
/// The same loop is the backfill on first start: every pre-existing Delivered message is pending.
/// Never creates or relays messages. Assumes a single replica (infra/main.bicep maxReplicas: 1).
/// </summary>
public sealed class FactWorker : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    public const int MaxAttempts = 3;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<FactWorker> _logger;

    public FactWorker(IServiceScopeFactory scopeFactory, TimeProvider time, ILogger<FactWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Fact extraction pass failed");
            }

            try
            {
                await Task.Delay(PollInterval, _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>One pass over every case with pending messages. Returns how many messages were extracted.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        List<Guid> caseIds;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            caseIds = await db.Messages.AsNoTracking()
                .Where(m => m.DeliveryState == DeliveryState.Delivered && m.FactsExtractedAt == null
                            && m.FactsAttempts < MaxAttempts)
                .Select(m => m.CaseId).Distinct().ToListAsync(ct);
        }

        var processed = 0;
        foreach (var caseId in caseIds)
        {
            try
            {
                processed += await ProcessCaseAsync(caseId, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Fact extraction failed for case {CaseId}", caseId);
            }
        }
        return processed;
    }

    private async Task<int> ProcessCaseAsync(Guid caseId, CancellationToken ct)
    {
        List<Guid> ids;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // SQLite cannot order DateTimeOffset, so ordering runs in memory.
            ids = (await db.Messages.AsNoTracking()
                    .Where(m => m.CaseId == caseId && m.DeliveryState == DeliveryState.Delivered
                                && m.FactsExtractedAt == null && m.FactsAttempts < MaxAttempts)
                    .Select(m => new { m.Id, m.CreatedAt })
                    .ToListAsync(ct))
                .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
                .Select(m => m.Id).ToList();
        }

        var processed = 0;
        foreach (var id in ids)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var extractor = scope.ServiceProvider.GetRequiredService<FactExtractor>();
                await extractor.ExtractAsync(id, ct);
                processed++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Fact extraction failed for message {MessageId}", id);
                await RecordFailureAsync(id, ct);
                break; // keep order: later messages wait until this one is retried or given up
            }
        }
        return processed;
    }

    private async Task RecordFailureAsync(Guid messageId, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var message = await db.Messages.SingleOrDefaultAsync(m => m.Id == messageId, ct);
            if (message is null || message.FactsExtractedAt is not null) return;

            message.FactsAttempts++;
            if (message.FactsAttempts >= MaxAttempts)
            {
                message.FactsExtractedAt = _time.GetUtcNow();
                _logger.LogError("Fact extraction gave up on message {MessageId} after {Attempts} attempts",
                    messageId, message.FactsAttempts);
            }
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Could not record fact extraction failure for message {MessageId}", messageId);
        }
    }
}
