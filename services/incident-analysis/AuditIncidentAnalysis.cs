using System.Data;
using ChronicleGate.EventProcessor;
using Npgsql;

namespace ChronicleGate.IncidentAnalysis;

public enum AuditFindingStatus { Complete, IntegrityUnverified, EvidenceLimitReached }
public sealed record AuditIncidentReport(Guid ResourceId, AuditFindingStatus Status,
    AuditIntegrity Integrity, IReadOnlyList<IncidentFinding> Findings);

/// <summary>Trusted server-only reader: caller supplies an authorized workspace and resource.
/// Verify the bounded workspace journal first, then inspect same-snapshot resource metadata.
/// No policy payload, actor ID, raw trace string, credential, or other resource is returned.</summary>
public sealed class AuditIncidentReader
{
    public const int MaxResourceEvidence = 32;
    private readonly Guid workspace;
    private readonly NpgsqlDataSource source;
    public AuditIncidentReader(Guid authorizedWorkspaceId, NpgsqlDataSource source)
    {
        if (authorizedWorkspaceId == Guid.Empty) throw new ArgumentException("Workspace required.");
        workspace = authorizedWorkspaceId;
        this.source = source ?? throw new ArgumentNullException(nameof(source));
    }

    public async Task<AuditIncidentReport> ReadAsync(Guid resourceId,
        int maxEvidence = MaxResourceEvidence,
        int maxVerification = AuditJournal.MaxVerificationRecords, CancellationToken ct = default)
    {
        if (resourceId == Guid.Empty) throw new ArgumentException("Resource required.");
        if (maxEvidence is < 1 or > MaxResourceEvidence)
            throw new ArgumentOutOfRangeException(nameof(maxEvidence));
        if (maxVerification is < 1 or > AuditJournal.MaxVerificationRecords)
            throw new ArgumentOutOfRangeException(nameof(maxVerification));

        await using var connection = await source.OpenConnectionAsync(ct);
        // AuditJournal.VerifyAsync takes a shared lock on the workspace head. A repeatable
        // snapshot prevents an append between verification and evidence reads from changing
        // the set observed here. The transaction only reads (including that shared lock).
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var verification = await new AuditJournal(workspace).VerifyAsync(tx, maxVerification, ct);
        if (verification.Integrity != AuditIntegrity.Verified)
            return new(resourceId, AuditFindingStatus.IntegrityUnverified, verification.Integrity, []);

        var evidence = new List<AuditDecision>(maxEvidence);
        await using (var cmd = new NpgsqlCommand("""
            SELECT event_id,actor_id,policy_version_id,outcome
            FROM chronicle_gate.audit_records
            WHERE workspace_id=@w AND resource_id=@r AND kind=@kind AND outcome IN (@allowed,@denied)
            ORDER BY sequence LIMIT @limit
            """, connection, tx))
        {
            cmd.Parameters.AddWithValue("w", workspace);
            cmd.Parameters.AddWithValue("r", resourceId);
            cmd.Parameters.AddWithValue("kind", (int)AuditKind.AccessDecision);
            cmd.Parameters.AddWithValue("allowed", (int)AuditOutcome.Allowed);
            cmd.Parameters.AddWithValue("denied", (int)AuditOutcome.Denied);
            cmd.Parameters.AddWithValue("limit", maxEvidence + 1);
            await using var row = await cmd.ExecuteReaderAsync(ct);
            while (await row.ReadAsync(ct))
            {
                if (evidence.Count == maxEvidence)
                    return new(resourceId, AuditFindingStatus.EvidenceLimitReached, verification.Integrity, []);
                evidence.Add(new(row.GetGuid(0), row.IsDBNull(1) ? null : row.GetGuid(1),
                    row.IsDBNull(2) ? null : row.GetGuid(2), (AuditOutcome)row.GetInt32(3)));
            }
        }
        await tx.CommitAsync(ct);
        return new(resourceId, AuditFindingStatus.Complete, verification.Integrity, Analyze(evidence));
    }

    private sealed record AuditDecision(Guid EventId, Guid? Actor, Guid? Policy, AuditOutcome Outcome);

    private static IReadOnlyList<IncidentFinding> Analyze(IReadOnlyList<AuditDecision> evidence)
    {
        var result = new List<IncidentFinding>();
        void Add(FindingCode code, FindingConfidence confidence, params Guid[] ids) =>
            result.Add(new(code, confidence, FindingEvidenceSource.AuditJournal, Array.AsReadOnly(ids)));
        var denials = evidence.Where(e => e.Outcome == AuditOutcome.Denied).Select(e => e.EventId).ToArray();
        if (denials.Length > 0)
            Add(FindingCode.AccessDenied, FindingConfidence.Observed, denials);

        // A changed policy/version outcome for the same opaque actor/resource is a lead only.
        // Purpose, roles, data, contexts and true causality are not present in this evidence.
        // Compare the immediately preceding recorded decision for that actor, not arbitrary history.
        var previous = new Dictionary<Guid, AuditDecision>();
        foreach (var row in evidence)
        {
            if (row.Actor is not Guid actor) continue;
            if (row.Outcome == AuditOutcome.Denied && row.Policy is Guid now &&
                previous.TryGetValue(actor, out var prior) && prior.Outcome == AuditOutcome.Allowed &&
                prior.Policy is Guid before && now != before)
                Add(FindingCode.PossiblePolicyRegression, FindingConfidence.Hypothesis, prior.EventId, row.EventId);
            previous[actor] = row;
        }
        return result.AsReadOnly();
    }
}
