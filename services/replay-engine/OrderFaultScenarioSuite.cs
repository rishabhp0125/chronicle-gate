using ChronicleGate.Demo.Commerce;
using Npgsql;

namespace ChronicleGate.Replay;

// A reusable assertion plan for the complete observed attempt window. Case identifiers
// are opaque; the contract accepts neither arbitrary queries nor executable assertions.
public sealed record OrderFaultExpectation(int Attempt, SyntheticOrderState State,
    int ConsumedUnits, int StockAfter, bool FaultApplied, bool DuplicateIgnored, bool SkippedAfterTerminal);

public sealed record OrderFaultScenarioCase(Guid CaseId, int AssumedInitialStock,
    IReadOnlyList<OrderFaultInjection> Injections, IReadOnlyList<OrderFaultExpectation> ExpectedSteps);

public enum OrderFaultAssertionField
{
    State, ConsumedUnits, StockAfter, FaultApplied, DuplicateIgnored, SkippedAfterTerminal
}

public sealed class OrderFaultStepAssertion
{
    internal OrderFaultStepAssertion(OrderFaultExpectation expected, OrderFaultStep actual)
    {
        Expected = expected;
        Actual = actual;
        var differences = new List<OrderFaultAssertionField>(6);
        if (expected.State != actual.SimulatedState) differences.Add(OrderFaultAssertionField.State);
        if (expected.ConsumedUnits != actual.SimulatedConsumedUnits) differences.Add(OrderFaultAssertionField.ConsumedUnits);
        if (expected.StockAfter != actual.SimulatedStockAfter) differences.Add(OrderFaultAssertionField.StockAfter);
        if (expected.FaultApplied != actual.FaultApplied) differences.Add(OrderFaultAssertionField.FaultApplied);
        if (expected.DuplicateIgnored != actual.DuplicateIgnored) differences.Add(OrderFaultAssertionField.DuplicateIgnored);
        if (expected.SkippedAfterTerminal != actual.SkippedAfterTerminal) differences.Add(OrderFaultAssertionField.SkippedAfterTerminal);
        Differences = differences.AsReadOnly();
    }

    public OrderFaultExpectation Expected { get; }
    public OrderFaultStep Actual { get; }
    public IReadOnlyList<OrderFaultAssertionField> Differences { get; }
    public bool Passed => Differences.Count == 0;
}

public sealed class OrderFaultScenarioResult
{
    internal OrderFaultScenarioResult(Guid caseId, int assumedInitialStock, OrderFaultStepAssertion[] assertions)
    {
        CaseId = caseId;
        AssumedInitialStock = assumedInitialStock;
        Assertions = Array.AsReadOnly(assertions);
    }

    public Guid CaseId { get; }
    public int AssumedInitialStock { get; }
    public IReadOnlyList<OrderFaultStepAssertion> Assertions { get; }
    public bool Passed => Assertions.All(x => x.Passed);
}

public sealed class OrderFaultSuiteResult
{
    internal OrderFaultSuiteResult(ReplayOrderIdentity order, OrderFaultScenarioResult[] cases)
    {
        Order = order;
        Cases = Array.AsReadOnly(cases);
    }

    public ReplayOrderIdentity Order { get; }
    public int SuiteVersion => OrderFaultScenarioRunner.Version;
    public int SimulatorVersion => SyntheticOrderFaultSimulator.Version;
    public int ReducerVersion => CounterfactualOrderSimulator.Version;
    public IReadOnlyList<OrderFaultScenarioResult> Cases { get; }
    public bool Passed => Cases.All(x => x.Passed);
}

/// <summary>
/// Evaluates up to eight declarative cases over one authorized registered history.
/// Expectations are supplied independently of execution, not generated from actual results.
/// Every step is checked; valid assertion mismatches fail the case rather than abort the suite.
/// Invalid plans throw and never produce an ambiguous partial or vacuously passing result.
/// No time, randomness, external effects, persisted test definitions, or policy activation.
/// </summary>
public static class OrderFaultScenarioRunner
{
    public const int Version = 1;
    public const int MaxCases = 8;

