namespace CourtModerator.Api.Domain;

/// <summary>A fact extracted from a delivered message; never deleted, only superseded.</summary>
public class CaseFact
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    /// <summary>child_support, alimony, work_schedule or custody_schedule.</summary>
    public string Topic { get; set; } = string.Empty;
    /// <summary>Whose fact.</summary>
    public Guid SubjectPartyId { get; set; }
    /// <summary>statement, agreement or claim.</summary>
    public string Kind { get; set; } = "statement";
    /// <summary>
    /// For an agreement: the earlier Delivered message from the other parent whose proposal this
    /// accepts, verified by the server. Null for an unverified (legacy) agreement and other kinds.
    /// </summary>
    public Guid? AcceptedMessageId { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    /// <summary>e.g. "weekly:Tue,Thu", or null.</summary>
    public string? Recurrence { get; set; }
    /// <summary>e.g. "16:30-22:00", or null.</summary>
    public string? TimeRange { get; set; }
    public string Details { get; set; } = string.Empty;
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    /// <summary>current, superseded or unsettled.</summary>
    public string State { get; set; } = "current";
    public Guid? SupersededByFactId { get; set; }
    public Guid SourceMessageId { get; set; }
    /// <summary>The source Message.CreatedAt.</summary>
    public DateTimeOffset SourceSentAt { get; set; }
    public string ModelId { get; set; } = string.Empty;
    public DateTimeOffset ExtractedAt { get; set; }
}
