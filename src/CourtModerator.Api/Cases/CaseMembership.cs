using CourtModerator.Api.Auth;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Sms;
using CourtModerator.Api.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Cases;

public sealed record CreatedCase(Case Case, string JoinCode);

public enum JoinOutcome { Joined, InvalidCode, AlreadyInCase }

public sealed record JoinResult(JoinOutcome Outcome, Case? Case = null);

/// <summary>
/// How the joiner consented. <paramref name="RecordId"/> is the <see cref="ConsentRecord"/> the caller
/// wrote (named on the case floor). <paramref name="SendOptInConfirmation"/> is false only when the caller
/// has already sent the opt-in confirmation itself (a new web sign-up), so nobody gets it twice.
/// </summary>
public sealed record JoinConsent(string Method, Guid? RecordId, bool SendOptInConfirmation);

/// <summary>Creates cases from invitations and lets the second parent join with a code.</summary>
public sealed class CaseMembership(
    AppDbContext db,
    IAuditLog audit,
    ISmsSender sms,
    IConfiguration config,
    TimeProvider clock,
    ILogger<CaseMembership>? log = null)
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromDays(14);
    private const int ShortIdAttempts = 20;

    private string PlatformNumber =>
        config["Twilio:PlatformNumber"] is { Length: > 0 } n
            ? n
            : throw new InvalidOperationException("Twilio:PlatformNumber is not configured");

    public async Task<CreatedCase> CreateAsync(User inviter, string otherParentName, string invitationCode, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var invitation = await db.InvitationCodes.AsNoTracking().FirstOrDefaultAsync(i => i.Code == invitationCode, ct);
        if (invitation is null || invitation.UsedAt is not null || invitation.ExpiresAt <= now)
            throw new InvalidOperationException("invalid invitation");

        var platformNumber = PlatformNumber;
        var attempts = 0;
        var shortId = await NewShortIdAsync(() => attempts++, ct);
        var @case = new Case
        {
            Id = Guid.NewGuid(),
            CreatedAt = now,
            Status = CaseStatus.Pending,
            ShortId = shortId,
            CreatedByUserId = inviter.Id,
        };
        var inviterParty = new Party
        {
            Id = Guid.NewGuid(),
            CaseId = @case.Id,
            Role = PartyRole.Inviter,
            DisplayName = inviter.DisplayName,
            PhoneE164 = inviter.PhoneE164,
            UserId = inviter.Id,
        };
        var inviteeParty = new Party
        {
            Id = Guid.NewGuid(),
            CaseId = @case.Id,
            Role = PartyRole.Invitee,
            DisplayName = otherParentName,
            PhoneE164 = string.Empty,
            UserId = null,
        };
        db.Cases.Add(@case);
        db.Parties.AddRange(inviterParty, inviteeParty);
        db.CaseNumbers.Add(new CaseNumber
        {
            Id = Guid.NewGuid(),
            CaseId = @case.Id,
            TwilioNumberE164 = platformNumber,
            MessagingServiceSid = config["Twilio:MessagingServiceSid"] ?? string.Empty,
        });
        var code = await AddNewJoinCodeAsync(@case.Id, now, ct);

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Single use: of two concurrent creates with the same invitation exactly one claims it;
            // the other rolls back and leaves no case behind.
            var claimed = await db.InvitationCodes
                .Where(i => i.Code == invitationCode && i.UsedAt == null)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(i => i.UsedAt, now)
                    .SetProperty(i => i.UsedByUserId, inviter.Id)
                    .SetProperty(i => i.CaseId, @case.Id), ct);
            if (claimed != 1)
            {
                await tx.RollbackAsync(ct);
                foreach (var added in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList())
                    added.State = EntityState.Detached;
                throw new InvalidOperationException("invalid invitation");
            }

            // The pre-check above cannot stop a concurrent create taking the same short id before this
            // save; the unique index catches it, and a fresh id is tried within the same attempt cap.
            while (true)
            {
                try
                {
                    await db.SaveChangesAsync(ct);
                    break;
                }
                catch (DbUpdateException)
                {
                    // Only a short-id collision is retried; any other failure propagates.
                    if (!await ShortIdTakenByAnotherCaseAsync(@case, ct)) throw;
                    shortId = await NewShortIdAsync(() => attempts++, ct);
                    @case.ShortId = shortId;
                }
            }
            await tx.CommitAsync(ct);
        }
        // Keep a tracked copy of the invitation in step with the claimed row.
        if (db.InvitationCodes.Local.FirstOrDefault(i => i.Code == invitationCode) is { } trackedInvitation)
            await db.Entry(trackedInvitation).ReloadAsync(ct);

        // The creator's consent goes on the case floor with the case itself.
        var inviterConsent = (await db.ConsentRecords.AsNoTracking().Where(r => r.UserId == inviter.Id).ToListAsync(ct))
            .OrderByDescending(r => r.At).FirstOrDefault();
        await audit.AppendAsync(@case.Id, "case.created", new
        {
            inviterPartyId = inviterParty.Id,
            shortId,
            inviterConsent = inviterConsent is null ? null : new
            {
                consentRecordId = inviterConsent.Id,
                method = inviterConsent.Method,
                consentTextVersion = inviterConsent.ConsentTextVersion,
                at = inviterConsent.At,
            },
        }, ct);
        return new CreatedCase(@case, code);
    }

    /// <summary>
    /// Looks up what a code would join without changing anything. <see cref="JoinOutcome.Joined"/> means
    /// the code is usable by <paramref name="joiner"/> (null for a phone with no account yet).
    /// </summary>
    public async Task<(JoinOutcome Outcome, Case? Case, Party? Invitee)> PreviewJoinAsync(
        User? joiner, string joinCode, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var code = await db.JoinCodes.FindAsync([joinCode], ct);
        if (code is null || code.UsedAt is not null || code.RevokedAt is not null || code.ExpiresAt <= now)
            return (JoinOutcome.InvalidCode, null, null);

        var @case = await db.Cases.Include(c => c.Parties).Include(c => c.Number)
            .FirstOrDefaultAsync(c => c.Id == code.CaseId, ct);
        var invitee = @case?.Parties.FirstOrDefault(p => p.Role == PartyRole.Invitee);
        if (@case is null || @case.Status != CaseStatus.Pending || invitee is null || invitee.UserId is not null)
            return (JoinOutcome.InvalidCode, null, null);

        if (joiner is not null && @case.Parties.Any(p => p.UserId == joiner.Id))
            return (JoinOutcome.AlreadyInCase, @case, invitee);

        return (JoinOutcome.Joined, @case, invitee);
    }

    /// <summary>
    /// Joins <paramref name="joiner"/> as the case's invitee. The join code and the invitee slot are
    /// claimed with conditional updates in one transaction, so of two concurrent joins with the same
    /// code exactly one wins; the loser gets <see cref="JoinOutcome.InvalidCode"/>, changes nothing
    /// and is sent nothing. Ordering stays claim/save → floor → SMS.
    /// </summary>
    public async Task<JoinResult> JoinAsync(User joiner, string joinCode, JoinConsent consent, CancellationToken ct)
    {
        var (outcome, @case, invitee) = await PreviewJoinAsync(joiner, joinCode, ct);
        if (outcome != JoinOutcome.Joined)
            return new JoinResult(outcome, outcome == JoinOutcome.AlreadyInCase ? @case : null);

        var now = clock.GetUtcNow();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var codeClaimed = await db.JoinCodes
                .Where(c => c.Code == joinCode && c.UsedAt == null && c.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now), ct);
            var slotClaimed = codeClaimed == 1 && await db.Parties
                .Where(p => p.Id == invitee!.Id && p.UserId == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.UserId, joiner.Id)
                    .SetProperty(p => p.PhoneE164, joiner.PhoneE164), ct) == 1;
            if (!slotClaimed)
            {
                // Lost a race: another join used the code or took the slot after the preview.
                await tx.RollbackAsync(ct);
                await ReloadAsync(@case!, invitee!, joinCode, ct);
                return new JoinResult(JoinOutcome.InvalidCode);
            }

            // Keep the tracked copies in step with the claimed rows.
            var code = (await db.JoinCodes.FindAsync([joinCode], ct))!;
            code.UsedAt = now;
            invitee!.UserId = joiner.Id;
            invitee.PhoneE164 = joiner.PhoneE164;
            @case!.Status = CaseStatus.Active;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        await audit.AppendAsync(@case.Id, "case.joined", new
        {
            inviteePartyId = invitee.Id,
            consentMethod = consent.Method,
            consentTextVersion = ConsentText.Version,
            consentRecordId = consent.RecordId,
        }, ct);

        var from = @case.Number?.TwilioNumberE164 is { Length: > 0 } n ? n : PlatformNumber;
        var inviter = @case.Parties.First(p => p.Role == PartyRole.Inviter);
        if (consent.SendOptInConfirmation)
            await NotifyAsync(from, joiner.PhoneE164, SmsCopy.OptInConfirmation, ct);
        await NotifyAsync(from, inviter.PhoneE164, SmsCopy.JoinedNotice(invitee.DisplayName, @case.ShortId), ct);
        return new JoinResult(JoinOutcome.Joined, @case);
    }

    /// <summary>Refreshes tracked copies a lost join race left stale, so they never get written back.</summary>
    private async Task ReloadAsync(Case @case, Party invitee, string joinCode, CancellationToken ct)
    {
        await db.Entry(@case).ReloadAsync(ct);
        await db.Entry(invitee).ReloadAsync(ct);
        if (db.JoinCodes.Local.FirstOrDefault(c => c.Code == joinCode) is { } code)
            await db.Entry(code).ReloadAsync(ct);
    }

    /// <summary>Revokes the case's live join codes and issues a new one. Only the inviter of a Pending case may ask.</summary>
    public async Task<string> RegenerateJoinCodeAsync(Case @case, User requester, CancellationToken ct)
    {
        var current = await db.Cases.AsNoTracking().Where(c => c.Id == @case.Id).Select(c => c.Status).FirstOrDefaultAsync(ct);
        if (current != CaseStatus.Pending) throw new InvalidOperationException("case is not pending");
        var isInviter = await db.Parties.AnyAsync(
            p => p.CaseId == @case.Id && p.UserId == requester.Id && p.Role == PartyRole.Inviter, ct);
        if (!isInviter) throw new InvalidOperationException("only the inviter can regenerate the join code");

        var now = clock.GetUtcNow();
        var live = await db.JoinCodes
            .Where(c => c.CaseId == @case.Id && c.RevokedAt == null && c.UsedAt == null)
            .ToListAsync(ct);
        foreach (var old in live) old.RevokedAt = now;
        var code = await AddNewJoinCodeAsync(@case.Id, now, ct);
        await db.SaveChangesAsync(ct);
        return code;
    }

    private async Task<string> AddNewJoinCodeAsync(Guid caseId, DateTimeOffset now, CancellationToken ct)
    {
        string code;
        do { code = CodeGenerator.Join(); }
        while (await db.JoinCodes.AnyAsync(c => c.Code == code, ct));
        db.JoinCodes.Add(new JoinCode { Code = code, CaseId = caseId, CreatedAt = now, ExpiresAt = now + CodeLifetime });
        return code;
    }

    /// <summary>Picks an unused short id; <paramref name="nextAttempt"/> counts attempts across retries.</summary>
    private async Task<string> NewShortIdAsync(Func<int> nextAttempt, CancellationToken ct)
    {
        while (nextAttempt() < ShortIdAttempts)
        {
            var candidate = CodeGenerator.ShortId();
            if (!await db.Cases.AnyAsync(c => c.ShortId == candidate && c.Status != CaseStatus.Closed, ct))
                return candidate;
        }
        throw new InvalidOperationException("could not allocate a case short id");
    }

    private Task<bool> ShortIdTakenByAnotherCaseAsync(Case @case, CancellationToken ct) =>
        db.Cases.AsNoTracking().AnyAsync(
            c => c.ShortId == @case.ShortId && c.Status != CaseStatus.Closed && c.Id != @case.Id, ct);

    private async Task NotifyAsync(string from, string to, string body, CancellationToken ct)
    {
        try
        {
            await sms.SendAsync(from, to, body, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogError(ex, "Failed to send join notice");
        }
    }
}
