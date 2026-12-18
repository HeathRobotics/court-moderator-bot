using System.Text.RegularExpressions;
using CourtModerator.Api.Cases;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Tests.Fakes;
using CourtModerator.Api.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CourtModerator.Api.Tests;

public sealed class CaseMembershipTests : IDisposable
{
    private const string Platform = "+15550001000";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly AppDbContext _db;
    private readonly FakeSmsSender _sms = new();
    private readonly CaseMembership _membership;
    private readonly User _inviter;
    private readonly User _joiner;
    private readonly TimeProvider _clock = TimeProvider.System;

    public CaseMembershipTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Twilio:PlatformNumber"] = Platform })
            .Build();
        _membership = new CaseMembership(_db, new HashChainAuditLog(_db, new AuditAppendLock()), _sms, config, _clock);
        _inviter = new User { Id = Guid.NewGuid(), PhoneE164 = "+15551110001", DisplayName = "Alex", CreatedAt = DateTimeOffset.UtcNow };
        _joiner = new User { Id = Guid.NewGuid(), PhoneE164 = "+15551110002", DisplayName = "Dana", CreatedAt = DateTimeOffset.UtcNow };
        _db.Users.AddRange(_inviter, _joiner);
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private async Task<string> InvitationAsync(TimeSpan? lifetime = null, bool used = false)
    {
        var code = CodeGenerator.Invitation();
        _db.InvitationCodes.Add(new InvitationCode
        {
            Code = code,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow + (lifetime ?? TimeSpan.FromDays(14)),
            UsedAt = used ? DateTimeOffset.UtcNow : null,
        });
        await _db.SaveChangesAsync();
        return code;
    }

    [Fact]
    public void CodeGeneratorFormats()
    {
        for (var i = 0; i < 200; i++)
        {
            Assert.Matches("^INV-[ABCDEFGHJKMNPQRSTUVWXYZ23456789]{6}$", CodeGenerator.Invitation());
            Assert.Matches(@"^\d{6}$", CodeGenerator.Join());
            var id = int.Parse(CodeGenerator.ShortId());
            Assert.InRange(id, 1000, 9999);
        }
    }

    [Fact]
    public async Task CreateMakesPendingCaseWithJoinCode()
    {
        var invitation = await InvitationAsync();

        var created = await _membership.CreateAsync(_inviter, "Dana", invitation, default);

        Assert.Equal(CaseStatus.Pending, created.Case.Status);
        Assert.Matches(@"^[1-9]\d{3}$", created.Case.ShortId);
        Assert.Matches(@"^\d{6}$", created.JoinCode);
        var parties = await _db.Parties.Where(p => p.CaseId == created.Case.Id).ToListAsync();
        Assert.Contains(parties, p => p.Role == PartyRole.Inviter && p.UserId == _inviter.Id && p.PhoneE164 == _inviter.PhoneE164);
        Assert.Contains(parties, p => p.Role == PartyRole.Invitee && p.DisplayName == "Dana" && p.PhoneE164 == "" && p.UserId is null);
        Assert.Equal(Platform, (await _db.CaseNumbers.SingleAsync(n => n.CaseId == created.Case.Id)).TwilioNumberE164);
        Assert.NotNull((await _db.InvitationCodes.FindAsync(invitation))!.UsedAt);
        Assert.Contains(await _db.AuditEntries.ToListAsync(), e => e.EventType == "case.created");
        Assert.Empty(_sms.Sent);
    }

    [Fact]
    public async Task UsedInvitationIsRejected()
    {
        var invitation = await InvitationAsync(used: true);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _membership.CreateAsync(_inviter, "Dana", invitation, default));
        Assert.Equal("invalid invitation", ex.Message);
    }

    [Fact]
    public async Task ExpiredInvitationIsRejected()
    {
        var invitation = await InvitationAsync(lifetime: TimeSpan.FromDays(-1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _membership.CreateAsync(_inviter, "Dana", invitation, default));
    }

    [Fact]
    public async Task UnknownInvitationIsRejected() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => _membership.CreateAsync(_inviter, "Dana", "INV-NOPE22", default));

    [Fact]
    public async Task JoinActivatesCaseAndNotifiesBoth()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);

        var result = await _membership.JoinAsync(_joiner, created.JoinCode, "sms-join", default);

        Assert.Equal(JoinOutcome.Joined, result.Outcome);
        var @case = await _db.Cases.Include(c => c.Parties).SingleAsync(c => c.Id == created.Case.Id);
        Assert.Equal(CaseStatus.Active, @case.Status);
        var invitee = @case.Parties.Single(p => p.Role == PartyRole.Invitee);
        Assert.Equal(_joiner.Id, invitee.UserId);
        Assert.Equal(_joiner.PhoneE164, invitee.PhoneE164);
        Assert.Contains(_sms.Sent, s => s.From == Platform && s.To == _joiner.PhoneE164 && s.Body == SmsCopy.OptInConfirmation);
        Assert.Contains(_sms.Sent, s => s.From == Platform && s.To == _inviter.PhoneE164
            && s.Body == $"Court Moderator: Dana joined your case #{@case.ShortId}.");
        Assert.Contains(await _db.AuditEntries.ToListAsync(), e => e.EventType == "case.joined");

        // The code is single use.
        var again = await _membership.JoinAsync(_joiner, created.JoinCode, "sms-join", default);
        Assert.NotEqual(JoinOutcome.Joined, again.Outcome);
    }

    [Fact]
    public async Task InviterCannotJoinOwnCase()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);

        var result = await _membership.JoinAsync(_inviter, created.JoinCode, "sms-join", default);

        Assert.Equal(JoinOutcome.AlreadyInCase, result.Outcome);
        Assert.Equal(CaseStatus.Pending, (await _db.Cases.FindAsync(created.Case.Id))!.Status);
        Assert.Empty(_sms.Sent);
    }

    [Fact]
    public async Task RegeneratedCodeRevokesOld()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);

        var fresh = await _membership.RegenerateJoinCodeAsync(created.Case, _inviter, default);

        Assert.NotEqual(created.JoinCode, fresh);
        Assert.NotNull((await _db.JoinCodes.FindAsync(created.JoinCode))!.RevokedAt);
        Assert.Equal(JoinOutcome.InvalidCode, (await _membership.JoinAsync(_joiner, created.JoinCode, "web", default)).Outcome);
        Assert.Equal(JoinOutcome.Joined, (await _membership.JoinAsync(_joiner, fresh, "web", default)).Outcome);
    }

    [Fact]
    public async Task ExpiredJoinCodeIsInvalid()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);
        (await _db.JoinCodes.FindAsync(created.JoinCode))!.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();

        Assert.Equal(JoinOutcome.InvalidCode, (await _membership.JoinAsync(_joiner, created.JoinCode, "web", default)).Outcome);
    }

    [Fact]
    public async Task RegenerateRejectsActiveCaseAndNonInviter()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _membership.RegenerateJoinCodeAsync(created.Case, _joiner, default));

        await _membership.JoinAsync(_joiner, created.JoinCode, "sms-join", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _membership.RegenerateJoinCodeAsync(created.Case, _inviter, default));
    }

    [Fact]
    public async Task CreateWithoutPlatformNumberThrows()
    {
        var membership = new CaseMembership(_db, new HashChainAuditLog(_db, new AuditAppendLock()), _sms,
            new ConfigurationBuilder().Build(), _clock);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default));
        Assert.Equal("Twilio:PlatformNumber is not configured", ex.Message);
        Assert.Empty(await _db.Cases.ToListAsync());
    }
}
