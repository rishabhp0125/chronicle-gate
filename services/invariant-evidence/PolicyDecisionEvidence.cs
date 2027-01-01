using ChronicleGate.Policy;

namespace ChronicleGate.Invariants.Evidence;

/// <summary>Converts one actual policy decision into metadata-only evidence. Field names are kept;
/// field values never leave the decision. Masked is false for a value that is visibly not the mask and
/// Unknown otherwise, so a rule requiring masking is inconclusive rather than wrongly satisfied.</summary>
public static class PolicyDecisionEvidence
{
    public const string DecisionEvent = "policy-decision";
    public const string DisclosureEvent = "field-disclosed";
    public const string Allowed = "allowed";
    public const string PolicyVersion = "policy-version";
    public const string RowWorkspace = "row-workspace";
    public const string Field = "field";
    public const string Masked = "masked";

    /// <summary>One decision event, then one disclosure event per visible field in name order.</summary>
    public static IReadOnlyList<ModelEvent> Describe(TrustedPolicyContext context, TrustedPolicyRow row, PolicyDecision decision, Guid subjectId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(decision);
        var fields = new Dictionary<string, EvidenceValue>
        {
            [Allowed] = new EvidenceValue.Flag(decision.Allowed),
            [PolicyVersion] = decision.PolicyVersionId is Guid version
                ? new EvidenceValue.Reference(version) : new EvidenceValue.Unknown(),
            [RowWorkspace] = row.WorkspaceId == Guid.Empty ? new EvidenceValue.Unknown() : new EvidenceValue.Reference(row.WorkspaceId)
        };
        Guid? actor = context.IdentityId == Guid.Empty ? null : context.IdentityId;
        var events = new List<ModelEvent> { new(DecisionEvent, subjectId, actor, fields) };
        foreach (var (name, value) in decision.Fields.OrderBy(x => x.Key, StringComparer.Ordinal))
            events.Add(new(DisclosureEvent, subjectId, actor, new Dictionary<string, EvidenceValue>
            {
                [Field] = new EvidenceValue.Symbol(name),
                // The decision does not say which fields it masked, and a raw value may equal the mask text.
                [Masked] = value == PolicyEvaluator.Mask ? new EvidenceValue.Unknown() : new EvidenceValue.Flag(false)
            }));
        return events.AsReadOnly();
    }
}
