namespace CourtModerator.Api.Domain;

/// <summary>Per-user log of routing decisions on the shared number.</summary>
public class RoutingLogEntry
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset At { get; set; }
}
