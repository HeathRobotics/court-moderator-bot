namespace CourtModerator.Api.Domain;

public class Case
{
    public Guid Id { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public CaseStatus Status { get; set; }
    /// <summary>4-digit code senders use to address this case on the shared number; unique among open cases.</summary>
    public string ShortId { get; set; } = string.Empty;
    public Guid? CreatedByUserId { get; set; }
    public List<Party> Parties { get; set; } = new();
    public CaseNumber? Number { get; set; }
}
