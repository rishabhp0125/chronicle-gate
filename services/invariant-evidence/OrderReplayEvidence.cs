using ChronicleGate.Demo.Commerce;
using ChronicleGate.Replay;

namespace ChronicleGate.Invariants.Evidence;

/// <summary>Read-only translation of already reconstructed synthetic order history and sandbox replay into
/// typed evidence. No query, persistence or replay execution happens here.</summary>
public static class OrderReplayEvidence
{
    public const string AttemptEvent = "order-attempt";
    public const string State = "state";
    public const string Attempt = "attempt";
    public const string ConsumedUnits = "consumed-units";
    public const string OrderedUnits = "ordered-units";
    public const string StockAfter = "stock-after";

    /// <param name="completeness">The reducer validates a contiguous prefix but cannot know whether later
    /// attempts exist. Only a caller that read the whole registered history may state Complete.</param>
    public static EvidenceTrace FromHistory(Guid authorizedWorkspaceId, OrderReplayHistory history, EvidenceCompleteness completeness)
    {
        ArgumentNullException.ThrowIfNull(history);
        RequireWorkspace(authorizedWorkspaceId, history.Order);
        return new(authorizedWorkspaceId, history.Snapshots.Select(s => new EvidenceEvent(s.Evidence.EventId,
            authorizedWorkspaceId, s.Attempt, AttemptEvent, history.Order.OrderId, null, s.Evidence.OccurredAt,
            Fields(history.Order, s.Attempt, s.State, s.ConsumedUnits))),
            completeness, EvidenceOrdering.RecordedSequence, EvidenceProvenance.Observed);
    }

    /// <summary>Simulated outcomes keyed by the observed event each step is compared with. Recorded times are
    /// omitted because they are not simulated chronology. A selective window is always Partial.</summary>
    public static EvidenceTrace FromSandbox(Guid authorizedWorkspaceId, SandboxOrderReplay replay)
    {
        ArgumentNullException.ThrowIfNull(replay);
        RequireWorkspace(authorizedWorkspaceId, replay.Order);
        return new(authorizedWorkspaceId, replay.Steps.Select(s =>
        {
            var fields = Fields(replay.Order, s.Attempt, s.SimulatedState, s.SimulatedConsumedUnits);
            fields.Add(StockAfter, new EvidenceValue.Integer(s.SimulatedStockAfter));
            return new EvidenceEvent(s.ObservedEventId, authorizedWorkspaceId, s.Attempt, AttemptEvent,
                replay.Order.OrderId, null, null, fields);
        }), replay.Mode == SandboxReplayMode.Full ? EvidenceCompleteness.Complete : EvidenceCompleteness.Partial,
            EvidenceOrdering.RecordedSequence, EvidenceProvenance.Simulated);
    }

    public static string Symbol(SyntheticOrderState state) => state switch
    {
        SyntheticOrderState.Pending => "pending",
        SyntheticOrderState.Paid => "paid",
        SyntheticOrderState.SoldOut => "sold-out",
        SyntheticOrderState.Exhausted => "exhausted",
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    private static Dictionary<string, EvidenceValue> Fields(ReplayOrderIdentity order, int attempt,
        SyntheticOrderState state, int consumed) => new()
    {
        [Attempt] = new EvidenceValue.Integer(attempt),
        [State] = new EvidenceValue.Symbol(Symbol(state)),
        [ConsumedUnits] = new EvidenceValue.Integer(consumed),
        [OrderedUnits] = new EvidenceValue.Integer(order.Quantity)
    };

    private static void RequireWorkspace(Guid authorizedWorkspaceId, ReplayOrderIdentity order)
    {
        if (authorizedWorkspaceId == Guid.Empty || order.WorkspaceId != authorizedWorkspaceId)
            throw new ArgumentException("History must belong to the authorized workspace.", nameof(authorizedWorkspaceId));
    }
}
