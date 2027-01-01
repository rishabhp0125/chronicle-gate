using ChronicleGate.Invariants;
using Xunit;
using static ChronicleGate.Tests.TraceBuilder;

namespace ChronicleGate.Tests;

public sealed class PrecedenceTests
{
    private static InvariantResult Verify(TraceBuilder trace, PrecedenceOptions? options = null,
        EvidenceCompleteness completeness = EvidenceCompleteness.Complete, EvidenceOrdering ordering = EvidenceOrdering.RecordedSequence) =>
        Check.One(Check.Approval(options), trace.Build(completeness, ordering));

    private static void Fails(ViolationCode code, TraceBuilder trace, PrecedenceOptions? options = null)
    {
        var result = Verify(trace, options);
        Assert.Equal(InvariantOutcome.Fail, result.Outcome);
        Assert.Equal(code, result.Violations[0].Code);
        Assert.NotNull(result.Counterexample);
        Assert.True(result.Counterexample.Reproduces(Check.Approval(options)));
    }

    [Fact]
    public void ValidPriorApprovalPasses() =>
        Assert.Equal(InvariantOutcome.Pass, Verify(new TraceBuilder().Approve(100).Refund(100)).Outcome);

    [Fact]
    public void EachApprovalDefectHasItsOwnExplanation()
    {
        Fails(ViolationCode.MissingAntecedent, new TraceBuilder().Refund(100));
        Fails(ViolationCode.MissingAntecedent, new TraceBuilder().Approve(100, refund: 2).Refund(100));
        Fails(ViolationCode.AntecedentAfterConsequent, new TraceBuilder().Refund(100).Approve(100));
        Fails(ViolationCode.AntecedentConditionNotMet, new TraceBuilder().Approve(100, decision: "rejected").Refund(100));
        Fails(ViolationCode.AntecedentSameActor, new TraceBuilder().Approve(100, actor: Agent).Refund(100));
        Fails(ViolationCode.AntecedentInsufficient, new TraceBuilder().Approve(99).Refund(100));
    }

    [Fact]
    public void RevocationAndExpiryInvalidateAnApproval()
    {
        var revocable = new PrecedenceOptions { MatchFields = ["refund"], RevocationType = "revoked" };
        TraceBuilder Revoke(TraceBuilder t, int refund = 1) => t.Add("revoked", Manager, fields: ("refund", Id(refund)));
        Fails(ViolationCode.AntecedentRevoked, Revoke(new TraceBuilder().Approve(1)).Refund(1), revocable);
        Assert.Equal(InvariantOutcome.Pass, Verify(Revoke(new TraceBuilder().Approve(1), 2).Refund(1), revocable).Outcome);
        Assert.Equal(InvariantOutcome.Pass, Verify(Revoke(new TraceBuilder().Approve(1).Refund(1)), revocable).Outcome);
        Assert.Equal(InvariantOutcome.Pass, Verify(Revoke(new TraceBuilder().Approve(1)).Approve(1).Refund(1), revocable).Outcome);

        var expiring = new PrecedenceOptions { MaxElapsedSeconds = 60 };
        Assert.Equal(InvariantOutcome.Pass, Verify(new TraceBuilder().Approve(1, seconds: 0).Refund(1, seconds: 60), expiring).Outcome);
        Fails(ViolationCode.AntecedentExpired, new TraceBuilder().Approve(1, seconds: 0).Refund(1, seconds: 61), expiring);
        Assert.Equal(UncertaintyReason.MissingTimestamp, Assert.Single(
            Verify(new TraceBuilder().Approve(1).Refund(1, seconds: 1), expiring).Uncertainties).Reason);
        Assert.Equal(UncertaintyReason.ClockConflict, Assert.Single(
            Verify(new TraceBuilder().Approve(1, seconds: 9).Refund(1, seconds: 1), expiring).Uncertainties).Reason);
    }

    [Fact]
    public void SingleUseAssignmentIsExactRatherThanGreedy()
    {
        var options = new PrecedenceOptions { SingleUse = true, CoverageField = "amount" };
        // A greedy choice would spend the large approval on the small refund and report a false violation.
        Assert.Equal(InvariantOutcome.Pass, Verify(new TraceBuilder().Approve(100).Approve(10).Refund(10).Refund(100), options).Outcome);
        Fails(ViolationCode.AntecedentAlreadyUsed, new TraceBuilder().Approve(100).Refund(10).Refund(100), options);
    }

    [Fact]
    public void ReuseCounterexampleKeepsOnlyCompetingRefunds()
    {
        var options = new PrecedenceOptions { MatchFields = ["refund"], SingleUse = true };
        var result = Verify(new TraceBuilder().Approve(1, 7).Refund(1, 7).Approve(1).Refund(1).Refund(1), options);
        Assert.Equal(ViolationCode.AntecedentAlreadyUsed, Assert.Single(result.Violations).Code);
        Assert.Equal(3, result.Counterexample!.Trace.Events.Count); // One approval, two refunds of the same reference.
        Assert.True(result.Counterexample.IsMinimal);
    }

    [Fact]
    public void ReuseCounterexampleKeepsTheRevocationThatLeftNoAlternative()
    {
        // Without the revocation the small refund could use the small approval and nothing would be wrong.
        Fails(ViolationCode.AntecedentAlreadyUsed, new TraceBuilder().Approve(1).Add("revoked", Manager, fields: ("refund", Id(1)))
            .Approve(5).Refund(1).Refund(5), new() { MatchFields = ["refund"], SingleUse = true, CoverageField = "amount", RevocationType = "revoked" });
    }

    [Fact]
    public void GapsThatCouldQualifyAreInconclusiveButCertainDefectsStillFail()
    {
        void Gap(UncertaintyReason reason, TraceBuilder trace)
        {
            var result = Verify(trace);
            Assert.Equal(InvariantOutcome.Inconclusive, result.Outcome);
            Assert.Equal(reason, result.Uncertainties[0].Reason);
        }
        Gap(UncertaintyReason.MissingField, new TraceBuilder()
            .Add("decided", Manager, fields: [("refund", Id(1)), ("amount", Usd(1))]).Refund(1));
        Gap(UncertaintyReason.MissingField, new TraceBuilder()
            .Add("decided", Manager, fields: [("decision", Sym("approved")), ("amount", Usd(1))]).Refund(1));
        Gap(UncertaintyReason.MissingActor, new TraceBuilder()
            .Add("decided", null, fields: [("refund", Id(1)), ("amount", Usd(1)), ("decision", Sym("approved"))]).Refund(1));
        // The decision is unknown, but the same actor acted on both sides whatever it was.
        Fails(ViolationCode.AntecedentSameActor, new TraceBuilder()
            .Add("decided", Agent, fields: [("refund", Id(1)), ("amount", Usd(1))]).Refund(1));
    }

    [Fact]
    public void UnverifiedOrderAndPartialEvidenceNeverProveAnOrderViolation()
    {
        var reversed = new TraceBuilder().Refund(1).Approve(1);
        Assert.Equal(UncertaintyReason.OrderingUnverified,
            Verify(reversed, ordering: EvidenceOrdering.Unverified).Uncertainties[0].Reason);
        Assert.Equal(InvariantOutcome.Inconclusive, Verify(reversed, completeness: EvidenceCompleteness.Partial).Outcome);
        // No approval exists in any order.
        Assert.Equal(InvariantOutcome.Fail, Verify(new TraceBuilder().Refund(1), ordering: EvidenceOrdering.Unverified).Outcome);
    }
}
