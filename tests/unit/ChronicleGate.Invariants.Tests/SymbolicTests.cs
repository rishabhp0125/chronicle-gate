using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using ChronicleGate.Invariants;
using ChronicleGate.Invariants.Solver;
using FsCheck;
using FsCheck.Fluent;
using Xunit;
using static ChronicleGate.Tests.TraceBuilder;

namespace ChronicleGate.Tests;

public sealed class SymbolicTests
{
    private static readonly Guid Candidate = Ref(77);

    private static SymbolicSearchResult Search(SymbolicWorkflow workflow, InvariantRuleSet rules, int depth = 4) =>
        SymbolicSearch.Search(Workspace, rules, workflow, Candidate, new() { MaxDepth = depth });

    private static SymbolicEvent Amount(string type, Guid actor, string? currency = "USD") =>
        new(type, Order, actor, new Dictionary<string, SymbolicField> { ["amount"] = new SymbolicField.Parameter("amount", currency) });

    // S11 as a declaration: capture once, then refund any amount that passes the candidate's own balance check.
    private static SymbolicWorkflow Refunds(SymbolicGuard check, long maximum = 1_000_000) => new("new",
        [new("captured", 0), new("refunded", 0)],
        [
            new("capture") { From = ["new"], To = "paid", Parameters = [new("amount", 1, maximum)],
                Effects = [new("captured", LinearExpression.Sum("amount"))], Event = Amount("captured", Manager) },
            new("refund") { From = ["paid"], Parameters = [new("amount", 1, maximum)], Guards = [check],
                Effects = [new("refunded", LinearExpression.Sum("amount"))], Event = Amount("refunded", Agent) }
        ]);

    private static readonly SymbolicGuard PerRefund = new(LinearExpression.Sum("amount"), NumericComparison.AtMost, LinearExpression.Sum("captured"));
    private static readonly SymbolicGuard Remaining = new(LinearExpression.Sum("amount", "refunded"), NumericComparison.AtMost, LinearExpression.Sum("captured"));

    [Fact]
    public void S11ExcessRefundIsFoundOverTheWholeAmountRangeAndTheCorrectedCheckIsCleanWithinBounds()
    {
        var rules = Check.Set(Check.RefundCap());
        var broken = Search(Refunds(PerRefund), rules).Results.Single();
        Assert.Equal(SymbolicOutcome.ViolationFound, broken.Outcome);
        Assert.Equal(2, broken.CheckedDepth);
        Assert.True(broken.Witness!.IsCanonical);
        Assert.Equal(["capture 1", "refund 1", "refund 1"], broken.Witness.Steps.Select(x => $"{x.Action} {x.ParameterValues[0]}"));
        var example = broken.Witness.Verification.Results.Single().Counterexample!;
        Assert.True(Oracle.Violated(Check.RefundCap(), example.Trace.WorkspaceId, example.Trace.Events));

        var fixedSearch = Search(Refunds(Remaining), rules, 6);
        var clean = fixedSearch.Results.Single();
        Assert.Equal((SymbolicOutcome.NoViolationWithinBounds, SymbolicReason.None, 6, true), (clean.Outcome, clean.Reason, clean.CheckedDepth, clean.Exercised));
        Assert.Null(clean.Witness);
        Assert.False(fixedSearch.AllPathsTerminated); // Refunds could continue past the bound: this is not a proof.
        Assert.Equal("4.11.2.0", fixedSearch.SolverVersion);
    }

    [Fact]
    public void ADefectAtOneAmountInAMillionIsFoundWithoutSamplingIt()
    {
        // The check is skipped for exactly one amount, so a small fixed set of amounts would not reveal it.
        var workflow = Refunds(Remaining);
        var bypass = workflow.Actions[1] with { Name = "legacy-refund",
            Guards = [new(LinearExpression.Sum("amount"), NumericComparison.EqualTo, LinearExpression.Of(777_777))] };
        var found = Search(new("new", workflow.Registers, [.. workflow.Actions, bypass]), Check.Set(Check.RefundCap())).Results.Single();
        Assert.Equal(["capture 1", "legacy-refund 777777"], found.Witness!.Steps.Select(x => $"{x.Action} {x.ParameterValues[0]}"));
        Assert.Equal(777_777, (long)found.Witness.Verification.Results.Single().Violations[0].Observed!.Value.Value);
    }

