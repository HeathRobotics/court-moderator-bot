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
    private readonly IConfiguration _config;

    public CaseMembershipTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Twilio:PlatformNumber"] = Platform })
            .Build();
        _membership = new CaseMembership(_db, new HashChainAuditLog(_db, new AuditAppendLock()), _sms, _config, _clock);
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

    private static JoinConsent Consent(string method) => new(method, null, SendOptInConfirmation: true);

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

        var result = await _membership.JoinAsync(_joiner, created.JoinCode, Consent("sms-join"), default);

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
        var again = await _membership.JoinAsync(_joiner, created.JoinCode, Consent("sms-join"), default);
        Assert.NotEqual(JoinOutcome.Joined, again.Outcome);
    }

    [Fact]
    public async Task InviterCannotJoinOwnCase()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);

        var result = await _membership.JoinAsync(_inviter, created.JoinCode, Consent("sms-join"), default);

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
        Assert.Equal(JoinOutcome.InvalidCode, (await _membership.JoinAsync(_joiner, created.JoinCode, Consent("web"), default)).Outcome);
        Assert.Equal(JoinOutcome.Joined, (await _membership.JoinAsync(_joiner, fresh, Consent("web"), default)).Outcome);
    }

    [Fact]
    public async Task ExpiredJoinCodeIsInvalid()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);
        (await _db.JoinCodes.FindAsync(created.JoinCode))!.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();

        Assert.Equal(JoinOutcome.InvalidCode, (await _membership.JoinAsync(_joiner, created.JoinCode, Consent("web"), default)).Outcome);
    }

    [Fact]
    public async Task RegenerateRejectsActiveCaseAndNonInviter()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _membership.RegenerateJoinCodeAsync(created.Case, _joiner, default));

        await _membership.JoinAsync(_joiner, created.JoinCode, Consent("sms-join"), default);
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

    private CaseMembership MembershipOn(AppDbContext db) =>
        new(db, new HashChainAuditLog(db, new AuditAppendLock()), _sms, _config, _clock);

    [Fact]
    public async Task CaseJoinedFloorEventCarriesConsentTextVersion()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);

        await _membership.JoinAsync(_joiner, created.JoinCode, Consent("web"), default);

        var joined = await _db.AuditEntries.SingleAsync(e => e.EventType == "case.joined");
        using var payload = System.Text.Json.JsonDocument.Parse(joined.PayloadJson);
        Assert.Equal(CourtModerator.Api.Auth.ConsentText.Version, payload.RootElement.GetProperty("consentTextVersion").GetString());
        Assert.Equal("web", payload.RootElement.GetProperty("consentMethod").GetString());
    }

    [Fact]
    public async Task JoinThatLosesTheRaceForTheCodeChangesNothingAndSendsNothing()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);
        // This request previews the code (as the SMS and web callers do before recording consent)...
        Assert.Equal(JoinOutcome.Joined, (await _membership.PreviewJoinAsync(_joiner, created.JoinCode, default)).Outcome);

        // ...then another phone joins with the same code first, in another request.
        var rival = new User { Id = Guid.NewGuid(), PhoneE164 = "+15551110003", DisplayName = "Riley", CreatedAt = DateTimeOffset.UtcNow };
        await using (var other = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options))
        {
            other.Users.Add(rival);
            await other.SaveChangesAsync();
            Assert.Equal(JoinOutcome.Joined, (await MembershipOn(other).JoinAsync(rival, created.JoinCode, Consent("web"), default)).Outcome);
        }
        var sentBefore = _sms.Sent.Count;

        var result = await _membership.JoinAsync(_joiner, created.JoinCode, Consent("sms-join"), default);

        Assert.Equal(JoinOutcome.InvalidCode, result.Outcome);
        Assert.Equal(sentBefore, _sms.Sent.Count);
        await using var check = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        var invitee = await check.Parties.SingleAsync(p => p.CaseId == created.Case.Id && p.Role == PartyRole.Invitee);
        Assert.Equal(rival.Id, invitee.UserId);
        Assert.Equal(rival.PhoneE164, invitee.PhoneE164);
        Assert.Single(await check.AuditEntries.Where(e => e.EventType == "case.joined").ToListAsync());
    }

    [Fact]
    public async Task JoinIntoAnInviteeSlotAlreadyTakenIsInvalidAndLeavesTheCodeUnused()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);
        Assert.Equal(JoinOutcome.Joined, (await _membership.PreviewJoinAsync(_joiner, created.JoinCode, default)).Outcome);
        // The slot is claimed by another request (e.g. through a different code) after the preview.
        var rival = new User { Id = Guid.NewGuid(), PhoneE164 = "+15551110003", DisplayName = "Riley", CreatedAt = DateTimeOffset.UtcNow };
        await using (var other = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options))
        {
            other.Users.Add(rival);
            await other.SaveChangesAsync();
            await other.Parties.Where(p => p.CaseId == created.Case.Id && p.Role == PartyRole.Invitee)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.UserId, rival.Id).SetProperty(p => p.PhoneE164, rival.PhoneE164));
        }

        var result = await _membership.JoinAsync(_joiner, created.JoinCode, Consent("sms-join"), default);

        Assert.Equal(JoinOutcome.InvalidCode, result.Outcome);
        Assert.Empty(_sms.Sent);
        await using var check = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        Assert.Null((await check.JoinCodes.SingleAsync(c => c.Code == created.JoinCode)).UsedAt); // no half-claim
        Assert.Equal(rival.Id, (await check.Parties.SingleAsync(p => p.CaseId == created.Case.Id && p.Role == PartyRole.Invitee)).UserId);
        Assert.Empty(await check.AuditEntries.Where(e => e.EventType == "case.joined").ToListAsync());
    }

    [Fact]
    public async Task JoinCanLeaveTheOptInConfirmationToTheCaller()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);

        var result = await _membership.JoinAsync(_joiner, created.JoinCode, new JoinConsent("web", null, SendOptInConfirmation: false), default);

        Assert.Equal(JoinOutcome.Joined, result.Outcome);
        Assert.DoesNotContain(_sms.Sent, s => s.Body == SmsCopy.OptInConfirmation);
        Assert.Contains(_sms.Sent, s => s.To == _inviter.PhoneE164);
    }

    [Fact]
    public async Task CaseCreatedFloorEventCarriesTheInvitersLatestConsent()
    {
        var older = new ConsentRecord
        {
            Id = Guid.NewGuid(), UserId = _inviter.Id, Method = "sms-join", ConsentTextVersion = "old",
            At = DateTimeOffset.UtcNow.AddDays(-3),
        };
        var latest = new ConsentRecord
        {
            Id = Guid.NewGuid(), UserId = _inviter.Id, Method = "web", ConsentTextVersion = CourtModerator.Api.Auth.ConsentText.Version,
            At = DateTimeOffset.UtcNow.AddMinutes(-5),
        };
        _db.ConsentRecords.AddRange(latest, older);
        await _db.SaveChangesAsync();

        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);

        var entry = await _db.AuditEntries.SingleAsync(e => e.CaseId == created.Case.Id && e.EventType == "case.created");
        using var payload = System.Text.Json.JsonDocument.Parse(entry.PayloadJson);
        var consent = payload.RootElement.GetProperty("inviterConsent");
        Assert.Equal(latest.Id, consent.GetProperty("consentRecordId").GetGuid());
        Assert.Equal("web", consent.GetProperty("method").GetString());
        Assert.Equal(CourtModerator.Api.Auth.ConsentText.Version, consent.GetProperty("consentTextVersion").GetString());
        Assert.Equal(latest.At, consent.GetProperty("at").GetDateTimeOffset());
    }

    [Fact]
    public async Task CaseJoinedFloorEventNamesTheConsentRecord()
    {
        var created = await _membership.CreateAsync(_inviter, "Dana", await InvitationAsync(), default);
        var recordId = Guid.NewGuid();

        await _membership.JoinAsync(_joiner, created.JoinCode, new JoinConsent("web", recordId, SendOptInConfirmation: true), default);

        var joined = await _db.AuditEntries.SingleAsync(e => e.EventType == "case.joined");
        using var payload = System.Text.Json.JsonDocument.Parse(joined.PayloadJson);
        Assert.Equal(recordId, payload.RootElement.GetProperty("consentRecordId").GetGuid());
    }

    [Fact]
    public async Task InvitationClaimedByAConcurrentCreateLeavesNoSecondCase()
    {
        var invitation = await InvitationAsync();
        var hook = new CommandHookInterceptor();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection).AddInterceptors(hook).Options);
        // Another create claims the same invitation after this one's in-memory check, before its claim.
        hook.Arm("UPDATE \"InvitationCodes\"", async command =>
        {
            await using var race = command.Connection!.CreateCommand();
            race.Transaction = command.Transaction;
            race.CommandText = "UPDATE \"InvitationCodes\" SET \"UsedAt\" = $at WHERE \"Code\" = $code";
            race.Parameters.Add(new SqliteParameter("$at", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz")));
            race.Parameters.Add(new SqliteParameter("$code", invitation));
            Assert.Equal(1, await race.ExecuteNonQueryAsync());
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MembershipOn(db).CreateAsync(_inviter, "Dana", invitation, default));

        Assert.True(hook.Fired);
        Assert.Equal("invalid invitation", ex.Message);
        await using var check = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        Assert.Empty(await check.Cases.ToListAsync());
        Assert.Empty(await check.Parties.ToListAsync());
        Assert.Empty(await check.JoinCodes.ToListAsync());
        Assert.Empty(await check.AuditEntries.ToListAsync());
    }

    [Fact]
    public async Task CreateRetriesWhenAnotherCaseTakesTheShortIdBeforeSave()
    {
        var hook = new CourtModerator.Api.Tests.Fakes.SavingHookInterceptor();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection).AddInterceptors(hook).Options);
        string? taken = null;
        hook.Arm(
            ctx => ctx.ChangeTracker.Entries<Case>().Any(e => e.State == EntityState.Added),
            async ctx =>
            {
                // A concurrent create committed a case with the same short id after this one's pre-check.
                taken = ctx.ChangeTracker.Entries<Case>().Single(e => e.State == EntityState.Added).Entity.ShortId;
                await using var other = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
                other.Cases.Add(new Case { Id = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, Status = CaseStatus.Pending, ShortId = taken });
                await other.SaveChangesAsync();
            });

        var created = await MembershipOn(db).CreateAsync(_inviter, "Dana", await InvitationAsync(), default);

        Assert.True(hook.Fired);
        Assert.NotEqual(taken, created.Case.ShortId);
        await using var check = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        var saved = await check.Cases.Include(c => c.Parties).SingleAsync(c => c.Id == created.Case.Id);
        Assert.Equal(created.Case.ShortId, saved.ShortId);
        Assert.Equal(2, saved.Parties.Count);
        Assert.True(await check.JoinCodes.AnyAsync(c => c.Code == created.JoinCode && c.CaseId == saved.Id));
        var audit = await check.AuditEntries.SingleAsync(e => e.CaseId == saved.Id && e.EventType == "case.created");
        Assert.Contains(saved.ShortId, audit.PayloadJson);
    }
}
