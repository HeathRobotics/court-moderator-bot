namespace CourtModerator.Api.Domain;

/// <summary>Code a second parent texts to join an existing case.</summary>
public class JoinCode
{
    public string Code { get; set; } = string.Empty;
    public Guid CaseId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}
