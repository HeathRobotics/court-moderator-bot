namespace CourtModerator.Api.Floor;

/// <summary>
/// Process-wide gate that serializes audit-floor appends. Registered as a singleton so the
/// webhook and the moderation worker (separate DI scopes and DbContexts) cannot both read the
/// same max(Seq) and race to insert it.
/// </summary>
/// <remarks>
/// This only covers a single process. A multi-instance deployment needs a database-level lock
/// (e.g. SQL Server sp_getapplock around the read-and-insert) — deferred. Until then the
/// Seq-conflict retry in <see cref="HashChainAuditLog"/> is the cross-instance safety net.
/// </remarks>
public sealed class AuditAppendLock
{
    internal SemaphoreSlim Gate { get; } = new(1, 1);
}