    [Fact]
    public void TotalsBeyondSixtyFourBitsAreExact()
    {
        SymbolicWorkflow Big(long second) => new("new", [],
        [
            new("first") { From = ["new"], To = "one", Parameters = [new("amount", long.MaxValue, long.MaxValue)], Event = Amount("refunded", Agent) },
            new("second") { From = ["one"], To = "two", Parameters = [new("amount", second, second)], Event = Amount("refunded", Agent) }
        ]);
        var rules = Check.Set(new AggregateBoundRule("cap", InvariantSeverity.Hard, "refunded", "amount",
            NumericOperand.Of(long.MaxValue, "USD"), null, null, AggregateScope.EveryPrefix));
        Assert.Equal((BigInteger)long.MaxValue + 1, (BigInteger)Search(Big(1), rules).Results.Single().Witness!.Verification.Results.Single().Violations[0].Observed!.Value.Value);
        var clean = Search(Big(0), rules);
        Assert.Equal(SymbolicOutcome.NoViolationWithinBounds, clean.Results.Single().Outcome);
        Assert.True(clean.AllPathsTerminated);
    }

    // ---- Comparison with exhaustive enumeration by a separate interpreter and the reference oracle ----

    private sealed record Small(SymbolicWorkflow Workflow, InvariantRule Rule, int Depth)
    {
        public override string ToString() => $"depth {Depth}, {RuleDocument.Write(Check.Set(Rule))}\n" + string.Join("\n", Workflow.Actions.Select(a =>
            $"  {a.Name}: {string.Join("/", a.From ?? ["*"])}->{a.To} {string.Join(",", a.Parameters)} when {string.Join(" & ", a.Guards.Select(g => $"{Show(g.Left)} {g.Comparison} {Show(g.Right)}"))} do {string.Join(",", a.Effects.Select(e => Show(e.Increase)))} emit {a.Event?.Type} {string.Join(",", a.Event?.Fields.Select(f => $"{f.Key}={f.Value}") ?? [])}"));
        private static string Show(LinearExpression e) => $"{e.Constant}{string.Concat(e.Terms.Select(t => $"+{t.Coefficient}{t.Variable}"))}";
    }

    private static Gen<LinearExpression> Linear(params string[] variables) => from constant in Gen.Choose(-2, 3)
        from terms in (from c in Gen.Choose(-2, 2) from v in Gen.Elements(variables) select new LinearTerm(c, v)).ListOf(2)
        select new LinearExpression(constant, terms);

    private static Gen<SymbolicAction> Action(int index) => from low in Gen.Choose(0, 1)
        from width in Gen.Choose(0, 2)
        from states in Gen.Elements("idle", "busy", null).Two()
        from guards in (from l in Linear("n", "total") from r in Linear("total") from c in Gen.Elements(Enum.GetValues<NumericComparison>())
            select new SymbolicGuard(l, c, r)).ListOf(1)
        from guarded in Gen.Elements(true, false)
        from increase in Linear("n")
        from type in Gen.Elements("alpha", "beta", "alpha", null)
        from subject in Gen.Choose(1, 2)
        from fixedAmount in Gen.Elements(true, false, false)
        from symbols in Gen.Elements("north", "south", "east").Two()
        from reference in Gen.Choose(1, 2)
        select new SymbolicAction($"act-{index}")
        {
            From = states.Item1 is null ? null : [states.Item1], To = states.Item2, Parameters = [new("n", low, low + width)],
            Guards = guarded ? guards : [], Effects = [new("total", increase)],
            Event = type is null ? null : new(type, Ref(subject), Agent, new Dictionary<string, SymbolicField>
            {
                ["amount"] = fixedAmount ? new SymbolicField.Constant(Usd(2)) : new SymbolicField.Parameter("n", "USD"),
                ["other"] = new SymbolicField.Parameter("n", "USD"),
                ["symbol"] = new SymbolicField.Constant(Sym(symbols.Item1)), ["from"] = new SymbolicField.Constant(Sym(symbols.Item2)),
                ["ref"] = new SymbolicField.Constant(Id(reference))
            })
        };

