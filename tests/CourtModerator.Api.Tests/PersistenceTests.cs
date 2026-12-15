using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;

    public PersistenceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        _db = new AppDbContext(options);
        _db.Database.EnsureCreated();
    }

    [Fact]
    public async Task CanRoundTripCaseWithTwoPartiesAndNumber()
    {
        var caseId = Guid.NewGuid();
        var party1Id = Guid.NewGuid();
        var party2Id = Guid.NewGuid();
        var caseNumberId = Guid.NewGuid();

        var @case = new Case
        {
            Id = caseId,
            CreatedAt = new DateTimeOffset(2024, 1, 15, 10, 0, 0, TimeSpan.Zero),
            Status = CaseStatus.Active,
            Parties = new List<Party>
            {
                new Party
                {
                    Id = party1Id,
                    CaseId = caseId,
                    DisplayName = "Alice",
                    PhoneE164 = "+15551234567",
                    Role = PartyRole.Inviter
                },
                new Party
                {
                    Id = party2Id,
                    CaseId = caseId,
                    DisplayName = "Bob",
                    PhoneE164 = "+15557654321",
                    Role = PartyRole.Invitee
                }
            },
            Number = new CaseNumber
            {
                Id = caseNumberId,
                CaseId = caseId,
                TwilioNumberE164 = "+15559990000",
                MessagingServiceSid = "MG1234567890abcdef"
            }
        };

        _db.Cases.Add(@case);
        await _db.SaveChangesAsync();

        _db.ChangeTracker.Clear();

        var loaded = await _db.Cases
            .Include(c => c.Parties)
            .Include(c => c.Number)
            .SingleAsync(c => c.Id == caseId);

        Assert.Equal(caseId, loaded.Id);
        Assert.Equal(new DateTimeOffset(2024, 1, 15, 10, 0, 0, TimeSpan.Zero), loaded.CreatedAt);
        Assert.Equal(CaseStatus.Active, loaded.Status);
        Assert.Equal(2, loaded.Parties.Count);

        var inviter = loaded.Parties.Single(p => p.Role == PartyRole.Inviter);
        Assert.Equal(party1Id, inviter.Id);
        Assert.Equal("Alice", inviter.DisplayName);
        Assert.Equal("+15551234567", inviter.PhoneE164);

        var invitee = loaded.Parties.Single(p => p.Role == PartyRole.Invitee);
        Assert.Equal(party2Id, invitee.Id);
        Assert.Equal("Bob", invitee.DisplayName);
        Assert.Equal("+15557654321", invitee.PhoneE164);

        Assert.NotNull(loaded.Number);
        Assert.Equal(caseNumberId, loaded.Number!.Id);
        Assert.Equal("+15559990000", loaded.Number.TwilioNumberE164);
        Assert.Equal("MG1234567890abcdef", loaded.Number.MessagingServiceSid);
    }

    [Fact]
    public async Task DuplicateProviderSidRejected()
    {
        var caseId = Guid.NewGuid();
        var party1Id = Guid.NewGuid();
        var party2Id = Guid.NewGuid();

        // Seed a minimal case so foreign keys are satisfied
        _db.Cases.Add(new Case
        {
            Id = caseId,
            CreatedAt = DateTimeOffset.UtcNow,
            Status = CaseStatus.Active,
            Parties = new List<Party>
            {
                new Party { Id = party1Id, CaseId = caseId, DisplayName = "P1", PhoneE164 = "+15550000001", Role = PartyRole.Inviter },
                new Party { Id = party2Id, CaseId = caseId, DisplayName = "P2", PhoneE164 = "+15550000002", Role = PartyRole.Invitee }
            },
            Number = new CaseNumber
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                TwilioNumberE164 = "+15550000099",
                MessagingServiceSid = "MGtest"
            }
        });
        await _db.SaveChangesAsync();

        var sid = "SMdeadbeef1234";

        _db.Messages.AddRange(
            new Message
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                FromPartyId = party1Id,
                ProviderMessageSid = sid,
                OriginalText = "Hello",
                Authorship = Authorship.User,
                DeliveryState = DeliveryState.Delivered,
                CreatedAt = DateTimeOffset.UtcNow
            },
            new Message
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                FromPartyId = party2Id,
                ProviderMessageSid = sid,
                OriginalText = "Hi",
                Authorship = Authorship.User,
                DeliveryState = DeliveryState.Delivered,
                CreatedAt = DateTimeOffset.UtcNow
            }
        );

        await Assert.ThrowsAnyAsync<Exception>(() => _db.SaveChangesAsync());
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Close();
        _connection.Dispose();
    }
}
