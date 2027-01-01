using System.Text.Json;
using ChronicleGate.Invariants;
using Xunit;
using static ChronicleGate.Tests.TraceBuilder;

namespace ChronicleGate.Tests;

public sealed class CounterexampleAndLimitTests
{
    [Fact]
    public void CounterexampleIsMinimalSanitizedAndReproducible()
    {
        var noisy = new TraceBuilder().Capture(10_000).Refund(100, 1).Approve(1).Refund(6_000, 2).Refund(200, 3).Refund(5_000, 4).Refund(300, 5).Build();
        var result = Check.One(Check.RefundCap(), noisy);
        var example = Assert.IsType<Counterexample>(result.Counterexample);
        Assert.True(example.IsMinimal);
        // The capture is kept because it is the limit; only two refunds are needed to exceed it.
        Assert.Equal(["captured", "refunded", "refunded"], example.Trace.Events.Select(x => x.Type));
        Assert.Equal([10_000L, 6_000, 5_000], example.Trace.Events.Select(x => ((EvidenceValue.Money)x.Fields["amount"]).MinorUnits));
        Assert.All(example.Trace.Events, x => Assert.Equal("amount", Assert.Single(x.Fields).Key));
        Assert.True(example.Reproduces(Check.RefundCap()));
        // A fixed limit no longer rejects it: the witness depends on the rule, not on the builder.
        Assert.False(example.Reproduces(new AggregateBoundRule("refund-cap", InvariantSeverity.Hard, "refunded", "amount",
            NumericOperand.Of(11_000, "USD"), null, null, AggregateScope.EveryPrefix)));

        var again = Check.One(Check.RefundCap(), noisy).Counterexample!;
        Assert.Equal(example.Digest, again.Digest);
        Assert.Equal(example.Trace.ToCanonicalJson(), again.Trace.ToCanonicalJson());
    }

    [Fact]
    public void CounterexampleCarriesNoOriginalIdentifiersTimesOrUndeclaredSymbols()
    {
        var rule = new MembershipRule("roles", InvariantSeverity.Hard, "acted", "role", MembershipMode.OneOf, ["manager"]);
        var trace = new TraceBuilder().Add("acted", Agent, seconds: 5, fields: [("role", Sym("acme-internal-role")), ("private", Int(4111))]).Build();
        var example = Check.One(rule, trace).Counterexample!;
        var json = example.Trace.ToCanonicalJson();
        foreach (var secret in new[] { "acme", "private", "4111", "2026", Workspace.ToString(), Agent.ToString(), Order.ToString(),
            trace.Events[0].EventId.ToString() }) Assert.DoesNotContain(secret, json);
        Assert.Contains("token-1", json);
        Assert.True(example.Reproduces(rule));

        var foreign = new TraceBuilder().Add("partner-secret-event", inWorkspace: Foreign).Build();
        var tenant = new TenantBoundaryRule("tenant", InvariantSeverity.Hard);
        var report = InvariantVerifier.Verify(Workspace, Check.Set(tenant), foreign);
        var serialized = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("partner", serialized);
        Assert.DoesNotContain(Foreign.ToString(), serialized);
        Assert.DoesNotContain(foreign.Events[0].EventId.ToString(), serialized);
        Assert.True(report.Results[0].Counterexample!.Reproduces(tenant));
    }

    [Fact]
    public void TenantWitnessCarriesNoForeignPayloadAndNoUnneededLocalValue()
    {
        var tenant = new TenantBoundaryRule("tenant", InvariantSeverity.Hard, [new("read", "owner"), new("read", "flagged"), new("read", "backup")]);
        var foreign = new TraceBuilder().Add("read", Agent, inWorkspace: Foreign, seconds: 77,
            fields: [("owner", Int(987654321)), ("flagged", new EvidenceValue.Flag(true)), ("backup", Usd(123456789))]).Build();
        var result = Check.One(tenant, foreign);
        var witness = Assert.Single(result.Counterexample!.Trace.Events);
        Assert.Equal("foreign-event", witness.Type);
        Assert.Empty(witness.Fields);
        Assert.Null(witness.ActorId);
        Assert.Null(witness.OccurredAt);
        var json = JsonSerializer.Serialize(result) + result.Counterexample.Trace.ToCanonicalJson();
        foreach (var payload in new[] { "987654321", "123456789", "USD", "flag\"", "owner", "2026", Agent.ToString(), Foreign.ToString() })
            Assert.DoesNotContain(payload, json);
        Assert.Equal(ViolationCode.ForeignWorkspaceEvent, result.Counterexample.Code);
        Assert.True(result.Counterexample.Reproduces(tenant));

        // A local event that references a foreign owner also drops a malformed numeric resource field.
        var local = new TraceBuilder().Add("read", fields: [("owner", new EvidenceValue.Reference(Foreign)),
            ("flagged", Int(987654321)), ("backup", new EvidenceValue.Reference(Workspace))]).Build();
        var example = Check.One(tenant, local).Counterexample!;
        Assert.DoesNotContain("987654321", example.Trace.ToCanonicalJson());
        Assert.True(example.Reproduces(tenant));
    }

