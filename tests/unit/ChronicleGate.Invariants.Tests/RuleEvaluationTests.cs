using ChronicleGate.Invariants;
using Xunit;
using static ChronicleGate.Tests.TraceBuilder;

namespace ChronicleGate.Tests;

public sealed class RuleEvaluationTests
{
    private const InvariantSeverity Hard = InvariantSeverity.Hard;

    [Theory]
    [InlineData(10_000, InvariantOutcome.Pass)]
    [InlineData(10_001, InvariantOutcome.Fail)]
    public void RefundTotalMayReachButNotExceedCapture(long second, InvariantOutcome expected)
    {
        var result = Check.One(Check.RefundCap(), new TraceBuilder().Capture(15_000).Refund(5_000).Refund(second, 2).Build());
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(2, result.ApplicableEvents);
        if (expected == InvariantOutcome.Pass) { Assert.Empty(result.Violations); return; }
        var violation = Assert.Single(result.Violations);
        Assert.Equal(ViolationCode.AggregateExceeded, violation.Code);
        Assert.Equal(new Quantity(15_001, "USD"), violation.Observed);
        Assert.Equal(new Quantity(15_000, "USD"), violation.Bound);
    }

    [Fact]
    public void RefundBeforeCaptureFailsEveryPrefixButNotFinalTotals()
    {
        var trace = new TraceBuilder().Refund(100).Capture(100).Build();
        Assert.Equal(InvariantOutcome.Fail, Check.One(Check.RefundCap(), trace).Outcome);
        Assert.Equal(InvariantOutcome.Pass, Check.One(Check.RefundCap(AggregateScope.Final), trace).Outcome);
    }

    [Fact]
    public void AggregateIsExactAtTheIntegerLimit()
    {
        var trace = new TraceBuilder().Capture(long.MaxValue).Refund(long.MaxValue).Refund(long.MaxValue, 2).Build();
        var violation = Assert.Single(Check.One(Check.RefundCap(), trace).Violations);
        Assert.Equal((Int128)long.MaxValue * 2, violation.Observed!.Value.Value); // No overflow or wraparound.
    }

    [Fact]
    public void AggregateGapsAreInconclusiveUnlessTheKnownTotalAlreadyExceeds()
    {
        TraceBuilder Base() => new TraceBuilder().Capture(100);
        void Expect(InvariantOutcome outcome, UncertaintyReason reason, TraceBuilder t)
        {
            var result = Check.One(Check.RefundCap(), t.Build());
            Assert.Equal(outcome, result.Outcome);
            Assert.Contains(result.Uncertainties, x => x.Reason == reason);
        }
        Expect(InvariantOutcome.Inconclusive, UncertaintyReason.MissingField, Base().Add("refunded"));
        Expect(InvariantOutcome.Inconclusive, UncertaintyReason.UnknownValue,
            Base().Add("refunded", fields: ("amount", new EvidenceValue.Unknown())));
        Expect(InvariantOutcome.Inconclusive, UncertaintyReason.CurrencyMismatch,
            Base().Add("refunded", fields: ("amount", new EvidenceValue.Money(1, "EUR"))));
        Expect(InvariantOutcome.Inconclusive, UncertaintyReason.TypeMismatch, Base().Add("refunded", fields: ("amount", Int(1))));
        // A missing refund amount can only make an excess worse.
        Expect(InvariantOutcome.Fail, UncertaintyReason.MissingField, Base().Add("refunded").Refund(101));
        // A missing capture amount could excuse it, and a negative refund could hide it.
        Expect(InvariantOutcome.Inconclusive, UncertaintyReason.MissingField, Base().Add("captured").Refund(101));
        Expect(InvariantOutcome.Inconclusive, UncertaintyReason.NegativeQuantity, Base().Refund(-500).Refund(200, 2));
    }

    [Fact]
    public void AggregateSupportsCountsConstantsAndGroups()
    {
        var atMostTwo = new AggregateBoundRule("two-per-refund", Hard, "refunded", null, NumericOperand.Of(2), null, "refund",
            AggregateScope.EveryPrefix);
        var trace = new TraceBuilder().Refund(1, 1).Refund(1, 1).Refund(1, 2).Build();
        Assert.Equal(InvariantOutcome.Pass, Check.One(atMostTwo, trace).Outcome);
        var fourth = new TraceBuilder().Refund(1, 1).Refund(1, 1).Refund(1, 2).Refund(1, 1).Build();
        Assert.Equal(new Quantity(3, null), Assert.Single(Check.One(atMostTwo, fourth).Violations).Observed);

        // Another order's capture must not fund this order's refund.
        var other = new TraceBuilder().Add("captured", subject: Ref(50), fields: ("amount", Usd(1000))).Refund(10).Build();
        Assert.Equal(InvariantOutcome.Fail, Check.One(Check.RefundCap(), other).Outcome);
    }

