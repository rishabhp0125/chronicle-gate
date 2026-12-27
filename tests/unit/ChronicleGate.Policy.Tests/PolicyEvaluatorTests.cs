using ChronicleGate.Policy;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class PolicyEvaluatorTests
{
    private readonly Guid workspace = Guid.NewGuid();
    private readonly Guid identity = Guid.NewGuid();
    private readonly Guid policyId = Guid.NewGuid();
    private readonly Guid versionId = Guid.NewGuid();

    private TrustedPolicyContext Context => new(workspace, identity, true, "customer", "read",
        "support", ["agent"]);
    private TrustedPolicyRow Row => new(workspace, identity, "customer",
        new Dictionary<string, string?> { ["name"] = "Synthetic Customer", ["email"] = "demo@example.invalid",
            ["payment"] = "synthetic-private" });

    private PolicyVersion Version(params PolicyRule[] rules) => new(workspace, policyId, versionId, rules);
    private static PolicyRule Allow(string[] fields, string[]? masks = null, RowScope scope = RowScope.Workspace) =>
        new(Guid.NewGuid(), RuleEffect.Allow, "customer", "read", "agent", "support",
            scope, fields, masks ?? []);

    [Fact]
    public void DefaultDenyAndInvalidContextsExposeNoFields()
    {
        foreach (var decision in new[] {
            PolicyEvaluator.Evaluate(Version(), Context, Row),
            PolicyEvaluator.Evaluate(null, Context, Row),
            PolicyEvaluator.Evaluate(Version(Allow(["name"])), Context with { IsActive = false }, Row),
            PolicyEvaluator.Evaluate(Version(Allow(["name"])), Context with { Action = "write" }, Row),
            PolicyEvaluator.Evaluate(Version(Allow(["name"])), Context with { Purpose = "analytics" }, Row),
            PolicyEvaluator.Evaluate(Version(Allow(["name"])), Context with { Roles = ["Agent"] }, Row),
            PolicyEvaluator.Evaluate(Version(Allow(["name"])), Context with { Roles = [] }, Row)
        })
        {
            Assert.False(decision.Allowed);
            Assert.Empty(decision.Fields);
        }
    }

    [Fact]
    public void ExplicitDenyWinsRegardlessOfRuleOrder()
    {
        var allow = Allow(["name", "email"]);
        var deny = new PolicyRule(Guid.NewGuid(), RuleEffect.Deny, "customer", "read",
            null, null, RowScope.Workspace, [], []);
        foreach (var version in new[] { Version(allow, deny), Version(deny, allow) })
        {
            var decision = PolicyEvaluator.Evaluate(version, Context, Row);
            Assert.False(decision.Allowed);
            Assert.Equal(DecisionReason.ExplicitDeny, decision.Reason);
            Assert.Equal(versionId, decision.PolicyVersionId);
            Assert.Equal(deny.RuleId, Assert.Single(decision.MatchingRuleIds));
            Assert.Empty(decision.Fields);
        }
    }

    [Fact]
    public void RowOwnershipAndWorkspaceAreMandatoryWhenRequired()
    {
        var version = Version(Allow(["name"], scope: RowScope.ActorOwned));
        Assert.True(PolicyEvaluator.Evaluate(version, Context, Row).Allowed);
        Assert.False(PolicyEvaluator.Evaluate(version, Context, Row with { OwnerIdentityId = null }).Allowed);
        Assert.False(PolicyEvaluator.Evaluate(version, Context, Row with { OwnerIdentityId = Guid.NewGuid() }).Allowed);
        var crossWorkspace = PolicyEvaluator.Evaluate(version, Context, Row with { WorkspaceId = Guid.NewGuid() });
        Assert.Equal(DecisionReason.TenantMismatch, crossWorkspace.Reason);
        Assert.Empty(crossWorkspace.Fields);
        Assert.False(PolicyEvaluator.Evaluate(version, Context with { WorkspaceId = Guid.NewGuid() }, Row).Allowed);
    }

    [Fact]
    public void FieldFilteringAndMaskingCannotBeBroadenedByAnOverlappingAllow()
    {
        var broad = Allow(["name", "email", "payment"]);
        var narrow = Allow(["name", "email"], ["email"]);
        var original = Row;
        foreach (var version in new[] { Version(broad, narrow), Version(narrow, broad) })
        {
            var result = PolicyEvaluator.Evaluate(version, Context, original);
            Assert.True(result.Allowed);
            Assert.Equal("Synthetic Customer", result.Fields["name"]);
            Assert.Equal(PolicyEvaluator.Mask, result.Fields["email"]);
            Assert.False(result.Fields.ContainsKey("payment"));
            Assert.Equal(2, result.MatchingRuleIds.Count);
        }
        Assert.Equal("demo@example.invalid", original.Fields["email"]);
        Assert.Equal(DecisionReason.NoVisibleFields,
            PolicyEvaluator.Evaluate(Version(Allow(["name"]), Allow(["payment"])), Context, original).Reason);
    }

    [Fact]
    public void RuleAndVersionConstructionCopyAndValidateInputs()
    {
        var names = new List<string> { "name" };
        var rule = new PolicyRule(Guid.NewGuid(), RuleEffect.Allow, "customer", "read", "agent", "support",
            RowScope.Workspace, names, []);
        var rules = new List<PolicyRule> { rule };
        var version = new PolicyVersion(workspace, policyId, versionId, rules);
        names.Add("payment");
        rules.Clear();
        var result = PolicyEvaluator.Evaluate(version, Context, Row);
        Assert.Equal("name", Assert.Single(result.Fields).Key);
        Assert.Throws<ArgumentException>(() => Allow(["name"], ["payment"]));
        Assert.Throws<ArgumentException>(() => Allow(["name", "name"]));
        Assert.Throws<ArgumentException>(() => Allow(["*"]));
        Assert.Throws<ArgumentException>(() => Version(rule, rule));
        Assert.Throws<ArgumentException>(() => new PolicyRule(Guid.NewGuid(), RuleEffect.Allow,
            "customer", "read", null, "support", RowScope.Workspace, ["name"], []));
    }

    [Fact]
    public void OrdinalFieldAccessResistsCaseInsensitiveSourceAliasAndOversizeInput()
    {
        var version = Version(Allow(["name"]));
        var alias = Row with { Fields = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            { ["NAME"] = "secret" } };
        Assert.False(PolicyEvaluator.Evaluate(version, Context, alias).Allowed);
        var oversized = Row with { Fields = new Dictionary<string, string?>
            { ["name"] = new string('x', 4097) } };
        Assert.False(PolicyEvaluator.Evaluate(version, Context, oversized).Allowed);
    }
}
