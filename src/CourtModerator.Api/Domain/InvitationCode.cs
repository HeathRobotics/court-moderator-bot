namespace CourtModerator.Api.Domain;

/// <summary>Single-use code that lets a new user sign up.</summary>
public class InvitationCode
{
    public string Code { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public Guid? UsedByUserId { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public Guid? CaseId { get; set; }
}
