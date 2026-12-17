using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Inbound;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Tests;

public sealed class InboundRouterTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly InboundRouter _router = new();
    private readonly User _ryan = new() { Id = Guid.NewGuid(), PhoneE164 = "+15550000001", DisplayName = "Ryan", CreatedAt = DateTimeOffset.UtcNow };

    public InboundRouterTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _db.Users.Add(_ryan);
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private Case AddCase(string shortId, string otherName, CaseStatus status = CaseStatus.Active, bool pendingInvitee = false)
    {
        var caseId = Guid.NewGuid();
        var c = new Case
        {
            Id = caseId,
            CreatedAt = DateTimeOffset.UtcNow,
            Status = status,
            ShortId = shortId,
            Parties =
            {
                new Party { Id = Guid.NewGuid(), CaseId = caseId, DisplayName = "Ryan", PhoneE164 = _ryan.PhoneE164, Role = PartyRole.Inviter, UserId = _ryan.Id },
                new Party
                {
                    Id = Guid.NewGuid(), CaseId = caseId, DisplayName = otherName,
                    PhoneE164 = pendingInvitee ? "" : "+1555" + shortId.PadLeft(7, '0'),
                    Role = PartyRole.Invitee,
                },
            },
        };
        _db.Cases.Add(c);
        _db.SaveChanges();
        return c;
    }

    private void AddTwo()
    {
        AddCase("4821", "Alice");
        AddCase("1234", "Stephanie");
    }

    [Fact]
    public async Task SingleActiveCaseRoutesWithoutPrefix()
    {
        var c = AddCase("4821", "Alice");
        var d = await _router.DecideAsync(_db, _ryan, "hello there", default);
        var r = Assert.IsType<RouteDecision.Routed>(d);
        Assert.Equal(c.Id, r.Case.Id);
        Assert.Equal("Ryan", r.From.DisplayName);
        Assert.Equal("Alice", r.To.DisplayName);
        Assert.Equal("hello there", r.Body);
        Assert.Equal("only-case", r.RoutedBy);
    }

    [Fact]
    public async Task SingleCaseStripsMatchingNamePrefix()
    {
        AddCase("4821", "Alice");
        var r = Assert.IsType<RouteDecision.Routed>(await _router.DecideAsync(_db, _ryan, "Alice: hi", default));
        Assert.Equal("hi", r.Body);
        Assert.Equal("name", r.RoutedBy);
    }

    [Fact]
    public async Task MultipleCasesWithoutPrefixAsks()
    {
        AddTwo();
        var a = Assert.IsType<RouteDecision.Ask>(await _router.DecideAsync(_db, _ryan, "hello", default));
        Assert.Equal(new[] { "Alice", "Stephanie" }, a.Options.Select(o => o.OtherName));
    }

    [Fact]
    public async Task MultipleCasesCaseIdRoutes()
    {
        AddTwo();
        var r = Assert.IsType<RouteDecision.Routed>(await _router.DecideAsync(_db, _ryan, "#1234 running late", default));
        Assert.Equal("Stephanie", r.To.DisplayName);
        Assert.Equal("running late", r.Body);
        Assert.Equal("case-id", r.RoutedBy);
    }

    [Fact]
    public async Task MultipleCasesNameRoutes()
    {
        AddTwo();
        var r = Assert.IsType<RouteDecision.Routed>(await _router.DecideAsync(_db, _ryan, "alice: ok", default));
        Assert.Equal("Alice", r.To.DisplayName);
        Assert.Equal("ok", r.Body);
        Assert.Equal("name", r.RoutedBy);
    }

    [Fact]
    public async Task PrefixOnlyIsEmpty()
    {
        AddTwo();
        var e = Assert.IsType<RouteDecision.EmptyAfterPrefix>(await _router.DecideAsync(_db, _ryan, "#1234", default));
        Assert.Equal("Stephanie", e.OtherName);
    }

    [Fact]
    public async Task SingleCasePrefixOnlyIsEmpty()
    {
        AddCase("4821", "Alice");
        var e = Assert.IsType<RouteDecision.EmptyAfterPrefix>(await _router.DecideAsync(_db, _ryan, "Alice:", default));
        Assert.Equal("Alice", e.OtherName);
    }

    [Fact]
    public async Task PendingCaseIsNeverARoutingTarget()
    {
        AddCase("4821", "Dana", CaseStatus.Pending, pendingInvitee: true);
        var p = Assert.IsType<RouteDecision.OnlyPending>(await _router.DecideAsync(_db, _ryan, "hi", default));
        Assert.Equal("Dana", p.OtherName);
        Assert.Null(await _router.FindUserAsync(_db, "", default));
        Assert.Null(await _router.FindUserAsync(_db, "   ", default));
        Assert.Equal(_ryan.Id, (await _router.FindUserAsync(_db, _ryan.PhoneE164, default))!.Id);
    }

    [Fact]
    public async Task ClosedCasesAreIgnored()
    {
        AddCase("4821", "Alice", CaseStatus.Closed);
        Assert.IsType<RouteDecision.NoOpenCase>(await _router.DecideAsync(_db, _ryan, "hi", default));
    }

    [Fact]
    public async Task LoadRouteReturnsPartiesAndRejectsNonMembers()
    {
        var c = AddCase("4821", "Alice");
        var (_, from, to) = await _router.LoadRouteAsync(_db, c.Id, _ryan.Id, default);
        Assert.Equal("Ryan", from.DisplayName);
        Assert.Equal("Alice", to.DisplayName);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _router.LoadRouteAsync(_db, c.Id, Guid.NewGuid(), default));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task RoutingLogIsStampedByTheInjectedClock()
    {
        var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await RoutingLog.AppendAsync(_db, new FixedClock(at), _ryan.Id, "held", new { }, default);
        Assert.Equal(at, (await _db.RoutingLog.SingleAsync()).At);
    }

    [Fact]
    public async Task RoutingLogAppendsAndSaves()
    {
        await RoutingLog.AppendAsync(_db, TimeProvider.System, _ryan.Id, "held", new { caseCount = 2 }, default);
        var e = await _db.RoutingLog.SingleAsync();
        Assert.Equal(_ryan.Id, e.UserId);
        Assert.Equal("held", e.EventType);
        Assert.Contains("caseCount", e.PayloadJson);
    }

    [Fact]
    public async Task FindForUserAcrossCases()
    {
        AddCase("4821", "Alice");
        var c2 = AddCase("1234", "Stephanie");
        var ryan2 = c2.Parties.Single(p => p.UserId == _ryan.Id);
        var msg = new Message
        {
            Id = Guid.NewGuid(), CaseId = c2.Id, FromPartyId = ryan2.Id, ToPartyId = c2.Parties.Single(p => p.Id != ryan2.Id).Id,
            OriginalText = "angry", CreatedAt = DateTimeOffset.UtcNow,
            DeliveryState = DeliveryState.PendingRephrase, Tier = MessageTier.Heated,
        };
        _db.Messages.Add(msg);
        await _db.SaveChangesAsync();

        var found = await PendingRephrase.FindForUserAsync(_db, _ryan.Id, default);
        Assert.Equal(msg.Id, found!.Id);
        Assert.Null(await PendingRephrase.FindForUserAsync(_db, Guid.NewGuid(), default));
    }
}
