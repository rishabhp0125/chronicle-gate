using System.Collections.Frozen;

namespace ChronicleGate.Policy;

/// <summary>Pure deterministic read-row policy evaluation and projection. No I/O or external effects.</summary>
public static class PolicyEvaluator
{
    public const string Mask = "***";
    private static readonly FrozenDictionary<string, string?> Empty =
        new Dictionary<string, string?>(StringComparer.Ordinal).ToFrozenDictionary(StringComparer.Ordinal);

    public static PolicyDecision Evaluate(PolicyVersion? policy, TrustedPolicyContext? context,
        TrustedPolicyRow? row)
    {
        PolicyDecision Deny(DecisionReason reason, IEnumerable<Guid>? rules = null) =>
            new(policy?.VersionId, false, reason, Ordered(rules ?? []), Empty);

        if (policy is null || context is null || row is null || !context.IsActive ||
            context.IdentityId == Guid.Empty || context.WorkspaceId == Guid.Empty ||
            row.WorkspaceId == Guid.Empty || row.OwnerIdentityId == Guid.Empty ||
            !PolicyNames.Valid(context.Resource) || !PolicyNames.Valid(context.Action) ||
            !PolicyNames.Valid(context.Purpose) || !PolicyNames.Valid(row.Resource) ||
            context.Roles is null || row.Fields is null)
            return Deny(DecisionReason.InvalidContext);

        if (policy.WorkspaceId != context.WorkspaceId || row.WorkspaceId != context.WorkspaceId)
            return Deny(DecisionReason.TenantMismatch);

        if (!string.Equals(context.Resource, row.Resource, StringComparison.Ordinal) ||
            context.Roles.Count > PolicyNames.MaxNames || row.Fields.Count > PolicyNames.MaxNames)
            return Deny(DecisionReason.InvalidContext);

        FrozenSet<string> roles;
        try { roles = PolicyNames.ValidatedSet(context.Roles); }
        catch (ArgumentException) { return Deny(DecisionReason.InvalidContext); }

        // Store validated keys in an ordinal dictionary even when input uses a different comparer.
        // Values remain inside this boundary; the decision emits only explicitly visible fields.
        var source = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var pair in row.Fields)
            if (!PolicyNames.Valid(pair.Key) || pair.Value is { Length: > 4096 } ||
                !source.TryAdd(pair.Key, pair.Value))
                return Deny(DecisionReason.InvalidContext);

        var matching = policy.Rules.Where(rule =>
            string.Equals(rule.Resource, context.Resource, StringComparison.Ordinal) &&
            string.Equals(rule.Action, context.Action, StringComparison.Ordinal) &&
            (rule.RequiredRole is null || roles.Contains(rule.RequiredRole)) &&
            (rule.RequiredPurpose is null || string.Equals(rule.RequiredPurpose, context.Purpose, StringComparison.Ordinal)) &&
            (rule.Scope == RowScope.Workspace || row.OwnerIdentityId == context.IdentityId)).ToArray();
        var deny = matching.Where(x => x.Effect == RuleEffect.Deny).Select(x => x.RuleId).ToArray();
        if (deny.Length != 0)
            return Deny(DecisionReason.ExplicitDeny, deny);

        var allow = matching.Where(x => x.Effect == RuleEffect.Allow).ToArray();
        if (allow.Length == 0) return Deny(DecisionReason.NoMatchingAllow);

        // Conservative overlap: multiple matching allows intersect their field sets,
        // and a mask from any matching rule remains a mask. Rule ordering cannot broaden access.
        var visible = new HashSet<string>(allow[0].Fields, StringComparer.Ordinal);
        foreach (var rule in allow.Skip(1)) visible.IntersectWith(rule.Fields);
        var masked = allow.SelectMany(x => x.MaskedFields).ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var field in visible.Order(StringComparer.Ordinal))
            if (source.TryGetValue(field, out var value))
                result.Add(field, masked.Contains(field) ? Mask : value);

        var matched = allow.Select(x => x.RuleId);
        if (result.Count == 0) return Deny(DecisionReason.NoVisibleFields, matched);
        return new PolicyDecision(policy.VersionId, true, DecisionReason.Allowed,
            Ordered(matched), result.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private static IReadOnlyList<Guid> Ordered(IEnumerable<Guid> values) =>
        Array.AsReadOnly(values.Order().ToArray());
}
