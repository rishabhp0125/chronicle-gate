using System.Text.Json;
using ChronicleGate.Invariants;
using Xunit;
using static ChronicleGate.Tests.TraceBuilder;

namespace ChronicleGate.Tests;

// Seeded generators in place of a property-testing package (see docs/INVARIANTS.md). Every failure
// message names the seed. Oracles below are written independently of the engine.
public sealed class PropertyTests
{
    private const int Cases = 400;

    private static void ForAll(Action<Random> property)
    {
        for (var seed = 0; seed < Cases; seed++)
            try { property(new Random(seed)); }
            catch (Exception e) { throw new InvalidOperationException($"Property failed for seed {seed}.", e); }
    }

    private static TraceBuilder RefundTrace(Random r, int max = 9)
    {
        var builder = new TraceBuilder();
        for (var n = r.Next(1, max); n > 0; n--)
            switch (r.Next(4))
            {
                case 0: builder.Capture(r.Next(0, 20)); break;
                case 1: builder.Approve(r.Next(1, 8), r.Next(1, 3), r.Next(3) == 0 ? Agent : Manager, r.Next(4) == 0 ? "rejected" : "approved"); break;
                default: builder.Refund(r.Next(0, 8), r.Next(1, 3)); break;
            }
        return builder;
    }

    private static long Amount(EvidenceEvent e) => ((EvidenceValue.Money)e.Fields["amount"]).MinorUnits;

    [Fact]
    public void AggregateAgreesWithADirectPrefixSum() => ForAll(r =>
    {
        var trace = RefundTrace(r).Build();
        long captured = 0, refunded = 0;
        var exceeded = false;
        foreach (var e in trace.Events)
        {
            if (e.Type == "captured") captured += Amount(e);
            if (e.Type == "refunded") exceeded |= (refunded += Amount(e)) > captured;
        }
        Assert.Equal(exceeded ? InvariantOutcome.Fail : InvariantOutcome.Pass, Check.One(Check.RefundCap(), trace).Outcome);
    });

    [Fact]
    public void SingleUsePrecedenceAgreesWithExhaustiveAssignment() => ForAll(r =>
    {
        var trace = RefundTrace(r).Build();
        var options = new PrecedenceOptions { MatchFields = ["refund"], ConditionField = "decision", ConditionValue = "approved",
            DistinctActors = true, CoverageField = "amount", SingleUse = true };
        var approvals = trace.Events.Where(x => x.Type == "decided").ToArray();
        var refunds = trace.Events.Where(x => x.Type == "refunded").ToArray();
        bool Usable(EvidenceEvent a, EvidenceEvent c) => a.Sequence < c.Sequence && a.Fields["refund"] == c.Fields["refund"] &&
            ((EvidenceValue.Symbol)a.Fields["decision"]).Name == "approved" && a.ActorId != c.ActorId && Amount(a) >= Amount(c);
        bool Assign(int c, HashSet<int> used) => c == refunds.Length || Enumerable.Range(0, approvals.Length)
            .Any(a => !used.Contains(a) && Usable(approvals[a], refunds[c]) && Assign(c + 1, [.. used, a]));
        Assert.Equal(Assign(0, []) ? InvariantOutcome.Pass : InvariantOutcome.Fail, Check.One(Check.Approval(options), trace).Outcome);
    });

    private static InvariantRule[] RefundRules() =>
    [
        Check.RefundCap(), Check.Approval(),
        new PrecedenceRule("single-use", InvariantSeverity.Hard, "decided", "refunded", new()
            { MatchFields = ["refund"], SingleUse = true, CoverageField = "amount", RevocationType = "captured" }),
        new UniquenessRule("once", InvariantSeverity.Hard, "refunded", ["refund"], UniquenessScope.Workspace),
        new TenantBoundaryRule("tenant", InvariantSeverity.Hard),
        new SubjectConsistencyRule("same", InvariantSeverity.Hard, ["decided", "refunded"], "amount")
    ];