    private static Arbitrary<Small> SmallWorkflows => Arb.From(
        from count in Gen.Choose(1, 3)
        from actions in Gen.CollectToList(Enumerable.Range(0, count), Action)
        from start in Gen.Choose(0, 2)
        from rule in Gen.Frequency((1, Generate.FieldBound), (1, Generate.AggregateBound), (1, Generate.Transitions))
        from depth in Gen.Choose(1, 3)
        select new Small(new("idle", [new("total", start)], actions), rule, depth),
        x => x.Workflow.Actions.Count == 1 ? [] : x.Workflow.Actions.Select(drop => x with
            { Workflow = new("idle", x.Workflow.Registers, x.Workflow.Actions.Where(a => a != drop).ToArray()) }));

    private static (string[]? Steps, int Depth, bool Exercised, bool Terminated) Enumerate(Small x)
    {
        var runs = new List<(string State, BigInteger Total, EvidenceEvent[] Events, string[] Steps)> { ("idle", x.Workflow.Registers[0].Initial, [], []) };
        var exercised = false;
        for (var depth = 1; depth <= x.Depth; depth++)
        {
            var next = new List<(string, BigInteger, EvidenceEvent[], string[])>();
            foreach (var run in runs) // Kept in order, so the first violation is the canonical one.
                foreach (var a in x.Workflow.Actions)
                    for (var n = a.Parameters[0].Minimum; n <= a.Parameters[0].Maximum; n++)
                    {
                        BigInteger Value(LinearExpression e) => e.Terms.Aggregate((BigInteger)e.Constant, (sum, t) => sum + t.Coefficient * (t.Variable == "n" ? n : run.Total));
                        if (a.From is not null && a.From[0] != run.State || a.Guards.Any(g => !Oracle.Holds(Value(g.Left), g.Comparison, Value(g.Right)))) continue;
                        var events = run.Events;
                        if (a.Event is { } e)
                            events = [.. events, new(Ref(1000 + events.Length), Workspace, events.Length + 1, e.Type, e.SubjectId, e.ActorId, null,
                                e.Fields.ToDictionary(f => f.Key, f => f.Value is SymbolicField.Constant c ? c.Value : Usd(n)))];
                        next.Add((a.To ?? run.State, run.Total + Value(a.Effects[0].Increase), events, [.. run.Steps, $"{a.Name} {n}"]));
                    }
            if (next.Count == 0) return (null, depth - 1, exercised, true);
            exercised |= next.Any(r => Oracle.Applies(x.Rule, r.Item3));
            foreach (var run in next)
                if (Oracle.Violated(x.Rule, Workspace, run.Item3)) return (run.Item4, depth - 1, true, false);
            runs = next;
        }
        return (null, x.Depth, exercised, false);
    }

    [Fact]
    public void SolverMatchesExhaustiveEnumerationIncludingTheExactFirstWitness()
    {
        var tally = new Dictionary<(InvariantKind, SymbolicOutcome), int>();
        var terminated = 0;
        Property.Check(2310, 400, SmallWorkflows, x =>
        {
            var expected = Enumerate(x);
            var search = Search(x.Workflow, Check.Set(x.Rule), x.Depth);
            var actual = search.Results.Single();
            Assert.Equal(expected.Steps is null ? SymbolicOutcome.NoViolationWithinBounds : SymbolicOutcome.ViolationFound, actual.Outcome);
            Assert.Equal(expected.Steps, actual.Witness?.Steps.Select(s => $"{s.Action} {s.ParameterValues[0]}"));
            Assert.Equal((expected.Depth, expected.Exercised, expected.Terminated), (actual.CheckedDepth, actual.Exercised, search.AllPathsTerminated));
            tally[(x.Rule.Kind, actual.Outcome)] = tally.GetValueOrDefault((x.Rule.Kind, actual.Outcome)) + 1;
            if (search.AllPathsTerminated) terminated++;
        });
        foreach (var kind in new[] { InvariantKind.FieldBound, InvariantKind.AggregateBound, InvariantKind.StateTransition })
            foreach (var outcome in new[] { SymbolicOutcome.NoViolationWithinBounds, SymbolicOutcome.ViolationFound })
                Assert.True(tally.GetValueOrDefault((kind, outcome)) >= 10, $"{kind}/{outcome}: {tally.GetValueOrDefault((kind, outcome))}");
        Assert.True(terminated >= 10, $"{terminated} terminated");
    }