    [Fact]
    public void UngroupableLimitNeverSupportsACertainViolation()
    {
        var rule = new AggregateBoundRule("by-refund", Hard, "refunded", "amount", NumericOperand.OfField("amount"), "captured",
            "refund", AggregateScope.EveryPrefix);
        Assert.Equal(InvariantOutcome.Inconclusive, Check.One(rule, new TraceBuilder().Capture(5).Refund(10).Build()).Outcome);
    }

    [Theory]
    [InlineData(NumericComparison.AtMost, 5, true)]
    [InlineData(NumericComparison.LessThan, 5, false)]
    [InlineData(NumericComparison.AtLeast, 5, true)]
    [InlineData(NumericComparison.GreaterThan, 5, false)]
    [InlineData(NumericComparison.EqualTo, 5, true)]
    [InlineData(NumericComparison.NotEqualTo, 5, false)]
    public void FieldComparisonsHandleEquality(NumericComparison comparison, long value, bool passes)
    {
        var trace = new TraceBuilder().Add("reserved", fields: [("units", Int(value)), ("limit", Int(5))]).Build();
        foreach (var bound in new[] { NumericOperand.Of(5), NumericOperand.OfField("limit") })
            Assert.Equal(passes ? InvariantOutcome.Pass : InvariantOutcome.Fail,
                Check.One(new FieldBoundRule("units", Hard, "reserved", "units", comparison, bound), trace).Outcome);
    }

    [Fact]
    public void FieldComparisonNeverMixesCurrenciesOrKinds()
    {
        var trace = new TraceBuilder().Capture(5).Build();
        foreach (var (bound, reason) in new[] { (NumericOperand.Of(1, "EUR"), UncertaintyReason.CurrencyMismatch),
            (NumericOperand.Of(1), UncertaintyReason.TypeMismatch) })
        {
            var result = Check.One(new FieldBoundRule("cap", Hard, "captured", "amount", NumericComparison.AtMost, bound), trace);
            Assert.Equal(InvariantOutcome.Inconclusive, result.Outcome);
            Assert.Equal(reason, Assert.Single(result.Uncertainties).Reason);
        }
    }

    private static StateTransitionRule Lifecycle(string? from = null) => new("lifecycle", Hard, "moved", "to", from, "created",
        [new("created", "approved"), new("approved", "issued"), new("created", "rejected")]);

    private static EvidenceTrace Moves(EvidenceCompleteness completeness, EvidenceOrdering ordering, params (string? From, string To)[] moves)
    {
        var builder = new TraceBuilder();
        foreach (var (from, to) in moves)
            builder.Add("moved", fields: from is null ? [("to", Sym(to))] : [("to", Sym(to)), ("from", Sym(from))]);
        return builder.Build(completeness, ordering);
    }

    [Fact]
    public void StateTransitionsRejectSkippedTerminalAndDiscontinuousMoves()
    {
        const EvidenceCompleteness complete = EvidenceCompleteness.Complete;
        const EvidenceOrdering ordered = EvidenceOrdering.RecordedSequence;
        Assert.Equal(InvariantOutcome.Pass, Check.One(Lifecycle(), Moves(complete, ordered, (null, "approved"), (null, "issued"))).Outcome);
        Assert.Equal(ViolationCode.IllegalTransition,
            Assert.Single(Check.One(Lifecycle(), Moves(complete, ordered, (null, "issued"))).Violations).Code);
        Assert.Equal(InvariantOutcome.Fail, Check.One(Lifecycle(), Moves(complete, ordered, (null, "rejected"), (null, "issued"))).Outcome);
        Assert.Equal(ViolationCode.StateDiscontinuity, Assert.Single(Check.One(Lifecycle("from"),
            Moves(complete, ordered, ("created", "rejected"), ("approved", "issued"))).Violations).Code);
    }

