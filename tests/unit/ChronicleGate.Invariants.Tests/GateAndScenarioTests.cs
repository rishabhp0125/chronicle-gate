using System.Text.Json;
using ChronicleGate.Demo.InvariantScenarios;
using ChronicleGate.Invariants;
using Xunit;
using static ChronicleGate.Tests.TraceBuilder;

namespace ChronicleGate.Tests;

public sealed class GateAndScenarioTests
{
    private static readonly SyntheticInvariantScenarios Scenarios = new(Workspace);
    private static RefundCandidate Safe() => Scenarios.Candidate("safe", false, RefundControls.Safe);

    private static InvariantResult Result(RefundCandidateAssessment a, RefundScenario scenario, string rule) =>
        a.Reports.Single(x => x.ScenarioId == SyntheticInvariantScenarios.ScenarioId(scenario)).Results.Single(x => x.RuleId == rule);

    [Fact]
    public void S11ExcessRefundIsCaughtAndTheCorrectedCandidatePasses()
    {
        var unsafeCandidate = Scenarios.Candidate("no-balance-check", false, RefundControls.Safe with { EnforceRefundableBalance = false });
        var before = Scenarios.Assess(unsafeCandidate);
        var result = Result(before, RefundScenario.ExcessRefund, "refund-within-capture");
        Assert.Equal(InvariantOutcome.Fail, result.Outcome);
        Assert.Equal(new Quantity(12_000, "USD"), result.Violations[0].Observed);
        Assert.Equal(new Quantity(10_000, "USD"), result.Violations[0].Bound);
        Assert.Equal(3, result.Counterexample!.Trace.Events.Count);
        Assert.True(result.Counterexample.Reproduces(Scenarios.Rules().Rules.Single(x => x.RuleId == "refund-within-capture")));
        Assert.Equal(InvariantOutcome.Pass, Result(before, RefundScenario.LegitimateRefund, "refund-within-capture").Outcome);
        Assert.False(before.Gate.Admissible);

        var after = Scenarios.Assess(Safe());
        Assert.Equal(InvariantOutcome.Pass, Result(after, RefundScenario.ExcessRefund, "refund-within-capture").Outcome);
        Assert.False(after.Runs.Single(x => x.ScenarioId == "s11-excess-refund").Steps[^1].Executed);
        Assert.True(after.Gate.Admissible);
    }

    [Fact]
    public void S12ApprovalOrderIsCaughtAndTheCorrectedCandidatePasses()
    {
        var before = Scenarios.Assess(Scenarios.Candidate("no-approval-check", false, RefundControls.Safe with { RequirePriorApproval = false }));
        var result = Result(before, RefundScenario.ApprovalOrder, "approval-before-refund");
        Assert.Equal(ViolationCode.AntecedentAfterConsequent, Assert.Single(result.Violations).Code);
        Assert.Equal(["refund-issued", "refund-decided"], result.Counterexample!.Trace.Events.Select(x => x.Type));
        Assert.Contains(new GateBlock(GateBlockReason.Violated, "s12-approval-order", "approval-before-refund"), before.Gate.Blocks);

        var after = Scenarios.Assess(Safe());
        Assert.Equal(InvariantOutcome.Pass, Result(after, RefundScenario.ApprovalOrder, "approval-before-refund").Outcome);
        Assert.All(after.Runs.Single(x => x.ScenarioId == "legitimate-refund").Steps, x => Assert.True(x.Executed));
    }

    [Fact]
    public void ExplorationFindsAnUnsafePolicyThatEveryFixedScenarioMisses()
    {
        // All controls are on; only the policy is wrong. The scripted scenarios never try a self-approval.
        var assessment = Scenarios.Assess(Scenarios.Candidate("self-approval", true, RefundControls.Safe));
        Assert.All(assessment.Reports, x => Assert.Equal(InvariantOutcome.Pass, x.Outcome));
        Assert.Equal(ExplorationOutcome.ViolationFound, assessment.Exploration.Outcome);
        Assert.Equal(["agent-approves-first"], assessment.Exploration.ViolatingActions);
        Assert.Equal(new GateBlock(GateBlockReason.ExplorationViolation, null, "approver-is-manager"), Assert.Single(assessment.Gate.Blocks));
    }

