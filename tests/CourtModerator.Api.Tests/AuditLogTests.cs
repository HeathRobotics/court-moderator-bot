using System.Threading;
using CourtModerator.Api.Data;
using CourtModerator.Api.Floor;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Tests;

public sealed class AuditLogTests : IDisposable
{
    private readonly SqliteConnection _connection;

    public AuditLogTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
    }

    private AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        var ctx = new AppDbContext(options);
        ctx.Database.EnsureCreated();
        return ctx;
    }

    [Fact]
    public async Task AppendChainsHashes()
    {
        var caseId = Guid.NewGuid();
        await using var db = CreateContext();
        var log = new HashChainAuditLog(db, new AuditAppendLock());

        var e1 = await log.AppendAsync(caseId, "MsgReceived", new { text = "hello" }, CancellationToken.None);
        var e2 = await log.AppendAsync(caseId, "MsgModerated", new { verdict = "pass" }, CancellationToken.None);
        var e3 = await log.AppendAsync(caseId, "MsgDelivered", new { sid = "SM123" }, CancellationToken.None);

        // Seq is monotonic
        Assert.Equal(1L, e1.Seq);
        Assert.Equal(2L, e2.Seq);
        Assert.Equal(3L, e3.Seq);

        // First entry's PrevHash is GENESIS
        Assert.Equal("GENESIS", e1.PrevHash);

        // Each entry's PrevHash equals prior entry's Hash
        Assert.Equal(e1.Hash, e2.PrevHash);
        Assert.Equal(e2.Hash, e3.PrevHash);
    }

    [Fact]
    public async Task VerifyDetectsTampering()
    {
        var caseId = Guid.NewGuid();

        // Append two entries
        await using (var db = CreateContext())
        {
            var log = new HashChainAuditLog(db, new AuditAppendLock());
            await log.AppendAsync(caseId, "MsgReceived", new { text = "hello" }, CancellationToken.None);
            await log.AppendAsync(caseId, "MsgDelivered", new { sid = "SM123" }, CancellationToken.None);
        }

        // Mutate the first row's PayloadJson directly via a fresh context
        await using (var db = CreateContext())
        {
            var entry = await db.AuditEntries.OrderBy(e => e.Seq).FirstAsync();
            entry.PayloadJson = "{\"text\":\"TAMPERED\"}";
            await db.SaveChangesAsync();
        }

        // VerifyAsync on a third fresh context should detect tampering
        await using (var db = CreateContext())
        {
            var log = new HashChainAuditLog(db, new AuditAppendLock());
            var intact = await log.VerifyAsync(CancellationToken.None);
            Assert.False(intact);
        }
    }

    [Fact]
    public async Task VerifyDetectsCaseIdChange()
    {
        var caseId = Guid.NewGuid();

        await using (var db = CreateContext())
        {
            var log = new HashChainAuditLog(db, new AuditAppendLock());
            await log.AppendAsync(caseId, "message.blocked", new { text = "abuse" }, CancellationToken.None);
            await log.AppendAsync(caseId, "message.delivered", new { sid = "SM123" }, CancellationToken.None);
        }

        // Moving an entry to another case would hide it from this case's export.
        await using (var db = CreateContext())
        {
            var entry = await db.AuditEntries.OrderBy(e => e.Seq).FirstAsync();
            entry.CaseId = Guid.NewGuid();
            await db.SaveChangesAsync();
        }

        await using (var db = CreateContext())
        {
            Assert.False(await new HashChainAuditLog(db, new AuditAppendLock()).VerifyAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task VerifyDetectsFieldBoundaryShift()
    {
        // Without delimiters, moving characters between EventType and PayloadJson
        // keeps the concatenated hash input identical.
        var caseId = Guid.NewGuid();

        await using (var db = CreateContext())
        {
            await new HashChainAuditLog(db, new AuditAppendLock()).AppendAsync(caseId, "message.held", new { a = 1 }, CancellationToken.None);
        }

        await using (var db = CreateContext())
        {
            var entry = await db.AuditEntries.SingleAsync();
            entry.EventType = "message.";
            entry.PayloadJson = "held" + entry.PayloadJson;
            await db.SaveChangesAsync();
        }

        await using (var db = CreateContext())
        {
            Assert.False(await new HashChainAuditLog(db, new AuditAppendLock()).VerifyAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task VerifyPassesWhenIntact()
    {
        var caseId = Guid.NewGuid();

        await using var db = CreateContext();
        var log = new HashChainAuditLog(db, new AuditAppendLock());

        await log.AppendAsync(caseId, "MsgReceived", new { text = "hello" }, CancellationToken.None);
        await log.AppendAsync(caseId, "MsgDelivered", new { sid = "SM123" }, CancellationToken.None);

        var intact = await log.VerifyAsync(CancellationToken.None);
        Assert.True(intact);
    }

    public void Dispose()
    {
        _connection.Close();
        _connection.Dispose();
    }
}