    public static OrderFaultSuiteResult Run(Guid authorizedWorkspaceId, OrderReplayHistory history,
        IReadOnlyList<OrderFaultScenarioCase> cases)
    {
        ArgumentNullException.ThrowIfNull(history);
        if (authorizedWorkspaceId == Guid.Empty || history.Order.WorkspaceId != authorizedWorkspaceId)
            throw new ArgumentException("History must belong to the authorized workspace.", nameof(authorizedWorkspaceId));
        ValidateCaseCount(cases);
        var count = history.Attempts.Count;
        var plans = new OrderFaultScenarioCase[cases.Count];
        var ids = new HashSet<Guid>();
        for (var i = 0; i < plans.Length; i++)
        {
            var plan = cases[i];
            if (plan is null || plan.CaseId == Guid.Empty || !ids.Add(plan.CaseId) ||
                plan.AssumedInitialStock is < 0 or > SyntheticCommerce.MaxInitialStock ||
                plan.Injections is null || plan.Injections.Count < 1 || plan.Injections.Count > count ||
                plan.ExpectedSteps is null || plan.ExpectedSteps.Count != count)
                throw new ArgumentException("Invalid or duplicate case; require assertions for every observed attempt.", nameof(cases));
            var injections = new OrderFaultInjection[plan.Injections.Count];
            var attempts = new HashSet<int>();
            for (var j = 0; j < injections.Length; j++)
            {
                var fault = plan.Injections[j];
                if (fault is null || fault.Attempt < 1 || fault.Attempt > count ||
                    !attempts.Add(fault.Attempt) || fault.Kind is not (SyntheticOrderFaultKind.PaymentOutage or
                        SyntheticOrderFaultKind.PaymentRecovery or SyntheticOrderFaultKind.DuplicateEvent))
                    throw new ArgumentException("Only one supported fault per observed attempt is allowed.", nameof(cases));
                injections[j] = fault;
            }
            var expected = new OrderFaultExpectation[count];
            for (var j = 0; j < expected.Length; j++)
            {
                var assertion = plan.ExpectedSteps[j];
                if (assertion is null || assertion.Attempt != j + 1 || !Enum.IsDefined(assertion.State) ||
                    assertion.ConsumedUnits is < 0 or > SyntheticCommerce.MaxQuantity ||
                    assertion.StockAfter is < 0 or > SyntheticCommerce.MaxInitialStock)
                    throw new ArgumentException("Invalid expected attempt or bounded assertion value.", nameof(cases));
                expected[j] = assertion;
            }
            plans[i] = new(plan.CaseId, plan.AssumedInitialStock, injections, expected);
        }

        var results = new OrderFaultScenarioResult[plans.Length];
        for (var i = 0; i < plans.Length; i++)
        {
            var plan = plans[i];
            var result = SyntheticOrderFaultSimulator.Run(history, plan.AssumedInitialStock, plan.Injections);
            var assertions = new OrderFaultStepAssertion[count];
            for (var j = 0; j < count; j++)
                assertions[j] = new(plan.ExpectedSteps[j], result.Steps[j]);
            results[i] = new(plan.CaseId, plan.AssumedInitialStock, assertions);
        }
        return new(history.Order, results);
    }

    internal static void ValidateCaseCount(IReadOnlyList<OrderFaultScenarioCase> cases)
    {
        ArgumentNullException.ThrowIfNull(cases);
        if (cases.Count is < 1 or > MaxCases)
            throw new ArgumentException("Require between one and eight registered cases.", nameof(cases));
    }
}

/// <summary>Trusted caller supplies an authorized workspace. The entire suite shares one
/// consistent, read-only evidence snapshot. Missing/out-of-scope history returns no result.
/// Caller remains responsible for authentication, authorization, and request quotas.</summary>
public sealed class RegisteredOrderFaultScenarioRunner(Guid authorizedWorkspaceId, NpgsqlDataSource source)
{
    private readonly OrderHistoryRepository history = new(authorizedWorkspaceId, source);

    public async Task<OrderFaultSuiteResult?> RunAsync(Guid orderId,
        IReadOnlyList<OrderFaultScenarioCase> cases, CancellationToken ct = default)
    {
        OrderFaultScenarioRunner.ValidateCaseCount(cases);
        var observed = await history.ReadAsync(orderId, ct);
        ct.ThrowIfCancellationRequested();
        return observed is null ? null : OrderFaultScenarioRunner.Run(authorizedWorkspaceId, observed, cases);
    }
}