    [Theory]
    [InlineData(true, false, true, new[] { "capture", "manager-approves-first", "agent-issues-first", "manager-approves-second", "agent-issues-second" })]
    [InlineData(false, true, true, new[] { "capture", "agent-issues-first" })]
    public void ExplorationReturnsAShortestReplayablePath(bool approval, bool balance, bool once, string[] expected)
    {
        var candidate = Scenarios.Candidate("explored", false, new(approval, balance, once));
        var model = new SyntheticRefundWorkflow(Workspace, candidate);
        var rules = Scenarios.Rules();
        var result = BoundedExplorer.Explore(Workspace, rules, model, candidate.CandidateId);
        Assert.Equal(expected.Length, result.ViolatingActions.Count);
        Assert.Equal(expected.Order(), result.ViolatingActions.Order());
        Assert.Equal(expected.Length - 1, result.CompletedDepth);

        // Independently replay the reported actions through the model and verify the same failure.
        var state = model.Initial;
        var events = new List<EvidenceEvent>();
        foreach (var name in result.ViolatingActions)
        {
            var step = model.Apply(state, model.Actions.Single(x => model.Describe(x) == name));
            Assert.NotNull(step);
            state = step.State;
            foreach (var e in step.Events)
                events.Add(new(Guid.NewGuid(), Workspace, events.Count + 1, e.Type, e.SubjectId, e.ActorId, null, e.Fields));
        }
        var replayed = InvariantVerifier.Verify(Workspace, rules, new(Workspace, events, EvidenceCompleteness.Complete,
            EvidenceOrdering.RecordedSequence, EvidenceProvenance.Simulated));
        Assert.Equal(result.Violation!.Results.Select(x => (x.RuleId, x.Outcome)), replayed.Results.Select(x => (x.RuleId, x.Outcome)));
        Assert.Equal(InvariantOutcome.Fail, replayed.Outcome);
    }

    [Fact]
    public void RepeatedRefundWithoutIdempotencyIsBlocked()
    {
        var candidate = Scenarios.Candidate("repeat", false, new(true, false, false));
        var gate = Scenarios.Assess(candidate).Gate;
        Assert.False(gate.Admissible);
        Assert.Contains(gate.Blocks, x => x is { Reason: GateBlockReason.ExplorationViolation, RuleId: "refund-issued-once" });
    }

    [Fact]
    public void SafeCandidateIsCleanOnlyWithinTheDisclosedBound()
    {
        var shallow = Scenarios.Assess(Safe(), new() { MaxDepth = 2 }).Exploration;
        Assert.Equal(ExplorationOutcome.NoViolationWithinBounds, shallow.Outcome);
        Assert.Equal(2, shallow.CompletedDepth);
        Assert.False(shallow.AllPathsTerminated);

        var deep = Scenarios.Assess(Safe(), new() { MaxDepth = 8 });
        Assert.Equal(ExplorationOutcome.NoViolationWithinBounds, deep.Exploration.Outcome);
        Assert.True(deep.Exploration.AllPathsTerminated); // This finite model ends on its own.
        Assert.Equal(deep.Exploration.CompletedDepth, deep.Gate.ExploredDepth);

        // A real defect below the bound is not reported, and the bound says so.
        var excess = Scenarios.Candidate("deep-defect", false, RefundControls.Safe with { EnforceRefundableBalance = false });
        var missed = BoundedExplorer.Explore(Workspace, Scenarios.Rules(), new SyntheticRefundWorkflow(Workspace, excess),
            excess.CandidateId, new() { MaxDepth = 4 });
        Assert.Equal(ExplorationOutcome.NoViolationWithinBounds, missed.Outcome);
        Assert.Equal(4, missed.CompletedDepth);
    }

