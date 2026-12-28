using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;

namespace ChronicleGate.Replay;

public sealed record ReplayOrderIdentity(Guid WorkspaceId, Guid OrderId, Guid ProductId, int Quantity);

public sealed record RecordedAttempt(int Number, bool IsRetry, FakePaymentMode Mode,
    SyntheticOrderState Outcome, OutboxEvent Evidence);

// Immutable per-attempt materialization. ConsumedUnits is this order's attributable
// inventory decrement, not total inventory at that point in time.
public sealed record OrderReplaySnapshot(int Attempt, SyntheticOrderState State,
    int ConsumedUnits, OutboxEvent Evidence);

public sealed class OrderReplayHistory
{
    internal OrderReplayHistory(ReplayOrderIdentity order, OrderReplaySnapshot[] snapshots, RecordedAttempt[] attempts)
    {
        Order = order;
        Snapshots = Array.AsReadOnly(snapshots);
        Attempts = Array.AsReadOnly(attempts);
    }

    public ReplayOrderIdentity Order { get; }
    public IReadOnlyList<OrderReplaySnapshot> Snapshots { get; }
    public IReadOnlyList<RecordedAttempt> Attempts { get; }
    public OrderReplaySnapshot Latest => Snapshots[^1];

    public OrderReplaySnapshot AtAttempt(int attempt)
    {
        if (attempt < 1 || attempt > Snapshots.Count)
            throw new ArgumentOutOfRangeException(nameof(attempt), "No observed state at this attempt.");
        return Snapshots[attempt - 1];
    }
}

/// <summary>
/// Deterministic, side-effect-free version-one reducer for recorded synthetic order
/// receipts only. A trusted internal caller must supply workspace-scoped evidence.
/// The receipt captures the inventory reservation outcome; no live payment or stock
/// operation is executed. Attempt ordinal, not chronology, governs replay.
/// </summary>
public static class SyntheticOrderReducer
{
    public const int Version = 1;
    public static OrderReplayHistory Reconstruct(ReplayOrderIdentity order, IReadOnlyList<RecordedAttempt> attempts)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(attempts);
        if (order.WorkspaceId == Guid.Empty || order.OrderId == Guid.Empty || order.ProductId == Guid.Empty ||
            order.Quantity is < 1 or > SyntheticCommerce.MaxQuantity)
            throw new ArgumentException("Invalid synthetic order identity.");
        if (attempts.Count is < 1 or > SyntheticCommerce.MaxAttempts)
            throw new InvalidOperationException("Missing or oversized registered attempt history.");

        var snapshots = new OrderReplaySnapshot[attempts.Count];
        var validatedAttempts = new RecordedAttempt[attempts.Count];
        var seen = new HashSet<Guid>();
        var prior = SyntheticOrderState.Pending;
        var consumed = 0;
        for (var index = 0; index < attempts.Count; index++)
        {
            var step = attempts[index] ?? throw new InvalidOperationException("Missing recorded attempt.");
            var evidence = step.Evidence ?? throw new InvalidOperationException("Missing attempt evidence.");
            var ordinal = index + 1;
            if (prior != SyntheticOrderState.Pending || step.Number != ordinal ||
                step.IsRetry != (ordinal > 1) || !Enum.IsDefined(step.Mode) || !Enum.IsDefined(step.Outcome) ||
                evidence.Kind != OutboxEventKind.StateChanged || evidence.ResourceId != order.OrderId ||
                evidence.EventId == Guid.Empty || !seen.Add(evidence.EventId) ||
                evidence.CorrelationId == Guid.Empty || evidence.CausationId == Guid.Empty ||
                evidence.OccurredAt == default)
                throw new InvalidOperationException("Invalid or conflicting recorded attempt.");

            var allowed = step.Mode == FakePaymentMode.Outage
                ? step.Outcome == (ordinal == SyntheticCommerce.MaxAttempts ? SyntheticOrderState.Exhausted : SyntheticOrderState.Pending)
                : step.Outcome is SyntheticOrderState.Paid or SyntheticOrderState.SoldOut;
            if (!allowed) throw new InvalidOperationException("Recorded outcome does not follow reducer rules.");

            // Paid is terminal; duplicate/redelivery did not persist extra attempts.
            if (step.Outcome == SyntheticOrderState.Paid) consumed = checked(consumed + order.Quantity);
            prior = step.Outcome;
            snapshots[index] = new(ordinal, prior, consumed, evidence);
            validatedAttempts[index] = step;
        }
        return new(order, snapshots, validatedAttempts);
    }
}
