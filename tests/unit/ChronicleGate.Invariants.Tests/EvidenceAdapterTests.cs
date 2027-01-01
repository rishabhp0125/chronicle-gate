using ChronicleGate.Demo.Commerce;
using ChronicleGate.Invariants;
using ChronicleGate.Invariants.Evidence;
using ChronicleGate.Outbox;
using ChronicleGate.Policy;
using ChronicleGate.Replay;
using Xunit;
using static ChronicleGate.Tests.TraceBuilder;

namespace ChronicleGate.Tests;

public sealed class EvidenceAdapterTests
{
    private static OrderReplayHistory History(int quantity = 2)
    {
        var order = new ReplayOrderIdentity(Workspace, Order, Ref(3), quantity);
        RecordedAttempt Step(int n, FakePaymentMode mode, SyntheticOrderState outcome) => new(n, n > 1, mode, outcome,
            new OutboxEvent(Ref(100 + n), OutboxEventKind.StateChanged, Order, Ref(9), null, Start.AddSeconds(n)));
        return SyntheticOrderReducer.Reconstruct(order, [Step(1, FakePaymentMode.Outage, SyntheticOrderState.Pending),
            Step(2, FakePaymentMode.Available, SyntheticOrderState.Paid)]);
    }

    private static readonly InvariantRule[] OrderRules =
    [
        new StateTransitionRule("order-lifecycle", InvariantSeverity.Hard, OrderReplayEvidence.AttemptEvent, OrderReplayEvidence.State,
            null, "pending", [new("pending", "pending"), new("pending", "paid"), new("pending", "sold-out"), new("pending", "exhausted")]),
        new FieldBoundRule("never-over-consume", InvariantSeverity.Hard, OrderReplayEvidence.AttemptEvent,
            OrderReplayEvidence.ConsumedUnits, NumericComparison.AtMost, NumericOperand.OfField(OrderReplayEvidence.OrderedUnits)),
        new UniquenessRule("attempt-once", InvariantSeverity.Hard, OrderReplayEvidence.AttemptEvent, [OrderReplayEvidence.Attempt], UniquenessScope.Subject)
    ];

    [Fact]
    public void ExistingReplayHistoryAndSandboxResultsAreVerifiedUnchanged()
    {
        var history = History();
        var observed = InvariantVerifier.Verify(Workspace, Check.Set(OrderRules),
            OrderReplayEvidence.FromHistory(Workspace, history, EvidenceCompleteness.Complete));
        Assert.Equal(InvariantOutcome.Pass, observed.Outcome);
        Assert.Equal(EvidenceProvenance.Observed, observed.Provenance);
        Assert.Equal(InvariantOutcome.Inconclusive, InvariantVerifier.Verify(Workspace, Check.Set(OrderRules),
            OrderReplayEvidence.FromHistory(Workspace, history, EvidenceCompleteness.Partial)).Outcome);

        var soldOut = OrderReplayEvidence.FromSandbox(Workspace, SyntheticOrderSandboxReplay.Full(history, 0));
        Assert.Equal(EvidenceProvenance.Simulated, soldOut.Provenance);
        Assert.Equal(InvariantOutcome.Pass, InvariantVerifier.Verify(Workspace, Check.Set(OrderRules), soldOut).Outcome);
        // A business rule that the same registered replay breaks when stock is missing.
        var mustSell = new MembershipRule("never-sold-out", InvariantSeverity.Hard, OrderReplayEvidence.AttemptEvent,
            OrderReplayEvidence.State, MembershipMode.NoneOf, ["sold-out"]);
        Assert.Equal(Ref(102), Assert.Single(Check.One(mustSell, soldOut).Violations).TriggerEventId);
        Assert.Equal(InvariantOutcome.Pass, Check.One(mustSell, OrderReplayEvidence.FromSandbox(Workspace,
            SyntheticOrderSandboxReplay.Full(history, 2))).Outcome);
        Assert.Equal(EvidenceCompleteness.Partial, OrderReplayEvidence.FromSandbox(Workspace,
            SyntheticOrderSandboxReplay.Selective(history, 1, 2, 5)).Completeness);

        Assert.Throws<ArgumentException>(() => OrderReplayEvidence.FromHistory(Foreign, history, EvidenceCompleteness.Complete));
        Assert.Throws<ArgumentException>(() => OrderReplayEvidence.FromSandbox(Foreign, SyntheticOrderSandboxReplay.Full(history, 1)));
    }

    [Fact]
    public void EveryOrderStateHasASymbol() =>
        Assert.All(Enum.GetValues<SyntheticOrderState>(), x => Assert.NotEmpty(OrderReplayEvidence.Symbol(x)));