    [Fact]
    public void ExplorationLimitsAndCancellationFailClosed()
    {
        var limited = Scenarios.Assess(Safe(), new() { MaxPaths = 3 });
        Assert.Equal(ExplorationOutcome.Inconclusive, limited.Exploration.Outcome);
        Assert.Equal(3, limited.Exploration.PathsExplored);
        Assert.Contains(limited.Gate.Blocks, x => x.Reason == GateBlockReason.ExplorationInconclusive);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => Scenarios.Assess(Safe(), null, cancelled.Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExplorationBounds { MaxDepth = 13 });
    }

    [Fact]
    public void AssessmentIsRepeatable()
    {
        foreach (var candidate in new[] { Safe(), Scenarios.Candidate("self-approval", true, RefundControls.Safe) })
            Assert.Equal(JsonSerializer.Serialize(Scenarios.Assess(candidate)), JsonSerializer.Serialize(Scenarios.Assess(candidate)));
    }

    [Fact]
    public void GateRejectsEvidenceForAnotherCandidateRuleSetWorkspaceOrScenario()
    {
        var candidate = Safe().CandidateId;
        var rules = Scenarios.Rules();
        var good = Scenarios.Assess(Safe());
        string[] required = good.Reports.Select(x => x.ScenarioId!).ToArray();
        GateBlockReason[] Reasons(Guid version, InvariantRuleSet set, string[] ids, IReadOnlyList<VerificationReport> reports, ExplorationResult? e = null) =>
            HardConstraintGate.Evaluate(Workspace, version, set, ids, reports, e).Blocks.Select(x => x.Reason).Distinct().ToArray();

        Assert.Empty(Reasons(candidate, rules, required, good.Reports));
        Assert.Contains(GateBlockReason.WrongCandidate, Reasons(Ref(77), rules, required, good.Reports, good.Exploration));
        var weaker = new InvariantRuleSet(Workspace, rules.RuleSetId, rules.Rules.Skip(1));
        Assert.Contains(GateBlockReason.WrongRuleSet, Reasons(candidate, weaker, required, good.Reports));
        Assert.Contains(GateBlockReason.MissingScenario, Reasons(candidate, rules, [.. required, "s99"], good.Reports));
        Assert.Contains(GateBlockReason.UnexpectedScenario, Reasons(candidate, rules, required[..1], good.Reports));
        Assert.Contains(GateBlockReason.MissingScenario, Reasons(candidate, rules, required, []));
        Assert.Throws<ArgumentException>(() => Reasons(candidate, rules, [], good.Reports));

        var elsewhere = new SyntheticInvariantScenarios(Foreign);
        var foreign = elsewhere.Assess(elsewhere.Candidate("safe", false, RefundControls.Safe));
        Assert.Contains(GateBlockReason.WrongWorkspace, Reasons(candidate, rules, required, foreign.Reports));
    }

