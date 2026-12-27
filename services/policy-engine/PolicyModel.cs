using System.Collections.Frozen;

namespace ChronicleGate.Policy;

public enum RuleEffect { Allow, Deny }
public enum RowScope { Workspace, ActorOwned }

internal static class PolicyNames
{
    public const int MaxNames = 64;

    public static bool Valid(string? value) => value is { Length: > 0 and <= 64 } &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or ':' or '-' or '_');

    public static FrozenSet<string> ValidatedSet(IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var items = values.Take(MaxNames + 1).ToArray();
        if (items.Length > MaxNames || items.Any(x => !Valid(x)) ||
            items.Distinct(StringComparer.Ordinal).Count() != items.Length)
            throw new ArgumentException("Invalid or duplicate policy names.");
        return items.ToFrozenSet(StringComparer.Ordinal);
    }
}

/// <summary>Immutable exact-match rule. Null role/purpose are broad deny selectors, never allow selectors.</summary>
public sealed class PolicyRule
{
    public Guid RuleId { get; }
    public RuleEffect Effect { get; }
    public string Resource { get; }
    public string Action { get; }
    public string? RequiredRole { get; }
    public string? RequiredPurpose { get; }
    public RowScope Scope { get; }
    public FrozenSet<string> Fields { get; }
    public FrozenSet<string> MaskedFields { get; }

    public PolicyRule(Guid ruleId, RuleEffect effect, string resource, string action,
        string? requiredRole, string? requiredPurpose, RowScope scope,
        IEnumerable<string> fields, IEnumerable<string> maskedFields)
    {
        if (ruleId == Guid.Empty || !Enum.IsDefined(effect) || !Enum.IsDefined(scope) ||
            !PolicyNames.Valid(resource) || !PolicyNames.Valid(action) ||
            (requiredRole is not null && !PolicyNames.Valid(requiredRole)) ||
            (requiredPurpose is not null && !PolicyNames.Valid(requiredPurpose)))
            throw new ArgumentException("Invalid policy selector.");
        Fields = PolicyNames.ValidatedSet(fields);
        MaskedFields = PolicyNames.ValidatedSet(maskedFields);
        if (effect == RuleEffect.Allow &&
            (requiredRole is null || requiredPurpose is null || Fields.Count == 0 ||
             !MaskedFields.IsSubsetOf(Fields)))
            throw new ArgumentException("Allow rules require exact role, purpose and explicit fields; masks must be within fields.");
        if (effect == RuleEffect.Deny && (Fields.Count != 0 || MaskedFields.Count != 0))
            throw new ArgumentException("Deny rules reject the row, not individual fields.");
        RuleId = ruleId;
        Effect = effect;
        Resource = resource;
        Action = action;
        RequiredRole = requiredRole;
        RequiredPurpose = requiredPurpose;
        Scope = scope;
    }
}

/// <summary>Immutable rule set. Only a trusted server can select the active version.</summary>
public sealed class PolicyVersion
{
    public Guid WorkspaceId { get; }
    public Guid PolicyId { get; }
    public Guid VersionId { get; }
    public IReadOnlyList<PolicyRule> Rules { get; }

    public PolicyVersion(Guid workspaceId, Guid policyId, Guid versionId, IEnumerable<PolicyRule> rules)
    {
        if (workspaceId == Guid.Empty || policyId == Guid.Empty || versionId == Guid.Empty)
            throw new ArgumentException("Nonempty workspace, policy and version IDs are required.");
        ArgumentNullException.ThrowIfNull(rules);
        var items = rules.Take(129).ToArray();
        if (items.Length > 128 || items.Any(x => x is null) ||
            items.Select(x => x.RuleId).Distinct().Count() != items.Length)
            throw new ArgumentException("Policy rules are bounded and IDs must be unique.");
        WorkspaceId = workspaceId;
        PolicyId = policyId;
        VersionId = versionId;
        Rules = Array.AsReadOnly(items);
    }
}

// These inputs are constructed from current trusted authentication, role and purpose
// resolution and server-selected resource/row data. Never deserialize from a public request.
public sealed record TrustedPolicyContext(Guid WorkspaceId, Guid IdentityId, bool IsActive,
    string Resource, string Action, string Purpose, IReadOnlyCollection<string> Roles);
public sealed record TrustedPolicyRow(Guid WorkspaceId, Guid? OwnerIdentityId, string Resource,
    IReadOnlyDictionary<string, string?> Fields);

public enum DecisionReason { InvalidContext, TenantMismatch, ExplicitDeny, NoMatchingAllow, NoVisibleFields, Allowed }

/// <summary>Only contains rule references, reason, and the protected field projection.</summary>
public sealed record PolicyDecision(Guid? PolicyVersionId, bool Allowed, DecisionReason Reason,
    IReadOnlyList<Guid> MatchingRuleIds, IReadOnlyDictionary<string, string?> Fields);
