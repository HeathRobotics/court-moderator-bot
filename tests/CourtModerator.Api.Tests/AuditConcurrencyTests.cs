using System.IO;
using CourtModerator.Api.Data;
using CourtModerator.Api.Floor;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Tests;

/// <summary>
/// Concurrency tests for the audit floor. Uses a temporary SQLite FILE database (not the
/// in-memory single-connection pattern) so each context owns its own connection, like
/// separate request/worker scopes against one real database.
/// </summary>
public sealed class AuditConcurrencyTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"audit-{Guid.NewGuid():N}.db");

    public AuditConcurrencyTests()
    {
        using var db = CreateContext();
        db.Database.EnsureCreated();
    }

    private AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_path}").Options);

    [Fact]
    public async Task ConcurrentAppendsFromSeparateScopesAllSucceed()
    {
        var caseId = Guid.NewGuid();
        var appendLock = new AuditAppendLock();

        var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            await using var db = CreateContext();
            var log = new HashChainAuditLog(db, appendLock);
            await log.AppendAsync(caseId, "test.concurrent", new { i }, CancellationToken.None);
        }));
        await Task.WhenAll(tasks);

        await using var verifyDb = CreateContext();
        Assert.Equal(20, await verifyDb.AuditEntries.CountAsync());
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i),
            (await verifyDb.AuditEntries.Select(e => e.Seq).ToListAsync()).OrderBy(s => s));
        Assert.True(await new HashChainAuditLog(verifyDb, appendLock).VerifyAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SeqConflictFromAnotherWriterIsRetried()
    {
        // Simulates a second instance (its own lock) winning the race for the next Seq
        // between our read of max(Seq) and our insert.
        var caseId = Guid.NewGuid();
        var interceptor = new OneShotCompetingAppend(CreateContext, caseId);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_path}")
            .AddInterceptors(interceptor)
            .Options);

        var entry = await new HashChainAuditLog(db, new AuditAppendLock())
            .AppendAsync(caseId, "test.ours", new { mine = true }, CancellationToken.None);

        Assert.True(interceptor.Fired);
        Assert.Equal(2L, entry.Seq);

        await using var verifyDb = CreateContext();
        var types = await verifyDb.AuditEntries.OrderBy(e => e.Seq).Select(e => e.EventType).ToListAsync();
        Assert.Equal(new[] { "test.competitor", "test.ours" }, types);
        Assert.True(await new HashChainAuditLog(verifyDb, new AuditAppendLock()).VerifyAsync(CancellationToken.None));
    }

    private sealed class OneShotCompetingAppend(Func<AppDbContext> factory, Guid caseId)
        : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Fired)
            {
                Fired = true;
                await using var other = factory();
                await new HashChainAuditLog(other, new AuditAppendLock())
                    .AppendAsync(caseId, "test.competitor", new { theirs = true }, cancellationToken);
            }
            return result;
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(f)) File.Delete(f);
    }
}