    [Fact]
    public void StateTransitionsWithoutTrustedHistoryOnlyFailOnSelfEvidentMoves()
    {
        foreach (var (completeness, ordering) in new[] { (EvidenceCompleteness.Partial, EvidenceOrdering.RecordedSequence),
            (EvidenceCompleteness.Complete, EvidenceOrdering.Unverified) })
        {
            Assert.Equal(InvariantOutcome.Inconclusive, Check.One(Lifecycle(), Moves(completeness, ordering, (null, "issued"))).Outcome);
            Assert.Equal(InvariantOutcome.Inconclusive,
                Check.One(Lifecycle("from"), Moves(completeness, ordering, ("approved", "issued"))).Outcome);
            Assert.Equal(InvariantOutcome.Fail,
                Check.One(Lifecycle("from"), Moves(completeness, ordering, ("rejected", "issued"))).Outcome);
        }
    }

    [Fact]
    public void UniquenessDistinguishesScopeTypeAndUnknownKeys()
    {
        UniquenessRule Rule(UniquenessScope scope) => new("once", Hard, "sent", ["key"], scope);
        EvidenceTrace Sent(EvidenceValue a, EvidenceValue b, Guid? secondSubject = null) => new TraceBuilder()
            .Add("sent", fields: ("key", a)).Add("sent", subject: secondSubject, fields: ("key", b)).Build();
        Assert.Equal(InvariantOutcome.Fail, Check.One(Rule(UniquenessScope.Workspace), Sent(Id(1), Id(1), Ref(9))).Outcome);
        Assert.Equal(InvariantOutcome.Pass, Check.One(Rule(UniquenessScope.Subject), Sent(Id(1), Id(1), Ref(9))).Outcome);
        Assert.Equal(InvariantOutcome.Pass, Check.One(Rule(UniquenessScope.Workspace), Sent(Int(1), Sym("1"))).Outcome);
        // Two withheld values may or may not be equal.
        Assert.Equal(InvariantOutcome.Inconclusive, Check.One(Rule(UniquenessScope.Workspace),
            Sent(new EvidenceValue.Unknown(), new EvidenceValue.Unknown())).Outcome);
    }

    [Fact]
    public void ConsistencyAndMembershipDetectCrossServiceAndDisclosureErrors()
    {
        var consistent = new SubjectConsistencyRule("same-product", Hard, ["ordered", "shipped"], "product");
        EvidenceTrace Products(int a, int b) => new TraceBuilder().Add("ordered", fields: ("product", Id(a)))
            .Add("shipped", fields: ("product", Id(b))).Build();
        Assert.Equal(InvariantOutcome.Pass, Check.One(consistent, Products(1, 1)).Outcome);
        Assert.Equal(ViolationCode.InconsistentValue, Assert.Single(Check.One(consistent, Products(1, 2)).Violations).Code);

        var hidden = new MembershipRule("no-notes", Hard, "disclosed", "field", MembershipMode.NoneOf, ["internal-note"]);
        var known = new MembershipRule("only-name", Hard, "disclosed", "field", MembershipMode.OneOf, ["name"]);
        EvidenceTrace Field(string name) => new TraceBuilder().Add("disclosed", fields: ("field", Sym(name))).Build();
        Assert.Equal(InvariantOutcome.Fail, Check.One(hidden, Field("internal-note")).Outcome);
        Assert.Equal(InvariantOutcome.Pass, Check.One(hidden, Field("name")).Outcome);
        Assert.Equal(InvariantOutcome.Fail, Check.One(known, Field("email")).Outcome);
    }

    [Fact]
    public void ActorRuleRequiresKnownActorPermittedRoleAndAuthorization()
    {
        var rule = new ActorConstraintRule("authorized", Hard, "acted", "role", ["manager"], "allowed");
        EvidenceTrace Act(Guid? actor, string role, bool allowed) => new TraceBuilder()
            .Add("acted", actor, fields: [("role", Sym(role)), ("allowed", new EvidenceValue.Flag(allowed))]).Build();
        Assert.Equal(InvariantOutcome.Pass, Check.One(rule, Act(Manager, "manager", true)).Outcome);
        Assert.Equal([ViolationCode.RoleNotPermitted, ViolationCode.NotAuthorized],
            Check.One(rule, Act(Agent, "agent", false)).Violations.Select(x => x.Code));
        Assert.Equal(UncertaintyReason.MissingActor, Assert.Single(Check.One(rule, Act(null, "manager", true)).Uncertainties).Reason);
    }