    // ---- Limits, cancellation and unsupported input ----

    // Is there a way to reach an exact odd total from twelve even choices? Impossible, but slow to refute.
    private static SymbolicWorkflow Knapsack() => new("run", [new("sum", 0), new("step", 0)],
    [
        .. Enumerable.Range(0, 24).Select(i => new SymbolicAction($"add-{i}") { Parameters = [new("n", 0, 1_000_000)],
            Guards = [new(LinearExpression.Sum("step"), NumericComparison.LessThan, LinearExpression.Of(11))],
            Effects = [new("sum", new(0, [new(2 * (7919 * i % 9973) + 6, "n")])), new("step", LinearExpression.Of(1))] }),
        new("finish") { Guards = [new(LinearExpression.Sum("sum"), NumericComparison.EqualTo, LinearExpression.Of(1_234_567))],
            Event = new("refunded", Order, Agent, new Dictionary<string, SymbolicField> { ["amount"] = new SymbolicField.Constant(Usd(1)) }) }
    ]);

    private static readonly InvariantRuleSet NoRefunds = Check.Set(new AggregateBoundRule("none", InvariantSeverity.Hard, "refunded", null,
        NumericOperand.Of(0), null, null, AggregateScope.EveryPrefix));

    [Fact]
    public void WorkAndTimeLimitsAreInconclusiveAndNeverClean()
    {
        var work = new SymbolicBounds { MaxDepth = 12, MaxResourcePerQuery = 2_000, MaxMilliseconds = 60_000 };
        var first = SymbolicSearch.Search(Workspace, NoRefunds, Knapsack(), Candidate, work).Results.Single();
        Assert.Equal((SymbolicOutcome.Inconclusive, SymbolicReason.ResourceLimit), (first.Outcome, first.Reason));
        var second = SymbolicSearch.Search(Workspace, NoRefunds, Knapsack(), Candidate, work).Results.Single();
        Assert.Equal((first.CheckedDepth, first.Exercised), (second.CheckedDepth, second.Exercised)); // Work is counted, not timed.

        var time = SymbolicSearch.Search(Workspace, NoRefunds, Knapsack(), Candidate,
            new() { MaxDepth = 12, MaxResourcePerQuery = 1_000_000_000, MaxMilliseconds = 150 }).Results.Single();
        Assert.Equal((SymbolicOutcome.Inconclusive, SymbolicReason.TimeLimit), (time.Outcome, time.Reason));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SymbolicBounds { MaxDepth = 13 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new SymbolicBounds { MaxResourcePerQuery = 0 }); // Zero means unlimited to Z3.
        Assert.Throws<ArgumentOutOfRangeException>(() => new SymbolicBounds { MaxMilliseconds = 60_001 });
    }

