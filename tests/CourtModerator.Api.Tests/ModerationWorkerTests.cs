using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CourtModerator.Api.Tests;

public sealed class ModerationWorkerTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ServiceProvider _services;
    private readonly CapturingRelayQueue _queue = new();

    public ModerationWorkerTests()
    {
        _connection.Open();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task StartupRequeuesEveryReceivedMessage()
    {
        var caseId = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var received1 = Guid.NewGuid();
        var received2 = Guid.NewGuid();

        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Cases.Add(new Case
            {
                Id = caseId,
                CreatedAt = DateTimeOffset.UtcNow,
                ShortId = "1003",
                Parties =
                [
                    new Party { Id = a, CaseId = caseId, PhoneE164 = "+1", Role = PartyRole.Inviter },
                    new Party { Id = b, CaseId = caseId, PhoneE164 = "+2", Role = PartyRole.Invitee },
                ],
            });
            foreach (var (id, state) in new[]
            {
                (received1, DeliveryState.Received),
                (Guid.NewGuid(), DeliveryState.Delivered),
                (received2, DeliveryState.Received),
                (Guid.NewGuid(), DeliveryState.Held),
                (Guid.NewGuid(), DeliveryState.PendingRephrase),
                (Guid.NewGuid(), DeliveryState.Blocked),
            })
            {
                db.Messages.Add(new Message
                {
                    Id = id, CaseId = caseId, FromPartyId = a, ToPartyId = b,
                    OriginalText = "x", DeliveryState = state, CreatedAt = DateTimeOffset.UtcNow,
                });
            }
            await db.SaveChangesAsync();
        }

        var worker = new ModerationWorker(_queue, _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ModerationWorker>.Instance);
        await worker.RequeueReceivedAsync(CancellationToken.None);

        Assert.Equal(new[] { received1, received2 }.OrderBy(g => g),
            _queue.Jobs.Select(j => j.MessageId).OrderBy(g => g));
        Assert.All(_queue.Jobs, j => Assert.Null(j.RephraseReply));
    }

    public void Dispose()
    {
        _services.Dispose();
        _connection.Dispose();
    }
}
