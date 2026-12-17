namespace CourtModerator.Api.Domain;

/// <summary>A person who can take part in cases; identified by phone number.</summary>
public class User
{
    public Guid Id { get; set; }
    public string PhoneE164 { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