    [Fact]
    public void TenantRuleCatchesForeignEventsAndResourcesWithoutDisclosingTheirIds()
    {
        var tenant = new TenantBoundaryRule("tenant", Hard, [new("read", "owner")]);
        EvidenceTrace Read(EvidenceValue owner) => new TraceBuilder().Add("read", fields: ("owner", owner)).Build();
        Assert.Equal(InvariantOutcome.Pass, Check.One(tenant, Read(new EvidenceValue.Reference(Workspace))).Outcome);
        Assert.Equal(ViolationCode.ForeignResourceReference,
            Assert.Single(Check.One(tenant, Read(new EvidenceValue.Reference(Foreign))).Violations).Code);
        Assert.Equal(InvariantOutcome.Inconclusive, Check.One(tenant, Read(new EvidenceValue.Unknown())).Outcome);

        var mixed = new TraceBuilder().Capture(100).Add("captured", inWorkspace: Foreign, fields: ("amount", Usd(900))).Refund(50).Build();
        var violation = Assert.Single(Check.One(tenant, mixed).Violations);
        Assert.Equal(ViolationCode.ForeignWorkspaceEvent, violation.Code);
        Assert.Null(violation.TriggerEventId);
        Assert.Empty(violation.RelatedEventIds);
        // Foreign evidence never funds a refund, and contaminated evidence never passes another rule.
        Assert.Equal(UncertaintyReason.ForeignEvidence, Assert.Single(Check.One(Check.RefundCap(), mixed).Uncertainties).Reason);
        var excess = new TraceBuilder().Capture(100).Add("captured", inWorkspace: Foreign, fields: ("amount", Usd(900))).Refund(500).Build();
        Assert.Equal(InvariantOutcome.Fail, Check.One(Check.RefundCap(), excess).Outcome);
    }

    [Fact]
    public void PartialEvidenceCanFailButNeverPass()
    {
        var partial = new TraceBuilder().Capture(100).Approve(50).Refund(50).Build(EvidenceCompleteness.Partial);
        InvariantRule[] rules = [Check.RefundCap(), Check.Approval(), new TenantBoundaryRule("tenant", Hard),
            new UniquenessRule("once", Hard, "refunded", ["refund"], UniquenessScope.Workspace)];
        Assert.All(rules, rule => Assert.Equal(InvariantOutcome.Inconclusive, Check.One(rule, partial).Outcome));

        var duplicate = new TraceBuilder().Refund(50).Refund(50).Build(EvidenceCompleteness.Partial);
        Assert.Equal(InvariantOutcome.Fail, Check.One(rules[3], duplicate).Outcome);
        // An unseen capture could still cover this, so it is not a certain violation.
        Assert.Equal(InvariantOutcome.Inconclusive, Check.One(rules[0], duplicate).Outcome);
        var constant = new AggregateBoundRule("cap", Hard, "refunded", "amount", NumericOperand.Of(60, "USD"), null, null, AggregateScope.EveryPrefix);
        Assert.Equal(InvariantOutcome.Fail, Check.One(constant, duplicate).Outcome);
    }

    [Fact]
    public void VerifierRejectsUnauthorizedWorkspaceAndMalformedEvidence()
    {
        var trace = new TraceBuilder().Capture(1).Build();
        var rules = Check.Set(Check.RefundCap());
        Assert.Throws<ArgumentException>(() => InvariantVerifier.Verify(Foreign, rules, trace));
        Assert.Throws<ArgumentException>(() => InvariantVerifier.Verify(Guid.Empty, rules, trace));
        Assert.Throws<ArgumentException>(() => InvariantVerifier.Verify(Workspace, rules, new TraceBuilder(Foreign).Capture(1).Build()));
        var e = trace.Events[0];
        Assert.Throws<ArgumentException>(() => new EvidenceTrace(Workspace, [e, e], EvidenceCompleteness.Complete,
            EvidenceOrdering.RecordedSequence, EvidenceProvenance.Observed));
        Assert.Throws<ArgumentException>(() => new TraceBuilder().Add("Raw payload!"));
        Assert.Throws<ArgumentException>(() => new EvidenceValue.Symbol("person@example.invalid"));
        Assert.Throws<ArgumentException>(() => new EvidenceValue.Money(1, "usd"));
    }
}
