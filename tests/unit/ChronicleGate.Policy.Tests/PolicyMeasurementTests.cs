using System.Diagnostics;
using System.Text.Json;
using ChronicleGate.Policy;
using Xunit;
using Xunit.Abstractions;

namespace ChronicleGate.Tests;

/// <summary>Bounded, in-process measurement of the real deterministic evaluator, not a capacity benchmark.</summary>
public sealed class PolicyMeasurementTests(ITestOutputHelper output)
{
    [Fact]
    public void RepeatedSyntheticEvaluationPreservesFieldAndDenialDecisions()
    {
        const int cycles = 64;
        const int trials = 3;
        var workspace = Guid.Parse("10000000-0000-0000-0000-000000000001");
        var otherWorkspace = Guid.Parse("10000000-0000-0000-0000-000000000002");
        var identity = Guid.Parse("20000000-0000-0000-0000-000000000001");
        var policyId = Guid.Parse("30000000-0000-0000-0000-000000000001");
        var versionId = Guid.Parse("30000000-0000-0000-0000-000000000002");
        var broad = Guid.Parse("40000000-0000-0000-0000-000000000001");
        var narrow = Guid.Parse("40000000-0000-0000-0000-000000000002");
        var deny = Guid.Parse("40000000-0000-0000-0000-000000000003");
        var nonmatching = Guid.Parse("40000000-0000-0000-0000-000000000004");
        var policy = new PolicyVersion(workspace, policyId, versionId,
        [
            new PolicyRule(broad, RuleEffect.Allow, "customer", "read", "agent", "support",
                RowScope.Workspace, ["name", "email", "payment"], []),
            new PolicyRule(narrow, RuleEffect.Allow, "customer", "read", "agent", "support",
                RowScope.Workspace, ["name", "email"], ["email"]),
            new PolicyRule(deny, RuleEffect.Deny, "customer", "read", "restricted", null,
                RowScope.Workspace, [], []),
            new PolicyRule(nonmatching, RuleEffect.Allow, "invoice", "read", "agent", "support",
                RowScope.ActorOwned, ["name"], [])
        ]);

        var context = new TrustedPolicyContext(workspace, identity, true, "customer", "read",
            "support", ["agent"]);
        var row = new TrustedPolicyRow(workspace, identity, "customer",
            new Dictionary<string, string?> { ["name"] = "Synthetic Customer", ["email"] = "demo@example.invalid",
                ["payment"] = "synthetic-private" });

        (TrustedPolicyContext Context, TrustedPolicyRow Row, DecisionReason Reason)[] cases =
        [
            (context, row, DecisionReason.Allowed),
            (context with { Roles = ["agent", "restricted"] }, row, DecisionReason.ExplicitDeny),
            (context, row with { WorkspaceId = otherWorkspace }, DecisionReason.TenantMismatch),
            (context with { IsActive = false }, row, DecisionReason.InvalidContext),
            (context with { Purpose = "analytics" }, row, DecisionReason.NoMatchingAllow),
            (context with { Roles = ["viewer"] }, row, DecisionReason.NoMatchingAllow),
            (context with { Action = "write" }, row, DecisionReason.NoMatchingAllow)
        ];

        void Check(PolicyDecision result, DecisionReason expected)
        {
            Assert.Equal(expected, result.Reason);
            Assert.Equal(versionId, result.PolicyVersionId);
            Assert.Equal(expected == DecisionReason.Allowed, result.Allowed);
            if (!result.Allowed)
            {
                Assert.Empty(result.Fields);
                if (expected == DecisionReason.ExplicitDeny)
                    Assert.Equal(deny, Assert.Single(result.MatchingRuleIds));
                else
                    Assert.Empty(result.MatchingRuleIds);
                return;
            }
            Assert.Equal(2, result.Fields.Count);
            Assert.Equal("Synthetic Customer", result.Fields["name"]);
            Assert.Equal(PolicyEvaluator.Mask, result.Fields["email"]);
            Assert.False(result.Fields.ContainsKey("payment"));
            Assert.Equal(new[] { broad, narrow }, result.MatchingRuleIds.ToArray());
        }

        // Warm each branch once, without including any of these calls in the measurements.
        foreach (var item in cases)
            Check(PolicyEvaluator.Evaluate(policy, item.Context, item.Row), item.Reason);

        for (var trial = 1; trial <= trials; trial++)
        {
            var samples = new double[cycles * cases.Length];
            var allowed = 0;
            var denied = 0;
            var sample = 0;
            for (var cycle = 0; cycle < cycles; cycle++)
            foreach (var item in cases)
            {
                // Only evaluator call and timestamp overhead are included; correctness assertions are outside.
                var started = Stopwatch.GetTimestamp();
                var result = PolicyEvaluator.Evaluate(policy, item.Context, item.Row);
                samples[sample++] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                Check(result, item.Reason);
                if (result.Allowed)
                    allowed++;
                else
                    denied++;
            }

            Assert.Equal(samples.Length, sample);
            Assert.Equal(cycles, allowed);
            Assert.Equal(cycles * (cases.Length - 1), denied);
            Assert.All(samples, ms => Assert.True(double.IsFinite(ms) && ms >= 0));
            Array.Sort(samples);
            var total = samples.Sum();
            Assert.True(double.IsFinite(total) && total > 0);
            var average = total / sample;
            var p95 = samples[(int)Math.Ceiling(sample * 0.95) - 1];
            // Numeric aggregate only, emitted after all decision checks succeed.
            output.WriteLine("CG_POLICY_MEASUREMENT " + JsonSerializer.Serialize(new
            {
                trial,
                rules = 4,
                cases = cases.Length,
                cycles,
                evaluations = sample,
                allowed,
                denied,
                errors = 0,
                total_ms = total,
                avg_ms = average,
                p95_ms = p95,
                max_ms = samples[^1]
            }));
        }

        Assert.Equal("demo@example.invalid", row.Fields["email"]);
        Assert.Equal("synthetic-private", row.Fields["payment"]);
    }
}
