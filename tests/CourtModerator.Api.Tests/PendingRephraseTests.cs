using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Inbound;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Tests;

/// <summary>
/// PendingRephrase.FindAsync decides which message a "1"/"2"/"3" reply acts on. Its exclusions
/// are the only guard against e.g. "2" delivering a rewrite of a Crisis message.
/// </summary>
public sealed class PendingRephraseTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly AppDbContext _db;
    private readonly Guid _caseId = Guid.NewGuid();
    private readonly Guid _sender = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();

    public PendingRephraseTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _db.Cases.Add(new Case
        {
            Id = _caseId,
            CreatedAt = DateTimeOffset.UtcNow,
            ShortId = "1005",
            Parties =
            [
                new Party { Id = _sender, CaseId = _caseId, PhoneE164 = "+1", Role = PartyRole.Inviter },
                new Party { Id = _other, CaseId = _caseId, PhoneE164 = "+2", Role = PartyRole.Invitee },
            ],
        });
        _db.SaveChanges();
    }

    private async Task<Guid> AddAsync(MessageTier? tier, DeliveryState state, string? rewrite,
        int minutesAgo = 1, bool resolved = false, Guid? from = null)
    {
        var id = Guid.NewGuid();
        var author = from ?? _sender;
        _db.Messages.Add(new Message
        {
            Id = id,
            CaseId = _caseId,
            FromPartyId = author,
            ToPartyId = author == _sender ? _other : _sender,
            OriginalText = "text",
            Tier = tier,
            DeliveryState = state,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
            RephraseResolvedAt = resolved ? DateTimeOffset.UtcNow : null,
        });
        if (tier is not null)
        {
            _db.ModerationDecisions.Add(new ModerationDecision
            {
                Id = Guid.NewGuid(), MessageId = id, Tier = tier.Value, Relevant = true, Rationale = "r",
                SuggestedRewrite = rewrite, ModelId = "m", RawJson = "{}", CreatedAt = DateTimeOffset.UtcNow,
            });
        }
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return id;
    }

    private Task<Message?> FindAsync() => PendingRephrase.FindAsync(_db, _caseId, _sender, CancellationToken.None);

    [Fact]
    public async Task HeatedWithRewriteIsPending()
    {
        var id = await AddAsync(MessageTier.Heated, DeliveryState.PendingRephrase, "calmer");
        Assert.Equal(id, (await FindAsync())?.Id);
    }

    [Fact]
    public async Task HeatedWithoutRewriteIsStillPending()
    {
        // Options 1 (write your own) and 3 (send as written) need no rewrite.
        var id = await AddAsync(MessageTier.Heated, DeliveryState.PendingRephrase, null);
        Assert.Equal(id, (await FindAsync())?.Id);
    }

    [Fact]
    public async Task BlockedWithRewriteIsPending()
    {
        var id = await AddAsync(MessageTier.Abusive, DeliveryState.Blocked, "neutral");
        Assert.Equal(id, (await FindAsync())?.Id);
    }

    [Fact]
    public async Task CrisisIsNeverPending()
    {
        // Even if a Crisis decision somehow carried a rewrite, "2" must never deliver it.
        await AddAsync(MessageTier.Crisis, DeliveryState.Blocked, "softened threat");
        Assert.Null(await FindAsync());
    }

    [Fact]
    public async Task ResolvedOfferIsNotPending()
    {
        await AddAsync(MessageTier.Heated, DeliveryState.PendingRephrase, "calmer", resolved: true);
        Assert.Null(await FindAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task BlockedWithoutRewriteIsNotPending(string? rewrite)
    {
        await AddAsync(MessageTier.OffTopic, DeliveryState.Blocked, rewrite);
        Assert.Null(await FindAsync());
    }

    [Fact]
    public async Task OnlyTheMostRecentMessageCounts()
    {
        await AddAsync(MessageTier.Heated, DeliveryState.PendingRephrase, "calmer", minutesAgo: 10);
        await AddAsync(MessageTier.Clean, DeliveryState.Delivered, null, minutesAgo: 1);
        Assert.Null(await FindAsync());
    }

    [Theory]
    [InlineData(DeliveryState.Received)]
    [InlineData(DeliveryState.Delivered)]
    [InlineData(DeliveryState.Held)]
    public async Task OtherStatesAreNotPending(DeliveryState state)
    {
        await AddAsync(MessageTier.Heated, state, "calmer");
        Assert.Null(await FindAsync());
    }

    [Fact]
    public async Task OtherPartysPendingMessageIsIgnored()
    {
        await AddAsync(MessageTier.Heated, DeliveryState.PendingRephrase, "calmer", from: _other);
        Assert.Null(await FindAsync());
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}
