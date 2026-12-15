using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CourtModerator.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Floor;

/// <summary>
/// SHA-256 hash-chained audit log backed by <see cref="AppDbContext.AuditEntries"/>.
/// The chain is global and monotonic: every entry's PrevHash equals the prior entry's Hash
/// regardless of CaseId. <see cref="ReadAsync"/> filters by CaseId for per-case export.
/// </summary>
public sealed class HashChainAuditLog : IAuditLog
{
    private const string GenesisHash = "GENESIS";

    private readonly AppDbContext _db;

    public HashChainAuditLog(AppDbContext db) => _db = db;

    /// <inheritdoc/>
    public async Task<AuditEntry> AppendAsync(
        Guid caseId,
        string eventType,
        object payload,
        CancellationToken ct)
    {
        var payloadJson = JsonSerializer.Serialize(payload);
        var createdAt = DateTimeOffset.UtcNow;

        // Determine prev hash and next seq atomically within this call.
        var maxSeq = await _db.AuditEntries
            .OrderByDescending(e => e.Seq)
            .Select(e => (long?)e.Seq)
            .FirstOrDefaultAsync(ct);

        long seq = (maxSeq ?? 0L) + 1L;

        var prevHash = maxSeq.HasValue
            ? await _db.AuditEntries
                .Where(e => e.Seq == maxSeq.Value)
                .Select(e => e.Hash)
                .SingleAsync(ct)
            : GenesisHash;

        var hash = ComputeHash(prevHash, seq, caseId, eventType, payloadJson, createdAt);

        var entry = new AuditEntry
        {
            Seq = seq,
            CaseId = caseId,
            EventType = eventType,
            PayloadJson = payloadJson,
            PrevHash = prevHash,
            Hash = hash,
            CreatedAt = createdAt,
        };

        _db.AuditEntries.Add(entry);
        await _db.SaveChangesAsync(ct);

        return entry;
    }

    /// <inheritdoc/>
    public async Task<bool> VerifyAsync(CancellationToken ct)
    {
        var entries = await _db.AuditEntries
            .OrderBy(e => e.Seq)
            .ToListAsync(ct);

        if (entries.Count == 0)
            return true;

        string expectedPrev = GenesisHash;

        foreach (var entry in entries)
        {
            if (entry.PrevHash != expectedPrev)
                return false;

            var recomputed = ComputeHash(
                entry.PrevHash,
                entry.Seq,
                entry.CaseId,
                entry.EventType,
                entry.PayloadJson,
                entry.CreatedAt);

            if (recomputed != entry.Hash)
                return false;

            expectedPrev = entry.Hash;
        }

        return true;
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<AuditEntry> ReadAsync(
        Guid caseId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var entries = await _db.AuditEntries
            .Where(e => e.CaseId == caseId)
            .OrderBy(e => e.Seq)
            .ToListAsync(ct);

        foreach (var entry in entries)
            yield return entry;
    }

    // -------------------------------------------------------------------------
    // Hash = SHA256Hex(LP(PrevHash) + LP(Seq) + LP(CaseId) + LP(EventType) + LP(PayloadJson) + LP(CreatedAtMs))
    // where LP(x) = "<length of x>:" + x. Length-prefixing makes field boundaries unambiguous,
    // so characters cannot be shifted from one field to its neighbour without changing the hash.
    // -------------------------------------------------------------------------
    private static string ComputeHash(
        string prevHash,
        long seq,
        Guid caseId,
        string eventType,
        string payloadJson,
        DateTimeOffset createdAt)
    {
        var input = new StringBuilder();
        AppendField(input, prevHash);
        AppendField(input, seq.ToString(CultureInfo.InvariantCulture));
        AppendField(input, caseId.ToString("D"));
        AppendField(input, eventType);
        AppendField(input, payloadJson);
        AppendField(input, createdAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input.ToString()));
        return Convert.ToHexStringLower(bytes);
    }

    private static void AppendField(StringBuilder sb, string value) =>
        sb.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
}
