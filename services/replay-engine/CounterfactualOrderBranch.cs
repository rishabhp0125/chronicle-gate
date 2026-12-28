using ChronicleGate.Demo.Commerce;

namespace ChronicleGate.Replay;

/// <summary>Immutable synthetic retry result. Not an observed event, payment, or inventory write.</summary>
public sealed record CounterfactualOrderBranch(
    Guid WorkspaceId, Guid BranchId, Guid? ParentBranchId, Guid OrderId,
    int AnchorAttempt, Guid ObservedAnchorEventId, int Attempt, int ReducerVersion,
    FakePaymentMode SimulatedPayment, int AssumedStockBefore, int SimulatedStockAfter,
    SyntheticOrderState SimulatedState, int SimulatedConsumedUnits,
    SyntheticOrderState? ObservedStateAtSameAttempt, int? ObservedConsumedUnitsAtSameAttempt)
{
    public int? ConsumptionDifference => ObservedConsumedUnitsAtSameAttempt is int observed
        ? SimulatedConsumedUnits - observed : null;
    public bool? OutcomeChanged => ObservedStateAtSameAttempt is SyntheticOrderState observed
        ? SimulatedState != observed : null;
}

/// <summary>Registered deterministic synthetic commerce retry simulation. No I/O, clocks,
/// random choices, or external dependency. Stock is explicit hypothetical data, never actual inventory.</summary>
public static class CounterfactualOrderSimulator
{
    public const int Version = 1;

    public static CounterfactualOrderBranch ForkObserved(OrderReplayHistory history, Guid branchId,
        int observedAttempt, FakePaymentMode fakePayment, int assumedAvailableStock)
    {
        ArgumentNullException.ThrowIfNull(history);
        var anchor = history.AtAttempt(observedAttempt);
        if (anchor.State != SyntheticOrderState.Pending || anchor.ConsumedUnits != 0)
            throw new InvalidOperationException("Only a pending observed attempt may be forked.");
        return Simulate(history, branchId, null, anchor.Attempt, anchor.Evidence.EventId,
            anchor.Attempt + 1, fakePayment, assumedAvailableStock);
    }

    // Parent must be from the trusted immutable repository, not a client DTO.
    internal static CounterfactualOrderBranch ForkChild(OrderReplayHistory history, Guid branchId,
        CounterfactualOrderBranch parent, FakePaymentMode fakePayment)
    {
        if (parent.WorkspaceId != history.Order.WorkspaceId || parent.OrderId != history.Order.OrderId ||
            parent.BranchId == Guid.Empty || parent.BranchId == branchId ||
            parent.ReducerVersion != Version || parent.SimulatedState != SyntheticOrderState.Pending ||
            parent.SimulatedConsumedUnits != 0 || parent.Attempt <= parent.AnchorAttempt ||
            history.AtAttempt(parent.AnchorAttempt).Evidence.EventId != parent.ObservedAnchorEventId)
            throw new InvalidOperationException("Invalid registered parent branch.");
        return Simulate(history, branchId, parent.BranchId, parent.AnchorAttempt,
            parent.ObservedAnchorEventId, parent.Attempt + 1, fakePayment, parent.SimulatedStockAfter);
    }

    private static CounterfactualOrderBranch Simulate(OrderReplayHistory history, Guid branchId, Guid? parent,
        int anchorAttempt, Guid anchorEvent, int attempt, FakePaymentMode fakePayment, int assumedStock)
    {
        if (branchId == Guid.Empty || !Enum.IsDefined(fakePayment) ||
            assumedStock is < 0 or > SyntheticCommerce.MaxInitialStock)
            throw new ArgumentException("Invalid bounded synthetic branch input.");
        if (attempt is < 2 or > SyntheticCommerce.MaxAttempts)
            throw new InvalidOperationException("Synthetic retry bound exceeded.");
        var order = history.Order;
        var state = fakePayment == FakePaymentMode.Outage
            ? (attempt == SyntheticCommerce.MaxAttempts ? SyntheticOrderState.Exhausted : SyntheticOrderState.Pending)
            : (assumedStock >= order.Quantity ? SyntheticOrderState.Paid : SyntheticOrderState.SoldOut);
        var consumed = state == SyntheticOrderState.Paid ? order.Quantity : 0;
        var observed = history.Snapshots.Count >= attempt ? history.AtAttempt(attempt) : null;
        return new(order.WorkspaceId, branchId, parent, order.OrderId,
            anchorAttempt, anchorEvent, attempt, Version, fakePayment, assumedStock, assumedStock - consumed,
            state, consumed, observed?.State, observed?.ConsumedUnits);
    }
}
