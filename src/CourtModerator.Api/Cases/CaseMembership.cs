using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Sms;
using CourtModerator.Api.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CourtModerator.Api.Cases;

public sealed record CreatedCase(Case Case, string JoinCode);

public enum JoinOutcome { Joined, InvalidCode, AlreadyInCase }

public sealed record JoinResult(JoinOutcome Outcome, Case? Case = null);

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
        var invitation = await db.InvitationCodes.FindAsync([invitationCode], ct);
        if (invitation is null || invitation.UsedAt is not null || invitation.ExpiresAt <= now)
            throw new InvalidOperationException("invalid invitation");

        var platformNumber = PlatformNumber;
        var shortId = await NewShortIdAsync(ct);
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
        invitation.UsedByUserId = inviter.Id;
        invitation.UsedAt = now;
        invitation.CaseId = @case.Id;
        var code = await AddNewJoinCodeAsync(@case.Id, now, ct);
        await db.SaveChangesAsync(ct);

        await audit.AppendAsync(@case.Id, "case.created", new { inviterPartyId = inviterParty.Id, shortId }, ct);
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

    public async Task<JoinResult> JoinAsync(User joiner, string joinCode, string consentMethod, CancellationToken ct)
    {
        var (outcome, @case, invitee) = await PreviewJoinAsync(joiner, joinCode, ct);
        if (outcome != JoinOutcome.Joined)
            return new JoinResult(outcome, outcome == JoinOutcome.AlreadyInCase ? @case : null);

        var code = (await db.JoinCodes.FindAsync([joinCode], ct))!;
        invitee!.UserId = joiner.Id;
        invitee.PhoneE164 = joiner.PhoneE164;
        @case!.Status = CaseStatus.Active;
        code.UsedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);

        await audit.AppendAsync(@case.Id, "case.joined", new { inviteePartyId = invitee.Id, consentMethod }, ct);

        var from = @case.Number?.TwilioNumberE164 is { Length: > 0 } n ? n : PlatformNumber;
        var inviter = @case.Parties.First(p => p.Role == PartyRole.Inviter);
        await NotifyAsync(from, joiner.PhoneE164, SmsCopy.OptInConfirmation, ct);
        await NotifyAsync(from, inviter.PhoneE164, SmsCopy.JoinedNotice(invitee.DisplayName, @case.ShortId), ct);
        return new JoinResult(JoinOutcome.Joined, @case);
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

    private async Task<string> NewShortIdAsync(CancellationToken ct)
    {
        for (var i = 0; i < ShortIdAttempts; i++)
        {
            var candidate = CodeGenerator.ShortId();
            if (!await db.Cases.AnyAsync(c => c.ShortId == candidate && c.Status != CaseStatus.Closed, ct))
                return candidate;
        }
        throw new InvalidOperationException("could not allocate a case short id");
    }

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
