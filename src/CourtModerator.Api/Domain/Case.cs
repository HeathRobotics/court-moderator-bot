namespace CourtModerator.Api.Domain;

public class Case
{
    public Guid Id { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public CaseStatus Status { get; set; }
    public List<Party> Parties { get; set; } = new();
    public CaseNumber? Number { get; set; }
}