    [Fact]
    public void EveryViolationHasAReproducibleOneMinimalCounterexample()
    {
        var checkedExamples = 0;
        ForAll(r =>
        {
            var trace = RefundTrace(r, 14).Build();
            foreach (var rule in RefundRules())
            {
                var result = Check.One(rule, trace);
                if (result.Outcome != InvariantOutcome.Fail) { Assert.Null(result.Counterexample); continue; }
                var example = Assert.IsType<Counterexample>(result.Counterexample);
                Assert.Equal(result.Violations[0].Code, example.Code);
                Assert.True(example.Reproduces(rule));
                Assert.True(example.Trace.Events.Count <= trace.Events.Count);
                checkedExamples++;
                if (rule is not AggregateBoundRule) continue;
                // Independently drop each refund: no smaller set of refunds may still exceed the limit.
                Assert.True(example.IsMinimal);
                foreach (var refund in example.Trace.Events.Where(x => x.Type == "refunded" && x.EventId != example.TriggerEventId))
                {
                    var rest = example.Trace.Events.Where(x => x.EventId != refund.EventId).ToArray();
                    Assert.True(rest.Where(x => x.Type == "refunded").Sum(Amount) <= rest.Where(x => x.Type == "captured").Sum(Amount));
                }
            }
        });
        Assert.True(checkedExamples > 200, $"Generator produced only {checkedExamples} violations.");
    }

    [Fact]
    public void ResultsDoNotDependOnInputOrderAndRoundTripThroughJson() => ForAll(r =>
    {
        var builder = RefundTrace(r);
        var rules = Check.Set(RefundRules());
        var parsed = RuleDocument.Parse(Workspace, rules.RuleSetId, RuleDocument.Write(rules)).RuleSet!;
        var shuffled = builder.Events.ToArray();
        r.Shuffle(shuffled);
        var other = new EvidenceTrace(Workspace, shuffled, EvidenceCompleteness.Complete, EvidenceOrdering.RecordedSequence, EvidenceProvenance.Simulated);
        Assert.Equal(JsonSerializer.Serialize(InvariantVerifier.Verify(Workspace, rules, builder.Build())),
            JsonSerializer.Serialize(InvariantVerifier.Verify(Workspace, parsed, other)));
    });

    [Fact]
    public void WeakerEvidenceNeverPassesAndNeverInventsAViolation() => ForAll(r =>
    {
        var builder = RefundTrace(r);
        foreach (var rule in RefundRules())
        {
            var full = Check.One(rule, builder.Build()).Outcome;
            var partial = Check.One(rule, builder.Build(EvidenceCompleteness.Partial)).Outcome;
            Assert.NotEqual(InvariantOutcome.Pass, partial);
            if (partial == InvariantOutcome.Fail) Assert.Equal(InvariantOutcome.Fail, full);
            if (Check.One(rule, builder.Build(ordering: EvidenceOrdering.Unverified)).Outcome == InvariantOutcome.Fail)
                Assert.Equal(InvariantOutcome.Fail, full);
        }
    });

    [Fact]
    public void WithholdingFieldsNeverTurnsAFailureIntoAPassOrAPassIntoAFailure() => ForAll(r =>
    {
        var builder = RefundTrace(r);
        var original = builder.Build();
        var redacted = new EvidenceTrace(Workspace, original.Events.Select(e => new EvidenceEvent(e.EventId, e.WorkspaceId, e.Sequence,
            e.Type, e.SubjectId, r.Next(6) == 0 ? null : e.ActorId, e.OccurredAt, e.Fields.ToDictionary(x => x.Key,
                x => r.Next(5) == 0 ? new EvidenceValue.Unknown() : x.Value))), original.Completeness, original.Ordering, original.Provenance);
        foreach (var rule in RefundRules())
        {
            var full = Check.One(rule, original).Outcome;
            var partial = Check.One(rule, redacted).Outcome;
            Assert.True(partial == InvariantOutcome.Inconclusive || partial == full, $"{rule.RuleId}: {full} became {partial}");
        }
    });

