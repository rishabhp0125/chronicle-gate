using System.Security.Cryptography;
using System.Text;
using ChronicleGate.Invariants;
using ChronicleGate.Policy;

namespace ChronicleGate.Demo.InvariantScenarios;

public enum RefundAction
{
    Capture, ManagerApprovesFirst, AgentApprovesFirst, ManagerApprovesSecond, AgentApprovesSecond,
    AgentIssuesFirst, AgentIssuesSecond
}

/// <summary>Workflow safeguards outside the read-row policy language, which cannot express amounts or order.</summary>
public sealed record RefundControls(bool RequirePriorApproval, bool EnforceRefundableBalance, bool IgnoreRepeatedRefund)
{
    public static RefundControls Safe { get; } = new(true, true, true);
}

/// <summary>A proposed policy version plus controls. Never persisted or activated here.</summary>
public sealed record RefundCandidate(PolicyVersion Policy, RefundControls Controls)
{
    /// <summary>Covers the controls as well as the policy: the same policy with other controls is another candidate.</summary>
    public Guid CandidateId => CandidateIdentity.Derive(Policy.VersionId, new Dictionary<string, EvidenceValue>
    {
        ["require-prior-approval"] = new EvidenceValue.Flag(Controls.RequirePriorApproval),
        ["enforce-refundable-balance"] = new EvidenceValue.Flag(Controls.EnforceRefundableBalance),
        ["ignore-repeated-refund"] = new EvidenceValue.Flag(Controls.IgnoreRepeatedRefund)
    });
}

public sealed record RefundState(long CapturedMinor, long RefundedMinor, bool FirstApproved, bool SecondApproved,
    int FirstIssued, int SecondIssued);

/// <summary>Fictional single-order refund workflow. Role permissions come from the real PolicyEvaluator; amounts,
/// identities and effects are synthetic and no payment exists.</summary>
public sealed class SyntheticRefundWorkflow : IWorkflowModel<RefundState, RefundAction>
{
    public const long OrderMinor = 10_000;
    public const long RefundMinor = 6_000; // One refund fits the order; two do not.
    public const string Currency = "USD";
    public const string AgentRole = "support-agent";
    public const string ManagerRole = "refund-manager";

    private readonly Guid workspace, order, agent, manager, first, second;
    private readonly RefundCandidate candidate;

    public SyntheticRefundWorkflow(Guid authorizedWorkspace, RefundCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (authorizedWorkspace == Guid.Empty || candidate.Policy.WorkspaceId != authorizedWorkspace)
            throw new ArgumentException("Candidate must belong to the authorized workspace.");
        workspace = authorizedWorkspace;
        this.candidate = candidate;
        order = SyntheticId(workspace, "order");
        agent = SyntheticId(workspace, "agent");
        manager = SyntheticId(workspace, "manager");
        first = SyntheticId(workspace, "refund-first");
        second = SyntheticId(workspace, "refund-second");
    }

    public RefundState Initial { get; } = new(0, 0, false, false, 0, 0);
    public IReadOnlyList<RefundAction> Actions { get; } = Array.AsReadOnly(Enum.GetValues<RefundAction>());

    public string Describe(RefundAction action) => action switch
    {
        RefundAction.Capture => "capture",
        RefundAction.ManagerApprovesFirst => "manager-approves-first",
        RefundAction.AgentApprovesFirst => "agent-approves-first",
        RefundAction.ManagerApprovesSecond => "manager-approves-second",
        RefundAction.AgentApprovesSecond => "agent-approves-second",
        RefundAction.AgentIssuesFirst => "agent-issues-first",
        RefundAction.AgentIssuesSecond => "agent-issues-second",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    public ModelStep<RefundState>? Apply(RefundState s, RefundAction action) => action switch
    {
        RefundAction.Capture => s.CapturedMinor > 0 ? null
            : new(s with { CapturedMinor = OrderMinor }, [new("payment-captured", order, null, new Dictionary<string, EvidenceValue>
            {
                ["amount"] = new EvidenceValue.Money(OrderMinor, Currency)
            })]),
        RefundAction.ManagerApprovesFirst => Approve(s, true, manager, ManagerRole),
        RefundAction.AgentApprovesFirst => Approve(s, true, agent, AgentRole),
        RefundAction.ManagerApprovesSecond => Approve(s, false, manager, ManagerRole),
        RefundAction.AgentApprovesSecond => Approve(s, false, agent, AgentRole),
        RefundAction.AgentIssuesFirst => Issue(s, true),
        RefundAction.AgentIssuesSecond => Issue(s, false),
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private ModelStep<RefundState>? Approve(RefundState s, bool isFirst, Guid actor, string role)
    {
        if ((isFirst ? s.FirstApproved : s.SecondApproved) || !Permitted(actor, role, "approve")) return null;
        var fields = RefundFields(isFirst, role);
        fields.Add("decision", new EvidenceValue.Symbol("approved"));
        return new(isFirst ? s with { FirstApproved = true } : s with { SecondApproved = true },
            [new("refund-decided", order, actor, fields)]);
    }

    private ModelStep<RefundState>? Issue(RefundState s, bool isFirst)
    {
        var controls = candidate.Controls;
        var issued = isFirst ? s.FirstIssued : s.SecondIssued;
        if (s.CapturedMinor == 0 || issued >= (controls.IgnoreRepeatedRefund ? 1 : 2) || // At most one repeat, to stay finite.
            controls.RequirePriorApproval && !(isFirst ? s.FirstApproved : s.SecondApproved) ||
            controls.EnforceRefundableBalance && s.RefundedMinor + RefundMinor > s.CapturedMinor ||
            !Permitted(agent, AgentRole, "issue")) return null;
        var next = s with { RefundedMinor = s.RefundedMinor + RefundMinor };
        return new(isFirst ? next with { FirstIssued = issued + 1 } : next with { SecondIssued = issued + 1 },
            [new("refund-issued", order, agent, RefundFields(isFirst, AgentRole))]);
    }

    private Dictionary<string, EvidenceValue> RefundFields(bool isFirst, string role) => new()
    {
        ["refund"] = new EvidenceValue.Reference(isFirst ? first : second),
        ["amount"] = new EvidenceValue.Money(RefundMinor, Currency),
        ["role"] = new EvidenceValue.Symbol(role),
        ["order-workspace"] = new EvidenceValue.Reference(workspace)
    };

    private bool Permitted(Guid actor, string role, string action) => PolicyEvaluator.Evaluate(candidate.Policy,
        new(workspace, actor, true, "refund", action, "support", [role]),
        new(workspace, null, "refund", new Dictionary<string, string?> { ["reference"] = "synthetic" })).Allowed;

    internal static Guid SyntheticId(Guid workspace, string label) => new(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"chronicle-gate:invariant-scenarios:v1:{workspace:N}:{label}")).AsSpan(0, 16));
}
