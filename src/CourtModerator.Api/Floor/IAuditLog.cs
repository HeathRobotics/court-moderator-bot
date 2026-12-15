using System.Threading;
using System.Threading.Tasks;

namespace CourtModerator.Api.Floor;

/// <summary>
/// Append-only hashed audit log. No update or delete paths exist on this interface.
/// </summary>
public interface IAuditLog
{
    /// <summary>
    /// Appends a new entry to the global hash chain.
    /// </summary>
    Task<AuditEntry> AppendAsync(Guid caseId, string eventType, object payload, CancellationToken ct);

    /// <summary>
    /// Recomputes every entry's hash from stored fields and verifies the chain links.
    /// Returns false on the first mismatch or broken PrevHash link, else true.
    /// </summary>
    Task<bool> VerifyAsync(CancellationToken ct);

    /// <summary>
    /// Returns all entries for the given case in Seq order.
    /// </summary>
    IAsyncEnumerable<AuditEntry> ReadAsync(Guid caseId, CancellationToken ct);
}