    [Fact]
    public void GateBlocksUncertaintyUnsupportedRulesVacuityAndAdvisoryOnlySets()
    {
        var version = Ref(5);
        HardConstraintResult Gate(EvidenceTrace trace, params InvariantRule[] rules) => HardConstraintGate.Evaluate(Workspace, version,
            Check.Set(rules), ["only"], [InvariantVerifier.Verify(Workspace, Check.Set(rules), trace)]);
        var clean = new TraceBuilder().Capture(10).Refund(10).Build(candidate: version, scenario: "only");
        Assert.True(Gate(clean, Check.RefundCap()).Admissible);
        Assert.Equal(GateBlockReason.Inconclusive, Assert.Single(Gate(new TraceBuilder().Capture(10).Refund(10)
            .Build(EvidenceCompleteness.Partial, candidate: version, scenario: "only"), Check.RefundCap()).Blocks).Reason);
        // Evidence without any refund says nothing about refunds.
        Assert.Equal(GateBlockReason.NotExercised, Assert.Single(Gate(new TraceBuilder().Capture(10).Build(candidate: version, scenario: "only"),
            Check.RefundCap()).Blocks).Reason);

        var advisory = new AggregateBoundRule("soft", InvariantSeverity.Advisory, "refunded", "amount", NumericOperand.Of(1, "USD"),
            null, null, AggregateScope.Final);
        Assert.Equal(GateBlockReason.NoHardRules, Assert.Single(Gate(clean, advisory).Blocks).Reason);
        Assert.True(Gate(clean, advisory, Check.RefundCap()).Admissible);

        var unsupported = RuleDocument.Parse(Workspace, Ref(1),
            """{"schemaVersion":1,"rules":[{"id":"later","kind":"bounded-liveness","severity":"hard"}]}""").RuleSet!.Rules[0];
        Assert.Contains(new GateBlock(GateBlockReason.Unsupported, "only", "later"), Gate(clean, unsupported, Check.RefundCap()).Blocks);
    }

    [Fact]
    public void ScenarioIdentityComesFromEvidenceAndCannotBeReusedOrRelabelled()
    {
        var candidate = Ref(5);
        var rules = Check.Set(Check.RefundCap());
        VerificationReport Report(string? scenario, long refund, EvidenceProvenance provenance = EvidenceProvenance.Simulated) =>
            InvariantVerifier.Verify(Workspace, rules, new TraceBuilder().Capture(10).Refund(refund)
                .Build(candidate: candidate, scenario: scenario, provenance: provenance));
        GateBlock[] Blocks(params VerificationReport[] reports) =>
            HardConstraintGate.Evaluate(Workspace, candidate, rules, ["first", "second"], reports).Blocks.ToArray();

        Assert.Empty(Blocks(Report("first", 1), Report("second", 2)));
        // One report only ever satisfies the scenario its evidence names.
        Assert.Contains(new GateBlock(GateBlockReason.MissingScenario, "second"), Blocks(Report("first", 1)));
        Assert.Throws<ArgumentException>(() => Blocks(Report("first", 1), Report("first", 1)));
        // The same events rebuilt under a second label are recognized.
        Assert.Equal([new(GateBlockReason.ReusedEvidence, "first"), new(GateBlockReason.ReusedEvidence, "second"),
            new(GateBlockReason.NotExercised, null, "refund-cap")], Blocks(Report("first", 1), Report("second", 1)));
        Assert.Contains(new GateBlock(GateBlockReason.UnidentifiedScenario), Blocks(Report("first", 1), Report("second", 2), Report(null, 3)));
        Assert.Contains(new GateBlock(GateBlockReason.NotSimulated, "second"),
            Blocks(Report("first", 1), Report("second", 2, EvidenceProvenance.Observed)));
    }

    [Fact]
    public void SamePolicyWithOtherControlsIsAnotherCandidate()
    {
        var safe = Scenarios.Candidate("same", false, RefundControls.Safe);
        var loose = Scenarios.Candidate("same", false, RefundControls.Safe with { EnforceRefundableBalance = false });
        Assert.Equal(safe.Policy.VersionId, loose.Policy.VersionId);
        Assert.NotEqual(safe.CandidateId, loose.CandidateId);
        Assert.Equal(safe.CandidateId, Scenarios.Candidate("same", false, RefundControls.Safe).CandidateId);
        var evidence = Scenarios.Assess(safe);
        Assert.Contains(HardConstraintGate.Evaluate(Workspace, loose.CandidateId, Scenarios.Rules(),
            evidence.Reports.Select(x => x.ScenarioId!).ToArray(), evidence.Reports).Blocks, x => x.Reason == GateBlockReason.WrongCandidate);
        Assert.Throws<ArgumentException>(() => CandidateIdentity.Derive(Ref(1),
            new Dictionary<string, EvidenceValue> { ["setting"] = new EvidenceValue.Unknown() }));
    }

