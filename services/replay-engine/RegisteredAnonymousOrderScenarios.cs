using System.Security.Cryptography;
using System.Text;
using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;

namespace ChronicleGate.Replay;

public sealed record AnonymousOrderScenarioObservation(string Step, string State, int ConsumedUnits,
    int StockAfter, bool DuplicateIgnored, bool FaultApplied, bool SkippedAfterTerminal);
public sealed record AnonymousOrderScenarioCheck(string Name, bool Passed);
public sealed record AnonymousOrderScenarioResult(Guid RunId, string Scenario,
    IReadOnlyList<AnonymousOrderScenarioObservation> Observations, IReadOnlyList<AnonymousOrderScenarioCheck> Checks)
{
    public string Evidence => "synthetic-fixture";
    public bool Passed => Checks.Count > 0 && Checks.All(check => check.Passed);
}

/// <summary>Closed disposable synthetic fixture evaluated via the registered reducer and fault runner.
/// No persisted history, database, external effects or raw tenant/receipt identifiers in the response.
/// The trusted caller must authorize the workspace and enforce session and action limits.</summary>
public static class RegisteredAnonymousOrderScenarios
{
    public const string DuplicateOrder = "duplicate-order";
    public const string PaymentOutage = "payment-outage";

    public static AnonymousOrderScenarioResult Run(Guid workspace, Guid runId, string slug)
    {
        if (workspace == Guid.Empty || runId == Guid.Empty)
            throw new ArgumentException("Authorized workspace and run identity required.");
        if (slug is not (DuplicateOrder or PaymentOutage))
            throw new ArgumentException("Unknown registered order scenario.", nameof(slug));

        const int quantity = 2;
        const int initialStock = 5;
        Guid Id(string label) => new(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"chronicle-gate:anonymous-order-fixture:v1:{workspace:N}:{runId:N}:{slug}:{label}")).AsSpan(0, 16));
        var order = new ReplayOrderIdentity(workspace, Id("order"), Id("product"), quantity);
        var correlation = Id("correlation");
        var fixtureTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        RecordedAttempt Attempt(int number, FakePaymentMode mode, SyntheticOrderState state, string eventLabel) =>
            new(number, number > 1, mode, state, new(Id(eventLabel), OutboxEventKind.StateChanged,
                order.OrderId, correlation, null, fixtureTime));

        var baseline = SyntheticOrderReducer.Reconstruct(order, [
            Attempt(1, FakePaymentMode.Outage, SyntheticOrderState.Pending, "attempt-1"),
            Attempt(2, FakePaymentMode.Outage, SyntheticOrderState.Pending, "attempt-2"),
            Attempt(3, FakePaymentMode.Available, SyntheticOrderState.Paid, "attempt-3")
        ]);
        // Expected steps are declared independently of simulated outputs.
        var duplicate = slug == DuplicateOrder;
        OrderFaultScenarioCase scenario = duplicate
            ? new(Id("case"), initialStock,
                [new(1, SyntheticOrderFaultKind.DuplicateEvent), new(3, SyntheticOrderFaultKind.DuplicateEvent)], [
                    new(1, SyntheticOrderState.Pending, 0, 5, true, true, false),
                    new(2, SyntheticOrderState.Pending, 0, 5, false, false, false),
                    new(3, SyntheticOrderState.Paid, 2, 3, true, true, false)
                ])
            : new(Id("case"), initialStock, [new(3, SyntheticOrderFaultKind.PaymentOutage)], [
                    new(1, SyntheticOrderState.Pending, 0, 5, false, false, false),
                    new(2, SyntheticOrderState.Pending, 0, 5, false, false, false),
                    new(3, SyntheticOrderState.Exhausted, 0, 5, true, false, false)
                ]);

        var result = OrderFaultScenarioRunner.Run(workspace, baseline, [scenario]).Cases[0];
        var steps = result.Assertions.Select(assertion => assertion.Actual).ToArray();
        var latest = steps[^1];
        var observations = steps.Select(step => new AnonymousOrderScenarioObservation(
            FormattableString.Invariant($"attempt-{step.Attempt}"), step.SimulatedState.ToString(),
            step.SimulatedConsumedUnits, step.SimulatedStockAfter, step.DuplicateIgnored, step.FaultApplied,
            step.SkippedAfterTerminal)).ToArray();
        var checks = result.Assertions.Select(assertion => new AnonymousOrderScenarioCheck(
            FormattableString.Invariant($"attempt-{assertion.Actual.Attempt}-matches-expected"), assertion.Passed)).ToList();
        void Check(string name, bool passed) => checks.Add(new(name, passed));
        Check("fixture-baseline-recovers-on-third-attempt", baseline.Snapshots.Count == 3 &&
            baseline.Latest.State == SyntheticOrderState.Paid && baseline.Latest.ConsumedUnits == quantity);
        Check("stock-conserved", steps.All(step =>
            step.SimulatedConsumedUnits >= 0 && step.SimulatedStockAfter >= 0 &&
            step.SimulatedConsumedUnits + step.SimulatedStockAfter == initialStock));
        Check("no-extra-attempts", steps.Length == baseline.Snapshots.Count);
        if (duplicate)
        {
            Check("duplicate-deliveries-ignored", steps[0].DuplicateIgnored && latest.DuplicateIgnored &&
                steps[0].FaultApplied && latest.FaultApplied);
            Check("inventory-consumed-once", latest.SimulatedState == SyntheticOrderState.Paid &&
                latest.SimulatedConsumedUnits == quantity && latest.SimulatedStockAfter == initialStock - quantity);
            Check("baseline-state-preserved", steps.All(step => !step.OutcomeChanged && step.ConsumptionDifference == 0));
        }
        else
        {
            Check("pending-retries-consume-no-stock", steps.Take(2).All(step =>
                step.SimulatedState == SyntheticOrderState.Pending && step.SimulatedConsumedUnits == 0));
            Check("extended-outage-exhausts-attempts", latest.FaultApplied &&
                latest.SimulatedState == SyntheticOrderState.Exhausted && latest.SimulatedConsumedUnits == 0);
            Check("outage-differs-from-fixture-recovery", latest.OutcomeChanged &&
                latest.ConsumptionDifference == -quantity);
        }
        return new(runId, slug, Array.AsReadOnly(observations), checks.AsReadOnly());
    }
}
