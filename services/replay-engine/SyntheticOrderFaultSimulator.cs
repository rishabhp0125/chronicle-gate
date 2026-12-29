using ChronicleGate.Demo.Commerce;
using Npgsql;

namespace ChronicleGate.Replay;

// Registration is closed: only the first three kinds have modelled semantics.
public enum SyntheticOrderFaultKind
{
    PaymentOutage, PaymentRecovery, DuplicateEvent,
    Delay, Timeout, DroppedEvent, MisorderedEvent, InvalidSchema, DownstreamFailure, PolicyConflict
}

public sealed record OrderFaultInjection(int Attempt, SyntheticOrderFaultKind Kind);

public sealed record OrderFaultStep(
    int Attempt, Guid ObservedEventId, DateTimeOffset RecordedOccurredAt,
    FakePaymentMode ObservedPaymentMode, SyntheticOrderState ObservedState, int ObservedConsumedUnits,
    OrderFaultInjection? PlannedFault, bool FaultApplied, bool SkippedAfterTerminal, bool DuplicateIgnored,
    FakePaymentMode? SimulatedPaymentMode, SyntheticOrderState SimulatedState, int SimulatedConsumedUnits,
    int AssumedStockBefore, int SimulatedStockAfter)
{
    public bool OutcomeChanged => ObservedState != SimulatedState;
    public int ConsumptionDifference => SimulatedConsumedUnits - ObservedConsumedUnits;
}

public sealed class OrderFaultSimulation
{
    internal OrderFaultSimulation(ReplayOrderIdentity order, int assumedInitialStock, OrderFaultStep[] steps)
    {
        Order = order;
        AssumedInitialStock = assumedInitialStock;
        Steps = Array.AsReadOnly(steps);
    }

    public ReplayOrderIdentity Order { get; }
    public int SimulatorVersion => SyntheticOrderFaultSimulator.Version;
    public int ReducerVersion => CounterfactualOrderSimulator.Version;
    public int AssumedInitialStock { get; }
    public IReadOnlyList<OrderFaultStep> Steps { get; }
    public OrderFaultStep Latest => Steps[^1];
}

/// <summary>
/// A closed deterministic simulation of fault injections into this order's observed
/// attempt window only. No live payment/inventory, I/O, clock, event publishing or
/// arbitrary targets. An early terminal state stops execution but retains observed
/// rows for comparison; no missing future attempts are invented.
/// </summary>
public static class SyntheticOrderFaultSimulator
{
    public const int Version = 1;

    public static OrderFaultSimulation Run(OrderReplayHistory history, int assumedInitialStock,
        IReadOnlyList<OrderFaultInjection> injections)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(injections);
        if (assumedInitialStock is < 0 or > SyntheticCommerce.MaxInitialStock)
            throw new ArgumentOutOfRangeException(nameof(assumedInitialStock));
        if (injections.Count < 1 || injections.Count > history.Attempts.Count)
            throw new ArgumentException("Require one to the number of observed attempts in registered injections.", nameof(injections));

        var plan = new Dictionary<int, OrderFaultInjection>(injections.Count);
        foreach (var injection in injections)
        {
            if (injection is null || injection.Attempt < 1 || injection.Attempt > history.Attempts.Count)
                throw new ArgumentException("Fault attempt must refer to the observed window.", nameof(injections));
            if (injection.Kind is not (SyntheticOrderFaultKind.PaymentOutage or
                SyntheticOrderFaultKind.PaymentRecovery or SyntheticOrderFaultKind.DuplicateEvent))
                throw new ArgumentException("Unsupported fault kind for registered synthetic order.", nameof(injections));
            if (!plan.TryAdd(injection.Attempt, injection))
                throw new ArgumentException("Only one fault per observed attempt is registered.", nameof(injections));
        }

        var state = SyntheticOrderState.Pending;
        var stock = assumedInitialStock;
        var consumed = 0;
        var steps = new OrderFaultStep[history.Attempts.Count];
        var processedEvents = new HashSet<Guid>();
        bool Deliver(RecordedAttempt input, FakePaymentMode mode)
        {
            // Deduplicate by the registered receipt identity before applying a transition.
            if (!processedEvents.Add(input.Evidence.EventId)) return false;
            var transition = SyntheticOrderSandboxTransition.Apply(input.Number, history.Order.Quantity, mode, stock);
            state = transition.State;
            stock = transition.StockAfter;
            consumed += transition.ConsumedUnits;
            return true;
        }
        foreach (var observed in history.Snapshots)
        {
            var input = history.Attempts[observed.Attempt - 1];
            plan.TryGetValue(observed.Attempt, out var fault);
            var skipped = state != SyntheticOrderState.Pending;
            int before = stock;
            FakePaymentMode? simulatedMode = null;
            bool duplicateIgnored = false;
            if (!skipped)
            {
                var mode = fault?.Kind switch
                {
                    SyntheticOrderFaultKind.PaymentOutage => FakePaymentMode.Outage,
                    SyntheticOrderFaultKind.PaymentRecovery => FakePaymentMode.Available,
                    _ => input.Mode
                };
                simulatedMode = mode;
                if (!Deliver(input, mode))
                    throw new InvalidOperationException("Conflicting observed receipt identity.");
                if (fault?.Kind == SyntheticOrderFaultKind.DuplicateEvent)
                    duplicateIgnored = !Deliver(input, mode);
            }
            steps[observed.Attempt - 1] = new(observed.Attempt, observed.Evidence.EventId,
                observed.Evidence.OccurredAt, input.Mode, observed.State, observed.ConsumedUnits,
                fault, !skipped && fault is not null, skipped, duplicateIgnored, simulatedMode,
                state, consumed, before, stock);
        }
        return new(history.Order, assumedInitialStock, steps);
    }
}

/// <summary>Trusted workspace-scoped entry point. Authorization and quotas belong
/// to the caller. The historical observer opens read-only consistent transactions.</summary>
public sealed class RegisteredOrderFaultSimulator(Guid authorizedWorkspaceId, NpgsqlDataSource source)
{
    private readonly OrderHistoryRepository history = new(authorizedWorkspaceId, source);

    public async Task<OrderFaultSimulation?> RunAsync(Guid orderId, int assumedInitialStock,
        IReadOnlyList<OrderFaultInjection> injections, CancellationToken ct = default)
    {
        var observed = await history.ReadAsync(orderId, ct);
        return observed is null ? null : SyntheticOrderFaultSimulator.Run(observed, assumedInitialStock, injections);
    }
}