    [Fact]
    public void CancellationStopsARunningQueryAndReturnsNothing()
    {
        using var before = new CancellationTokenSource();
        before.Cancel();
        Assert.Throws<OperationCanceledException>(() => SymbolicSearch.Search(Workspace, NoRefunds, Knapsack(), Candidate, null, before.Token));

        using var during = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var clock = Stopwatch.StartNew();
        Assert.Throws<OperationCanceledException>(() => SymbolicSearch.Search(Workspace, NoRefunds, Knapsack(), Candidate,
            new() { MaxDepth = 12, MaxResourcePerQuery = 1_000_000_000, MaxMilliseconds = 60_000 }, during.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Stopped after {clock.Elapsed}.");
    }

    [Fact]
    public void RepeatedSearchesReleaseNativeMemory()
    {
        var (workflow, rules) = (Refunds(PerRefund), Check.Set(Check.RefundCap()));
        Search(workflow, rules);
        var before = Environment.WorkingSet;
        for (var i = 0; i < 100; i++) Search(workflow, rules);
        // Unreleased contexts would hold about 1,700 MB. The allowance covers other tests running in parallel.
        Assert.True(Environment.WorkingSet - before < 700_000_000, $"Grew by {(Environment.WorkingSet - before) / 1_000_000} MB.");
    }

    [Fact]
    public void RuleKindsWithoutAnEncodingAreUnsupportedAndBlockAdmission()
    {
        InvariantRule[] others =
        [
            Check.Approval(), new MembershipRule("member", InvariantSeverity.Hard, "refunded", "symbol", MembershipMode.OneOf, ["north"]),
            new UniquenessRule("once", InvariantSeverity.Hard, "refunded", ["amount"], UniquenessScope.Workspace), new TenantBoundaryRule("tenant", InvariantSeverity.Hard),
            new SubjectConsistencyRule("same", InvariantSeverity.Hard, ["refunded"], "amount"), new ActorConstraintRule("actor", InvariantSeverity.Hard, "refunded", null, null, null)
        ];
        var results = Search(Refunds(Remaining), Check.Set([.. others, Check.RefundCap()])).Results;
        Assert.Equal(SymbolicOutcome.NoViolationWithinBounds, results.Single(x => x.RuleId == "refund-cap").Outcome);
        Assert.All(results.Where(x => x.RuleId != "refund-cap"), x =>
            Assert.Equal((SymbolicOutcome.Unsupported, SymbolicReason.RuleKind, false), (x.Outcome, x.Reason, x.Exercised)));
    }

    [Fact]
    public void EvidenceTheVerifierCouldNotDecideIsUnsupportedRatherThanApproximated()
    {
        static SymbolicWorkflow One(params (string, SymbolicField)[] fields) => new("s", [], [new("go") { Parameters = [new("n", -1, 5), new("m", 0, 5)],
            Event = new("refunded", Order, Agent, fields.ToDictionary(x => x.Item1, x => x.Item2)) }]);
        static SymbolicField Par(string name, string? currency = "USD") => new SymbolicField.Parameter(name, currency);
        static SymbolicField Const(EvidenceValue value) => new SymbolicField.Constant(value);
        var cap = new AggregateBoundRule("cap", InvariantSeverity.Hard, "refunded", "amount", NumericOperand.Of(3, "USD"), null, null, AggregateScope.Final);
        var grouped = new AggregateBoundRule("cap", InvariantSeverity.Hard, "refunded", "amount", NumericOperand.Of(3, "USD"), null, "ref", AggregateScope.Final);
        var bound = new FieldBoundRule("bound", InvariantSeverity.Hard, "refunded", "amount", NumericComparison.AtMost, NumericOperand.Of(3, "USD"));
        var state = new StateTransitionRule("state", InvariantSeverity.Hard, "refunded", "to", null, "a", [new("a", "b")]);
        foreach (var (rule, workflow) in new (InvariantRule, SymbolicWorkflow)[]
        {
            (cap, One(("amount", Par("n")))), (cap, One(("amount", Par("m", "EUR")))), (cap, One(("amount", Par("m", null)))), (cap, One()),
            (cap, One(("amount", Const(new EvidenceValue.Unknown())))), (cap, One(("amount", Const(Usd(-1))))),
            (grouped, One(("amount", Par("m")))), (grouped, One(("amount", Par("m")), ("ref", Par("m", null)))), (grouped, One(("amount", Par("m")), ("ref", Const(new EvidenceValue.Unknown())))),
            (bound, One(("amount", Par("m", "EUR")))), (bound, One()), (state, One(("to", Par("m", null)))), (state, One())
        })
        {
            var result = Search(workflow, Check.Set(rule)).Results.Single();
            Assert.Equal((SymbolicOutcome.Unsupported, SymbolicReason.EvidenceShape), (result.Outcome, result.Reason));
        }
    }

    [Fact]
    public void InvalidDeclarationsAndForeignWorkspacesAreRejected()
    {
        var good = new SymbolicAction("go") { Parameters = [new("n", 0, 1)] };
        void Rejects(SymbolicAction action, SymbolicRegister? register = null) =>
            Assert.ThrowsAny<ArgumentException>(() => new SymbolicWorkflow("s", [register ?? new("total", 0)], [action]));
        Rejects(good with { Name = "Not Valid" });
        Rejects(good with { From = [] });
        Rejects(good with { To = "Bad State" });
        Rejects(good with { Parameters = [new("n", 2, 1)] });
        Rejects(good with { Parameters = [new("total", 0, 1)] });
        Rejects(good with { Guards = [new(LinearExpression.Sum("missing"), NumericComparison.AtMost, LinearExpression.Of(1))] });
        Rejects(good with { Guards = [new(new(0, [new(int.MinValue, "n")]), NumericComparison.AtMost, LinearExpression.Of(1))] });
        Rejects(good with { Guards = [new(LinearExpression.Of(1), (NumericComparison)99, LinearExpression.Of(1))] });
        Rejects(good with { Effects = [new("missing", LinearExpression.Of(1))] });
        Rejects(good with { Effects = [new("total", LinearExpression.Sum("total"))] }); // Would allow exponential growth.
        Rejects(good with { Event = new("refunded", Order, null, new Dictionary<string, SymbolicField> { ["amount"] = new SymbolicField.Parameter("missing") }) });
        Rejects(good with { Event = new("refunded", Order, null, new Dictionary<string, SymbolicField> { ["amount"] = new SymbolicField.Parameter("n", "usd") }) });
        Rejects(good with { Event = new("refunded", Guid.Empty, null, new Dictionary<string, SymbolicField>()) });
        Assert.ThrowsAny<ArgumentException>(() => new SymbolicWorkflow("s", [], []));
        Assert.ThrowsAny<ArgumentException>(() => new SymbolicWorkflow("s", [], [good, good]));
        Assert.ThrowsAny<ArgumentException>(() => new SymbolicWorkflow("s", [], Enumerable.Range(0, 33).Select(i => good with { Name = $"a-{i}" }).ToArray()));

        var workflow = Refunds(Remaining);
        Assert.Throws<ArgumentException>(() => SymbolicSearch.Search(Foreign, Check.Set(Check.RefundCap()), workflow, Candidate));
        Assert.Throws<ArgumentException>(() => SymbolicSearch.Search(Guid.Empty, Check.Set(Check.RefundCap()), workflow, Candidate));
        Assert.Throws<ArgumentException>(() => SymbolicSearch.Search(Workspace, Check.Set(Check.RefundCap()), workflow, Guid.Empty));
    }

    /// <summary>Counts how many entries are read, and can state a count that is not true.</summary>
    private sealed class CountingFields(int actual, int stated) : IReadOnlyDictionary<string, SymbolicField>
    {
        private static readonly SymbolicField Value = new SymbolicField.Constant(new EvidenceValue.Integer(1));
        internal int Read { get; private set; }
        public int Count => stated;
        public IEnumerable<string> Keys => this.Select(x => x.Key);
        public IEnumerable<SymbolicField> Values => this.Select(x => x.Value);
        public SymbolicField this[string key] => Value;
        public bool ContainsKey(string key) => true;
        public bool TryGetValue(string key, out SymbolicField value) { value = Value; return true; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        public IEnumerator<KeyValuePair<string, SymbolicField>> GetEnumerator()
        {
            for (var i = 0; i < actual; i++)
            {
                Read++;
                yield return new($"f-{i}", Value);
            }
        }
    }

    [Theory]
    [InlineData(100_000, 100_000, 0)] // An honest oversized count is refused before anything is read.
    [InlineData(33, 33, 0)]
    [InlineData(100_000, 1, 33)] // An understated count cannot make the snapshot read past the limit plus one.
    [InlineData(33, 32, 33)]
    public void OversizedEventFieldsAreRejectedBeforeTheyAreCopied(int actual, int stated, int mostRead)
    {
        var fields = new CountingFields(actual, stated);
        Assert.Throws<ArgumentException>(() => new SymbolicWorkflow("s", [], [new("go") { Event = new("refunded", Order, null, fields) }]));
        Assert.InRange(fields.Read, 0, mostRead);
    }

    [Fact]
    public void TheLargestAllowedEventIsAcceptedAndReadOnce()
    {
        var fields = new CountingFields(EvidenceEvent.MaxFields, EvidenceEvent.MaxFields);
        var workflow = new SymbolicWorkflow("s", [], [new("go") { Event = new("refunded", Order, null, fields) }]);
        Assert.Equal(EvidenceEvent.MaxFields, workflow.Actions.Single().Event!.Fields.Count);
        Assert.Equal(EvidenceEvent.MaxFields, fields.Read);
    }

    [Fact]
    public void WitnessesAreRepeatableAcrossThreadsAndTheirCounterexamplesAreSanitized()
    {
        var results = new string[8];
        Parallel.For(0, results.Length, i => results[i] = JsonSerializer.Serialize(Search(Refunds(PerRefund), Check.Set(Check.RefundCap()))));
        Assert.Single(results.Distinct());
        var example = Search(Refunds(PerRefund), Check.Set(Check.RefundCap())).Results.Single().Witness!.Verification.Results.Single().Counterexample!;
        foreach (var id in new[] { Workspace, Order, Agent, Manager, Candidate })
            Assert.DoesNotContain(id.ToString(), example.Trace.ToCanonicalJson(), StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(Refunds(PerRefund).Digest, Refunds(Remaining).Digest);
        Assert.NotEqual(Refunds(Remaining).Digest, Refunds(Remaining, 999).Digest);
        Assert.Equal(Refunds(Remaining).Digest, Refunds(Remaining).Digest);
    }

    // ---- Admission ----

    private static HardConstraintResult Gate(InvariantRuleSet rules, Guid? candidate = null, long refund = 5) =>
        HardConstraintGate.Evaluate(Workspace, candidate ?? Candidate, rules, ["refund"], [InvariantVerifier.Verify(Workspace, rules,
            new TraceBuilder().Capture(10).Refund(refund).Build(candidate: candidate ?? Candidate, scenario: "refund"))]);

    [Fact]
    public void AdmissionNeedsACleanGateAndACleanExercisedSearchToTheRequiredDepth()
    {
        var rules = Check.Set(Check.RefundCap());
        var workflow = Refunds(Remaining);
        var clean = Search(workflow, rules);
        SymbolicBlock[] Blocks(SymbolicSearchResult search, HardConstraintResult? gate = null, string? digest = null, int depth = 4) =>
            SymbolicAdmission.Evaluate(gate ?? Gate(rules), search, digest ?? search.WorkflowDigest, depth).Blocks.ToArray();
        void Blocked(SymbolicBlockReason reason, SymbolicBlock[] blocks) => Assert.Equal(reason, Assert.Single(blocks).Reason);

        Assert.True(SymbolicAdmission.Evaluate(Gate(rules), clean, workflow.Digest, 4).Admissible);
        Blocked(SymbolicBlockReason.DepthNotReached, Blocks(clean, depth: 5));
        Blocked(SymbolicBlockReason.ConcreteGateBlocked, Blocks(clean, Gate(rules, refund: 11)));
        Blocked(SymbolicBlockReason.WrongCandidate, Blocks(clean, Gate(rules, Ref(78))));
        Blocked(SymbolicBlockReason.WrongWorkflow, Blocks(clean, digest: Refunds(PerRefund).Digest));
        Blocked(SymbolicBlockReason.Violated, Blocks(Search(Refunds(PerRefund), rules)));
        Blocked(SymbolicBlockReason.Inconclusive, Blocks(SymbolicSearch.Search(Workspace, rules, workflow, Candidate, new() { MaxResourcePerQuery = 1 })));

        // A capture that can never run makes every later refund unreachable: nothing was tested, so nothing is clean.
        var unreachable = new SymbolicWorkflow("elsewhere", workflow.Registers, workflow.Actions);
        Blocked(SymbolicBlockReason.NotExercised, Blocks(Search(unreachable, rules)));

        var wider = Check.Set(Check.RefundCap(), new TenantBoundaryRule("tenant", InvariantSeverity.Hard));
        Blocked(SymbolicBlockReason.WrongRuleSet, Blocks(clean, Gate(wider)));
        Blocked(SymbolicBlockReason.Unsupported, Blocks(Search(workflow, wider), Gate(wider)));
        var advisory = Check.Set(new TenantBoundaryRule("tenant", InvariantSeverity.Advisory));
        Assert.Equal([SymbolicBlockReason.ConcreteGateBlocked, SymbolicBlockReason.NoHardRules], Blocks(Search(workflow, advisory), Gate(advisory)).Select(x => x.Reason));

        // A workflow that must stop early is fully covered by a shorter search.
        var once = new SymbolicWorkflow("new", workflow.Registers, [workflow.Actions[0], workflow.Actions[1] with { To = "closed" }]);
        Assert.Empty(Blocks(Search(once, rules), depth: 12));
    }
}
