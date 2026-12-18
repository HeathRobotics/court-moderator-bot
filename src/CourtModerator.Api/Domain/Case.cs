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
    /// <summary>IANA zone used to resolve relative dates and show dates for this case.</summary>
    public string TimeZone { get; set; } = "America/New_York";
    public CaseNumber? Number { get; set; }
}
