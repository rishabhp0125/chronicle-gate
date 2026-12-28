using ChronicleGate.Demo.Commerce;
using Npgsql;

namespace ChronicleGate.Replay;

public enum SandboxReplayMode { Full, Selective }

// All stock values are explicit simulation assumptions. The observed side describes
// only this order's recorded outcome and attributable units, not total shared stock.
public sealed record SandboxReplayStep(
    int Attempt, Guid ObservedEventId, DateTimeOffset RecordedOccurredAt,
    FakePaymentMode ReplayedPaymentMode, int AssumedStockBefore, int SimulatedStockAfter,
    SyntheticOrderState SimulatedState, int SimulatedConsumedUnits,
    SyntheticOrderState ObservedState, int ObservedConsumedUnits)
{
    public bool OutcomeChanged => SimulatedState != ObservedState;
    public int ConsumptionDifference => SimulatedConsumedUnits - ObservedConsumedUnits;
}

public sealed class SandboxOrderReplay
{
    internal SandboxOrderReplay(ReplayOrderIdentity order, SandboxReplayMode mode, int? anchorAttempt,
        Guid? anchorEventId, int assumedStock, SandboxReplayStep[] steps)
    {
        Order = order;
        Mode = mode;
        AnchorAttempt = anchorAttempt;
        ObservedAnchorEventId = anchorEventId;
        AssumedInitialStock = assumedStock;
        Steps = Array.AsReadOnly(steps);
    }

    public ReplayOrderIdentity Order { get; }
    public SandboxReplayMode Mode { get; }
    public int ReducerVersion => CounterfactualOrderSimulator.Version;
    public int? AnchorAttempt { get; }
    public Guid? ObservedAnchorEventId { get; }
    public int AssumedInitialStock { get; }
    public IReadOnlyList<SandboxReplayStep> Steps { get; }
    public SandboxReplayStep Latest => Steps[^1];
}

// Only the registered fake order retry transition. Shared by counterfactual and
// full/selective modes so their payment and inventory rules cannot drift apart.
internal static class SyntheticOrderSandboxTransition
{
    internal static (SyntheticOrderState State, int ConsumedUnits, int StockAfter) Apply(
        int attempt, int quantity, FakePaymentMode payment, int stock)
    {
        if (attempt is < 1 or > SyntheticCommerce.MaxAttempts ||
            quantity is < 1 or > SyntheticCommerce.MaxQuantity ||
            stock is < 0 or > SyntheticCommerce.MaxInitialStock || !Enum.IsDefined(payment))
            throw new ArgumentException("Invalid registered sandbox transition.");
        var state = payment == FakePaymentMode.Outage
            ? (attempt == SyntheticCommerce.MaxAttempts ? SyntheticOrderState.Exhausted : SyntheticOrderState.Pending)
            : (stock >= quantity ? SyntheticOrderState.Paid : SyntheticOrderState.SoldOut);
        var consumed = state == SyntheticOrderState.Paid ? quantity : 0;
        return (state, consumed, stock - consumed);
    }
}

/// <summary>Deterministic simulation of already recorded fake payment inputs. Pure,
/// bounded and isolated; no clock, random choice, live stock query, outbox or payment.
/// The selected window is contiguous and anchored in verified observed history.</summary>
public static class SyntheticOrderSandboxReplay
{
    public static SandboxOrderReplay Full(OrderReplayHistory history, int assumedInitialStock)
    {
        ArgumentNullException.ThrowIfNull(history);
        return Run(history, SandboxReplayMode.Full, null, history.Snapshots.Count, assumedInitialStock);
    }

    public static SandboxOrderReplay Selective(OrderReplayHistory history, int anchorAttempt,
        int throughAttempt, int assumedStockAtAnchor)
    {
        ArgumentNullException.ThrowIfNull(history);
        if (anchorAttempt < 1 || throughAttempt <= anchorAttempt || throughAttempt > history.Snapshots.Count)
            throw new ArgumentOutOfRangeException(nameof(throughAttempt), "Select a non-empty observed window after a valid anchor.");
        return Run(history, SandboxReplayMode.Selective, anchorAttempt, throughAttempt, assumedStockAtAnchor);
    }

    private static SandboxOrderReplay Run(OrderReplayHistory history, SandboxReplayMode mode,
        int? anchorAttempt, int throughAttempt, int assumedStock)
    {
        if (assumedStock is < 0 or > SyntheticCommerce.MaxInitialStock)
            throw new ArgumentOutOfRangeException(nameof(assumedStock));
        var anchor = anchorAttempt is int n ? history.AtAttempt(n) : null;
        if (anchor is not null && (anchor.State != SyntheticOrderState.Pending || anchor.ConsumedUnits != 0))
            throw new InvalidOperationException("Selective replay requires a pending, unconsumed observed anchor.");
        var prior = anchor?.State ?? SyntheticOrderState.Pending;
        var stock = assumedStock;
        int start = (anchorAttempt ?? 0) + 1;
        var steps = new SandboxReplayStep[throughAttempt - start + 1];
        for (int number = start; number <= throughAttempt; number++)
        {
            if (prior != SyntheticOrderState.Pending)
                throw new InvalidOperationException("Registered replay cannot continue after a terminal result.");
            var observed = history.AtAttempt(number);
            var input = history.Attempts[number - 1];
            var transition = SyntheticOrderSandboxTransition.Apply(number, history.Order.Quantity, input.Mode, stock);
            steps[number - start] = new(number, observed.Evidence.EventId, observed.Evidence.OccurredAt,
                input.Mode, stock, transition.StockAfter, transition.State, transition.ConsumedUnits,
                observed.State, observed.ConsumedUnits);
            stock = transition.StockAfter;
            prior = transition.State;
        }
        return new(history.Order, mode, anchorAttempt, anchor?.Evidence.EventId, assumedStock, steps);
    }
}

/// <summary>Trusted workspace-scoped entry point. Authorization and quotas are caller
/// responsibilities; the underlying repository reads consistent committed evidence only.</summary>
public sealed class RegisteredOrderReplay(Guid authorizedWorkspaceId, NpgsqlDataSource source)
{
    private readonly OrderHistoryRepository history = new(authorizedWorkspaceId, source);

    public async Task<SandboxOrderReplay?> FullAsync(Guid orderId, int assumedInitialStock, CancellationToken ct = default)
    {
        var observed = await history.ReadAsync(orderId, ct);
        return observed is null ? null : SyntheticOrderSandboxReplay.Full(observed, assumedInitialStock);
    }

    public async Task<SandboxOrderReplay?> SelectiveAsync(Guid orderId, int anchorAttempt,
        int throughAttempt, int assumedStockAtAnchor, CancellationToken ct = default)
    {
        var observed = await history.ReadAsync(orderId, ct);
        return observed is null ? null : SyntheticOrderSandboxReplay.Selective(observed, anchorAttempt, throughAttempt, assumedStockAtAnchor);
    }
}
