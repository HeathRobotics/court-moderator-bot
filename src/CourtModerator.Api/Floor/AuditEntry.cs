namespace CourtModerator.Api.Floor;

/// <summary>
/// An immutable record in the append-only hashed audit chain.
/// Once persisted, Seq, Hash, PrevHash, EventType, PayloadJson, and CreatedAt
/// must never be mutated — the hash chain will detect any alteration.
/// </summary>
public sealed class AuditEntry
{
    /// <summary>Monotonically increasing sequence number across the entire chain (1-based).</summary>
    public long Seq { get; set; }

    /// <summary>The case this event belongs to (per-case read filtering; covered by the hash).</summary>
    public Guid CaseId { get; set; }

    /// <summary>Short descriptor of the event (e.g. "MsgReceived").</summary>
    public string EventType { get; set; } = string.Empty;

    /// <summary>JSON-serialized payload, stored verbatim and used in hash computation.</summary>
    public string PayloadJson { get; set; } = string.Empty;

    /// <summary>Hash of the previous entry (or "GENESIS" for the first entry).</summary>
    public string PrevHash { get; set; } = string.Empty;

    /// <summary>
    /// SHA-256 hex digest over the length-prefixed fields PrevHash, Seq, CaseId, EventType,
    /// PayloadJson and CreatedAtMs.
    /// </summary>
    public string Hash { get; set; } = string.Empty;

    /// <summary>UTC timestamp captured once at append time; used in hash computation.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}
