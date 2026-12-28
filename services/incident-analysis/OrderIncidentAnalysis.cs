using ChronicleGate.Demo.Commerce;
using ChronicleGate.Replay;
using Npgsql;

namespace ChronicleGate.IncidentAnalysis;

public enum FindingConfidence { Observed, Hypothesis }
public enum FindingEvidenceSource { OrderOutbox, AuditJournal }
public enum FindingCode
{
    SyntheticPaymentOutage, SyntheticPaymentRecovered, RetryBudgetExhausted,
    InventoryReservationRejected, ExplicitRetryReference, PossibleTracePropagationGap,
    AccessDenied, PossiblePolicyRegression
}

// Fixed vocabulary and opaque event references only; no arbitrary values or model text.
public sealed record IncidentFinding(FindingCode Code, FindingConfidence Confidence,
    FindingEvidenceSource Source, IReadOnlyList<Guid> EventIds);

public sealed record OrderIncidentReport(Guid OrderId, int ObservedAttempts,
    IReadOnlyList<IncidentFinding> Findings);

/// <summary>Pure findings from reducer-validated synthetic history. No live operations or clock.
/// Caller must have authorized the workspace and obtained registered history from the server.
/// Findings concern only the observed prefix, not missing events or a real payment system.</summary>
public static class OrderIncidentAnalyzer
{
    public static OrderIncidentReport Analyze(OrderReplayHistory history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var snapshots = history.Snapshots;
        var findings = new List<IncidentFinding>();
        void Add(FindingCode code, FindingConfidence confidence, params Guid[] evidence) =>
            findings.Add(new(code, confidence, FindingEvidenceSource.OrderOutbox,
                Array.AsReadOnly(evidence)));

        var outage = snapshots.Where(s => s.State is SyntheticOrderState.Pending or SyntheticOrderState.Exhausted)
            .Select(s => s.Evidence.EventId).ToArray();
        if (outage.Length > 0)
            Add(FindingCode.SyntheticPaymentOutage, FindingConfidence.Observed, outage);

        var last = history.Latest;
        if (last.State == SyntheticOrderState.Exhausted)
            Add(FindingCode.RetryBudgetExhausted, FindingConfidence.Observed, outage);
        if (last.State == SyntheticOrderState.Paid && outage.Length > 0)
            Add(FindingCode.SyntheticPaymentRecovered, FindingConfidence.Observed,
                [.. outage, last.Evidence.EventId]);
        if (last.State == SyntheticOrderState.SoldOut)
            Add(FindingCode.InventoryReservationRejected, FindingConfidence.Observed, last.Evidence.EventId);

        for (var i = 1; i < snapshots.Count; i++)
        {
            var prior = snapshots[i - 1].Evidence;
            var current = snapshots[i].Evidence;
            // Explicit matching references are metadata observations, not proof of cause.
            // Same timestamp or correlation alone must never be promoted to a causal edge.
            if (current.CausationId == prior.EventId && current.CorrelationId == prior.CorrelationId)
                Add(FindingCode.ExplicitRetryReference, FindingConfidence.Observed, prior.EventId, current.EventId);
            else
                Add(FindingCode.PossibleTracePropagationGap, FindingConfidence.Hypothesis, prior.EventId, current.EventId);
        }
        return new(history.Order.OrderId, snapshots.Count, findings.AsReadOnly());
    }
}

/// <summary>Trusted server-only reader. Authorization is enforced by the caller, not this class.
/// It delegates to the existing workspace-scoped, read-only historical observer.</summary>
public sealed class OrderIncidentReader(Guid authorizedWorkspaceId, NpgsqlDataSource source)
{
    private readonly OrderHistoryRepository history = new(authorizedWorkspaceId, source);

    public async Task<OrderIncidentReport?> ReadAsync(Guid orderId, CancellationToken ct = default)
    {
        var evidence = await history.ReadAsync(orderId, ct);
        return evidence is null ? null : OrderIncidentAnalyzer.Analyze(evidence);
    }
}