    [Theory]
    [InlineData(true, InvariantOutcome.Fail)]
    [InlineData(false, InvariantOutcome.Pass)]
    public void RealPolicyDecisionDisclosuresAreCheckedWithoutValues(bool permissive, InvariantOutcome expected)
    {
        string[] visible = permissive ? ["name", "email", "internal-note"] : ["name", "email"];
        var policy = new PolicyVersion(Workspace, Ref(20), Ref(21), [new PolicyRule(Ref(22), RuleEffect.Allow, "customer", "read",
            "agent", "support", RowScope.Workspace, visible, ["email"])]);
        var context = new TrustedPolicyContext(Workspace, Agent, true, "customer", "read", "support", ["agent"]);
        var row = new TrustedPolicyRow(Workspace, null, "customer", new Dictionary<string, string?>
            { ["name"] = "Fictional Customer", ["email"] = "fictional@example.invalid", ["internal-note"] = "FICTIONAL-RESTRICTED" });
        var events = PolicyDecisionEvidence.Describe(context, row, PolicyEvaluator.Evaluate(policy, context, row), Ref(30))
            .Select((e, i) => new EvidenceEvent(Ref(40 + i), Workspace, i, e.Type, e.SubjectId, e.ActorId, null, e.Fields));
        var trace = new EvidenceTrace(Workspace, events, EvidenceCompleteness.Complete, EvidenceOrdering.RecordedSequence,
            EvidenceProvenance.Simulated, policy.VersionId);
        var json = trace.ToCanonicalJson();
        Assert.DoesNotContain("Fictional", json, StringComparison.OrdinalIgnoreCase);
        var hidden = new MembershipRule("no-internal-note", InvariantSeverity.Hard, PolicyDecisionEvidence.DisclosureEvent,
            PolicyDecisionEvidence.Field, MembershipMode.NoneOf, ["internal-note"]);
        Assert.Equal(expected, Check.One(hidden, trace).Outcome);
        Assert.Equal(InvariantOutcome.Pass, Check.One(new TenantBoundaryRule("tenant", InvariantSeverity.Hard,
            [new(PolicyDecisionEvidence.DecisionEvent, PolicyDecisionEvidence.RowWorkspace)]), trace).Outcome);
    }

    [Fact]
    public void MaskingIsNeverClaimedFromTheDisplayedValue()
    {
        var policy = new PolicyVersion(Workspace, Ref(20), Ref(21), [new PolicyRule(Ref(22), RuleEffect.Allow, "customer", "read",
            "agent", "support", RowScope.Workspace, ["masked", "literal", "plain", "empty"], ["masked"])]);
        var context = new TrustedPolicyContext(Workspace, Agent, true, "customer", "read", "support", ["agent"]);
        var row = new TrustedPolicyRow(Workspace, null, "customer", new Dictionary<string, string?>
            { ["masked"] = "raw-secret", ["literal"] = PolicyEvaluator.Mask, ["plain"] = "visible-raw", ["empty"] = null });
        var decision = PolicyEvaluator.Evaluate(policy, context, row);
        Assert.Equal(decision.Fields["masked"], decision.Fields["literal"]); // Indistinguishable in the decision.
        var events = PolicyDecisionEvidence.Describe(context, row, decision, Ref(30)).Select((e, i) =>
            new EvidenceEvent(Ref(40 + i), Workspace, i, e.Type, e.SubjectId, e.ActorId, null, e.Fields)).ToArray();
        EvidenceValue Masked(string field) => events.Single(x => x.Fields.TryGetValue(PolicyDecisionEvidence.Field, out var v) &&
            v == Sym(field)).Fields[PolicyDecisionEvidence.Masked];
        Assert.Equal(new EvidenceValue.Unknown(), Masked("masked"));
        Assert.Equal(new EvidenceValue.Unknown(), Masked("literal"));
        Assert.Equal(new EvidenceValue.Flag(false), Masked("plain"));
        Assert.Equal(new EvidenceValue.Flag(false), Masked("empty"));
        var json = new EvidenceTrace(Workspace, events, EvidenceCompleteness.Complete, EvidenceOrdering.RecordedSequence,
            EvidenceProvenance.Simulated).ToCanonicalJson();
        foreach (var raw in new[] { "raw-secret", "visible-raw", PolicyEvaluator.Mask }) Assert.DoesNotContain(raw, json);
    }

    [Fact]
    public void DeniedForeignRowIsRecordedAsACrossTenantAttempt()
    {
        var policy = new PolicyVersion(Workspace, Ref(20), Ref(21), []);
        var context = new TrustedPolicyContext(Workspace, Agent, true, "customer", "read", "support", ["agent"]);
        var row = new TrustedPolicyRow(Foreign, null, "customer", new Dictionary<string, string?>());
        var decision = PolicyEvaluator.Evaluate(policy, context, row);
        Assert.Equal(DecisionReason.TenantMismatch, decision.Reason);
        var e = Assert.Single(PolicyDecisionEvidence.Describe(context, row, decision, Ref(30)));
        var trace = new EvidenceTrace(Workspace, [new(Ref(40), Workspace, 1, e.Type, e.SubjectId, e.ActorId, null, e.Fields)],
            EvidenceCompleteness.Complete, EvidenceOrdering.RecordedSequence, EvidenceProvenance.Simulated);
        Assert.Equal(ViolationCode.ForeignResourceReference, Assert.Single(Check.One(new TenantBoundaryRule("tenant", InvariantSeverity.Hard,
            [new(PolicyDecisionEvidence.DecisionEvent, PolicyDecisionEvidence.RowWorkspace)]), trace).Violations).Code);
    }
}