    [Fact]
    public void ExpiredApprovalWitnessKeepsElapsedTimeButNotTheDate()
    {
        var rule = Check.Approval(new() { MaxElapsedSeconds = 60 });
        var example = Check.One(rule, new TraceBuilder().Approve(1, seconds: 10).Refund(1, seconds: 100).Build()).Counterexample!;
        var times = example.Trace.Events.Select(x => x.OccurredAt!.Value).ToArray();
        Assert.Equal(TimeSpan.FromSeconds(90), times[1] - times[0]);
        Assert.Equal(2000, times[0].Year);
        Assert.True(example.Reproduces(rule));
    }

    [Fact]
    public void ReportsAreIdenticalAcrossRepeatsInputOrderAndRuleOrder()
    {
        var builder = new TraceBuilder().Capture(100).Refund(60).Approve(50, 2).Refund(60, 2);
        InvariantRule[] rules = [Check.RefundCap(), Check.Approval(), new TenantBoundaryRule("tenant", InvariantSeverity.Hard)];
        string Run(IEnumerable<EvidenceEvent> events, IEnumerable<InvariantRule> order) => JsonSerializer.Serialize(
            InvariantVerifier.Verify(Workspace, Check.Set(order.ToArray()), new EvidenceTrace(Workspace, events,
                EvidenceCompleteness.Complete, EvidenceOrdering.RecordedSequence, EvidenceProvenance.Simulated)));
        var expected = Run(builder.Events, rules);
        Assert.Equal(expected, Run(builder.Events, rules));
        Assert.Equal(expected, Run(builder.Events.AsEnumerable().Reverse(), rules.Reverse()));
    }

    [Fact]
    public void EventLimitIsInconclusiveAndNeverTruncatesSilently()
    {
        var trace = new TraceBuilder().Capture(1).Refund(5).Refund(5, 2).Build();
        var result = Check.One(Check.RefundCap(), trace, new() { MaxEvents = 2 });
        Assert.Equal(InvariantOutcome.Inconclusive, result.Outcome);
        Assert.Equal(UncertaintyReason.EventLimit, Assert.Single(result.Uncertainties).Reason);
        Assert.Equal(InvariantOutcome.Fail, Check.One(Check.RefundCap(), trace, new() { MaxEvents = 3 }).Outcome);
        Assert.Throws<ArgumentException>(() =>
        {
            var builder = new TraceBuilder();
            for (var i = 0; i <= EvidenceTrace.MaxEvents; i++) builder.Capture(1);
            builder.Build();
        });
        Assert.Throws<ArgumentOutOfRangeException>(() => new VerificationLimits { MaxEvents = EvidenceTrace.MaxEvents + 1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new VerificationLimits { MaxWorkPerRule = 0 });
    }

    [Fact]
    public void WorkLimitStopsAtTheSamePointAndNeverPasses()
    {
        var builder = new TraceBuilder();
        for (var i = 0; i < 50; i++) builder.Approve(1, i + 1).Refund(1, i + 1);
        var full = Check.One(Check.Approval(), builder.Build());
        Assert.Equal(InvariantOutcome.Pass, full.Outcome);
        foreach (var work in new[] { 1, 99, 101, 1_000, 2_500 })
        {
            var limits = new VerificationLimits { MaxWorkPerRule = work };
            var limited = Check.One(Check.Approval(), builder.Build(), limits);
            Assert.Equal(InvariantOutcome.Inconclusive, limited.Outcome);
            Assert.Equal(UncertaintyReason.WorkLimit, limited.Uncertainties[^1].Reason);
            Assert.Equal(JsonSerializer.Serialize(limited), JsonSerializer.Serialize(Check.One(Check.Approval(), builder.Build(), limits)));
        }
    }

    [Fact]
    public void ExhaustedReductionIsReportedRatherThanClaimedMinimal()
    {
        var builder = new TraceBuilder().Capture(100);
        for (var i = 0; i < 40; i++) builder.Refund(3, i + 1);
        var result = Check.One(Check.RefundCap(), builder.Build(), new() { MaxCounterexampleWork = 150 });
        Assert.Equal(InvariantOutcome.Fail, result.Outcome); // The verdict does not depend on the explanation budget.
        Assert.False(result.Counterexample!.IsMinimal);
        Assert.True(result.Counterexample.Reproduces(Check.RefundCap()));
        Assert.Null(Check.One(Check.RefundCap(), builder.Build(), new() { MaxCounterexampleWork = 1 }).Counterexample);
    }

    [Fact]
    public void DetailCapKeepsTrueCounts()
    {
        var builder = new TraceBuilder();
        for (var i = 0; i < 30; i++) builder.Refund(1);
        var result = Check.One(new UniquenessRule("once", InvariantSeverity.Hard, "refunded", ["refund"], UniquenessScope.Workspace),
            builder.Build(), new() { MaxDetailsPerRule = 4 });
        Assert.Equal(4, result.Violations.Count);
        Assert.Equal(29, result.ViolationCount);
    }

    [Fact]
    public void CancellationThrowsInsteadOfReturningAPartialReport()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => InvariantVerifier.Verify(Workspace, Check.Set(Check.RefundCap()),
            new TraceBuilder().Capture(1).Build(), null, cancelled.Token));
    }
}