    // Always enabled; each step emits a fixed number of compliant events.
    private sealed class BurstModel(int perStep, Action? onApply = null) : IWorkflowModel<int, int>
    {
        public int Initial => 0;
        public IReadOnlyList<int> Actions { get; } = [0, 1];
        public string Describe(int action) => $"burst-{action}";
        public ModelStep<int>? Apply(int state, int action)
        {
            onApply?.Invoke();
            return new(state + 1, Enumerable.Repeat(new ModelEvent("captured", Order, null,
                new Dictionary<string, EvidenceValue> { ["amount"] = Usd(1) }), perStep).ToArray());
        }
    }

    private static readonly InvariantRuleSet BurstRules = Check.Set(new FieldBoundRule("positive", InvariantSeverity.Hard,
        "captured", "amount", NumericComparison.AtLeast, NumericOperand.Of(0, "USD")));

    private static ExplorationResult Burst(int perStep, ExplorationBounds bounds, VerificationLimits? limits = null) =>
        BoundedExplorer.Explore(Workspace, BurstRules, new BurstModel(perStep), Ref(1), bounds, limits);

    [Fact]
    public void ExplorationResourceBoundsAreInconclusiveAtAFixedPoint()
    {
        void Stops(ExplorationLimit limit, int completed, int paths, Func<ExplorationResult> explore)
        {
            var result = explore();
            Assert.Equal((ExplorationOutcome.Inconclusive, limit, completed, paths),
                (result.Outcome, result.Limit, result.CompletedDepth, result.PathsExplored));
            Assert.Equal(JsonSerializer.Serialize(result), JsonSerializer.Serialize(explore()));
        }
        // One step beyond the absolute trace size, and a later step beyond a configured size.
        Stops(ExplorationLimit.EventsPerPath, 0, 0, () => Burst(EvidenceTrace.MaxEvents + 1, new(), new() { MaxEvents = EvidenceTrace.MaxEvents }));
        Stops(ExplorationLimit.EventsPerPath, 2, 6, () => Burst(4, new(), new() { MaxEvents = 11 }));
        // Level 1 holds 2x10; level 2 adds 20 per path, so the second path of level 2 would hold 60.
        Stops(ExplorationLimit.RetainedEvents, 1, 3, () => Burst(10, new() { MaxRetainedEvents = 59 }));
        // Each level-1 path costs one action step and ten rule steps; the third action has no budget left.
        Stops(ExplorationLimit.TotalWork, 1, 2, () => Burst(10, new() { MaxTotalWork = 22 }));
        Stops(ExplorationLimit.TotalWork, 0, 2, () => Burst(10, new() { MaxTotalWork = 21 }));
        Stops(ExplorationLimit.Paths, 1, 5, () => Burst(1, new() { MaxPaths = 5 }));

        var clean = Burst(10, new() { MaxDepth = 2, MaxRetainedEvents = 20, MaxTotalWork = 1_000 });
        Assert.Equal((ExplorationOutcome.NoViolationWithinBounds, ExplorationLimit.None, 6), (clean.Outcome, clean.Limit, clean.PathsExplored));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExplorationBounds { MaxTotalWork = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExplorationBounds { MaxRetainedEvents = 2_000_001 });
    }

    [Fact]
    public void CancellationDuringExplorationThrowsRatherThanReportingALimit()
    {
        using var source = new CancellationTokenSource();
        var applied = 0;
        var model = new BurstModel(1, () => { if (++applied == 7) source.Cancel(); });
        Assert.Throws<OperationCanceledException>(() =>
            BoundedExplorer.Explore(Workspace, BurstRules, model, Ref(1), null, null, source.Token));
        Assert.Equal(7, applied); // No further action is tried.
    }
}
