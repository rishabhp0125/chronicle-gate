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
        a.Reports.Single(x => x.ScenarioId == SyntheticInvariantScenarios.ScenarioId(scenario)).Report.Results.Single(x => x.RuleId == rule);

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
        Assert.All(assessment.Reports, x => Assert.Equal(InvariantOutcome.Pass, x.Report.Outcome));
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
        var result = BoundedExplorer.Explore(Workspace, rules, model, candidate.Policy.VersionId);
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
            excess.Policy.VersionId, new() { MaxDepth = 4 });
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
        var candidate = Safe().Policy.VersionId;
        var rules = Scenarios.Rules();
        var good = Scenarios.Assess(Safe());
        string[] required = good.Reports.Select(x => x.ScenarioId).ToArray();
        GateBlockReason[] Reasons(Guid version, InvariantRuleSet set, string[] ids, IReadOnlyList<GateScenario> reports, ExplorationResult? e = null) =>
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
            Check.Set(rules), ["only"], [new("only", InvariantVerifier.Verify(Workspace, Check.Set(rules), trace))]);
        var clean = new TraceBuilder().Capture(10).Refund(10).Build(candidate: version);
        Assert.True(Gate(clean, Check.RefundCap()).Admissible);
        Assert.Equal(GateBlockReason.Inconclusive, Assert.Single(Gate(new TraceBuilder().Capture(10).Refund(10)
            .Build(EvidenceCompleteness.Partial, candidate: version), Check.RefundCap()).Blocks).Reason);
        // Evidence without any refund says nothing about refunds.
        Assert.Equal(GateBlockReason.NotExercised, Assert.Single(Gate(new TraceBuilder().Capture(10).Build(candidate: version),
            Check.RefundCap()).Blocks).Reason);

        var advisory = new AggregateBoundRule("soft", InvariantSeverity.Advisory, "refunded", "amount", NumericOperand.Of(1, "USD"),
            null, null, AggregateScope.Final);
        Assert.Equal(GateBlockReason.NoHardRules, Assert.Single(Gate(clean, advisory).Blocks).Reason);
        Assert.True(Gate(clean, advisory, Check.RefundCap()).Admissible);

        var unsupported = RuleDocument.Parse(Workspace, Ref(1),
            """{"schemaVersion":1,"rules":[{"id":"later","kind":"bounded-liveness","severity":"hard"}]}""").RuleSet!.Rules[0];
        Assert.Contains(new GateBlock(GateBlockReason.Unsupported, "only", "later"), Gate(clean, unsupported, Check.RefundCap()).Blocks);
    }
}
