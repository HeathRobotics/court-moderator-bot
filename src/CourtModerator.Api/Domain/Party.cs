namespace CourtModerator.Api.Domain;

public class Party
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string PhoneE164 { get; set; } = string.Empty;
    public PartyRole Role { get; set; }

    public Case? Case { get; set; }
}