    [Fact]
    public void RevocableSingleUseApprovalsAgreeWithExhaustiveAssignment()
    {
        var reused = 0;
        ForAll(r =>
        {
            var builder = new TraceBuilder();
            for (var n = r.Next(2, 11); n > 0; n--)
                switch (r.Next(5))
                {
                    case 0: builder.Add("revoked", Manager, fields: ("refund", Id(r.Next(1, 3)))); break;
                    case 1 or 2: builder.Approve(r.Next(1, 4), r.Next(1, 3)); break;
                    default: builder.Refund(r.Next(1, 4), r.Next(1, 3)); break;
                }
            var trace = builder.Build();
            var rule = Check.Approval(new() { MatchFields = ["refund"], SingleUse = true, CoverageField = "amount", RevocationType = "revoked" });
            EvidenceEvent[] Of(string type) => trace.Events.Where(x => x.Type == type).ToArray();
            EvidenceEvent[] approvals = Of("decided"), refunds = Of("refunded"), revocations = Of("revoked");
            bool Usable(EvidenceEvent a, EvidenceEvent c) => a.Sequence < c.Sequence && a.Fields["refund"] == c.Fields["refund"] &&
                Amount(a) >= Amount(c) && !revocations.Any(x => x.Sequence > a.Sequence && x.Sequence < c.Sequence && x.Fields["refund"] == a.Fields["refund"]);
            bool Assign(int c, HashSet<int> used) => c == refunds.Length || Enumerable.Range(0, approvals.Length)
                .Any(a => !used.Contains(a) && Usable(approvals[a], refunds[c]) && Assign(c + 1, [.. used, a]));
            var result = Check.One(rule, trace);
            Assert.Equal(Assign(0, []) ? InvariantOutcome.Pass : InvariantOutcome.Fail, result.Outcome);
            if (result.Outcome == InvariantOutcome.Pass) return;
            Assert.True(result.Counterexample!.Reproduces(rule));
            if (result.Counterexample.Code == ViolationCode.AntecedentAlreadyUsed) reused++;
        });
        Assert.True(reused > 10, $"Only {reused} approval-reuse cases generated.");
    }

    [Fact]
    public void StateTransitionsAgreeWithADirectWalk() => ForAll(r =>
    {
        string[] states = ["a", "b", "c", "d"];
        var allowed = new HashSet<(string, string)> { ("a", states[r.Next(4)]) };
        for (var i = 0; i < 6; i++) allowed.Add((states[r.Next(4)], states[r.Next(4)]));
        var rule = new StateTransitionRule("walk", InvariantSeverity.Hard, "moved", "to", null, "a",
            allowed.Select(x => new StateTransition(x.Item1, x.Item2)));
        var builder = new TraceBuilder();
        var current = new Dictionary<int, string> { [1] = "a", [2] = "a" };
        var legal = true;
        for (var n = r.Next(1, 8); n > 0; n--)
        {
            var (subject, to) = (r.Next(1, 3), states[r.Next(4)]);
            builder.Add("moved", subject: Ref(subject), fields: ("to", Sym(to)));
            legal &= allowed.Contains((current[subject], to));
            current[subject] = to;
        }
        var result = Check.One(rule, builder.Build());
        Assert.Equal(legal ? InvariantOutcome.Pass : InvariantOutcome.Fail, result.Outcome);
        if (!legal) Assert.True(result.Counterexample!.Reproduces(rule));
    });

    private sealed record Counter(int Opened, int Closed);

    // Model with a planted defect: closing is only guarded while fewer than `defectAt` items were opened.
    private sealed class CounterModel(int defectAt) : IWorkflowModel<Counter, bool>
    {
        public Counter Initial { get; } = new(0, 0);
        public IReadOnlyList<bool> Actions { get; } = [true, false];
        public string Describe(bool open) => open ? "open" : "close";
        public ModelStep<Counter>? Apply(Counter s, bool open) => open
            ? new(s with { Opened = s.Opened + 1 }, [Event("opened")])
            : s.Closed < s.Opened || s.Opened >= defectAt ? new(s with { Closed = s.Closed + 1 }, [Event("closed")]) : null;
        private static ModelEvent Event(string type) => new(type, Order, null, new Dictionary<string, EvidenceValue> { ["n"] = Int(1) });
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 3)]
    [InlineData(2, 5)]
    [InlineData(3, 7)]
    public void StateMachineExplorationFindsThePlantedDefectAtItsExactDepth(int defectAt, int depth)
    {
        var rules = Check.Set(new AggregateBoundRule("close-what-was-opened", InvariantSeverity.Hard, "closed", "n",
            NumericOperand.OfField("n"), "opened", null, AggregateScope.EveryPrefix));
        ExplorationResult Explore(int max) => BoundedExplorer.Explore(Workspace, rules, new CounterModel(defectAt), Ref(1), new() { MaxDepth = max });
        var found = Explore(depth);
        Assert.Equal(ExplorationOutcome.ViolationFound, found.Outcome);
        Assert.Equal(depth, found.ViolatingActions.Count);
        if (depth > 1) Assert.Equal(ExplorationOutcome.NoViolationWithinBounds, Explore(depth - 1).Outcome);
    }
}
