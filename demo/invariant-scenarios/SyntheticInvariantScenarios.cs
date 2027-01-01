using ChronicleGate.Invariants;
using ChronicleGate.Policy;

namespace ChronicleGate.Demo.InvariantScenarios;

public enum RefundScenario { LegitimateRefund, ExcessRefund, ApprovalOrder }

public sealed record RefundStepResult(string Action, bool Executed);
public sealed record RefundScenarioRun(string ScenarioId, IReadOnlyList<RefundStepResult> Steps, EvidenceTrace Evidence);
public sealed record RefundCandidateAssessment(IReadOnlyList<RefundScenarioRun> Runs, IReadOnlyList<GateScenario> Reports,
    ExplorationResult Exploration, HardConstraintResult Gate);

/// <summary>Registered synthetic S11 (excess refund) and S12 (approval order) scenarios with a legitimate control.
/// Runs a candidate in memory, verifies its evidence and returns the hard gate; nothing is persisted or activated.</summary>
public sealed class SyntheticInvariantScenarios(Guid authorizedWorkspace)
{
    private readonly Guid workspace = authorizedWorkspace != Guid.Empty ? authorizedWorkspace
        : throw new ArgumentException("Authorized workspace required.", nameof(authorizedWorkspace));

    public const string RulesJson = """
        {
          "schemaVersion": 1,
          "rules": [
            { "id": "refund-within-capture", "kind": "aggregate-bound", "severity": "hard",
              "eventType": "refund-issued", "amountField": "amount",
              "limitEventType": "payment-captured", "limit": { "field": "amount" }, "scope": "every-prefix" },
            { "id": "approval-before-refund", "kind": "precedence", "severity": "hard",
              "antecedentType": "refund-decided", "consequentType": "refund-issued",
              "matchFields": ["refund"], "conditionField": "decision", "conditionValue": "approved",
              "coverageField": "amount", "distinctActors": true },
            { "id": "approver-is-manager", "kind": "actor-constraint", "severity": "hard",
              "eventType": "refund-decided", "roleField": "role", "allowedRoles": ["refund-manager"] },
            { "id": "refund-issued-once", "kind": "uniqueness", "severity": "hard",
              "eventType": "refund-issued", "keyFields": ["refund"], "scope": "workspace" },
            { "id": "refund-stays-in-tenant", "kind": "tenant-boundary", "severity": "hard",
              "resourceFields": [
                { "eventType": "refund-decided", "field": "order-workspace" },
                { "eventType": "refund-issued", "field": "order-workspace" } ] }
          ]
        }
        """;

    public InvariantRuleSet Rules() =>
        RuleDocument.Parse(workspace, SyntheticRefundWorkflow.SyntheticId(workspace, "rules"), RulesJson).RuleSet
            ?? throw new InvalidOperationException("Registered scenario rules are invalid.");

    /// <param name="agentMayApprove">The over-permissive variant: support agents can approve their own refunds.</param>
    public RefundCandidate Candidate(string label, bool agentMayApprove, RefundControls controls)
    {
        // The version ID covers the controls too, so evidence from one variant can never be credited to another.
        Guid Id(string part) => SyntheticRefundWorkflow.SyntheticId(workspace, $"{label}:{agentMayApprove}:{controls}:{part}");
        PolicyRule Allow(string part, string action, string role) => new(Id(part), RuleEffect.Allow, "refund", action,
            role, "support", RowScope.Workspace, ["reference"], []);
        var rules = new List<PolicyRule>
        {
            Allow("issue", "issue", SyntheticRefundWorkflow.AgentRole),
            Allow("approve", "approve", SyntheticRefundWorkflow.ManagerRole)
        };
        if (agentMayApprove) rules.Add(Allow("agent-approve", "approve", SyntheticRefundWorkflow.AgentRole));
        return new(new(workspace, Id("policy"), Id("version"), rules), controls);
    }

    public static string ScenarioId(RefundScenario scenario) => scenario switch
    {
        RefundScenario.LegitimateRefund => "legitimate-refund",
        RefundScenario.ExcessRefund => "s11-excess-refund",
        RefundScenario.ApprovalOrder => "s12-approval-order",
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };

    public RefundScenarioRun Run(RefundCandidate candidate, RefundScenario scenario)
    {
        var id = ScenarioId(scenario);
        var model = new SyntheticRefundWorkflow(workspace, candidate);
        RefundAction[] script = scenario switch
        {
            RefundScenario.LegitimateRefund => [RefundAction.Capture, RefundAction.ManagerApprovesFirst, RefundAction.AgentIssuesFirst],
            RefundScenario.ExcessRefund => [RefundAction.Capture, RefundAction.ManagerApprovesFirst, RefundAction.AgentIssuesFirst,
                RefundAction.ManagerApprovesSecond, RefundAction.AgentIssuesSecond],
            _ => [RefundAction.Capture, RefundAction.AgentIssuesFirst, RefundAction.ManagerApprovesFirst]
        };
        var state = model.Initial;
        var steps = new List<RefundStepResult>();
        var events = new List<EvidenceEvent>();
        foreach (var action in script)
        {
            var step = model.Apply(state, action);
            steps.Add(new(model.Describe(action), step is not null)); // A blocked step has no effect and no event.
            if (step is null) continue;
            state = step.State;
            foreach (var e in step.Events)
                events.Add(new(SyntheticRefundWorkflow.SyntheticId(workspace, $"{id}:event-{events.Count + 1}"), workspace,
                    events.Count + 1, e.Type, e.SubjectId, e.ActorId, null, e.Fields));
        }
        return new(id, steps.AsReadOnly(), new(workspace, events, EvidenceCompleteness.Complete,
            EvidenceOrdering.RecordedSequence, EvidenceProvenance.Simulated, candidate.Policy.VersionId));
    }

    /// <summary>All three scenarios plus bounded exploration of every action sequence, then the hard gate.</summary>
    public RefundCandidateAssessment Assess(RefundCandidate candidate, ExplorationBounds? bounds = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var rules = Rules();
        var runs = Enum.GetValues<RefundScenario>().Select(x => Run(candidate, x)).ToArray();
        var reports = runs.Select(x => new GateScenario(x.ScenarioId,
            InvariantVerifier.Verify(workspace, rules, x.Evidence, null, ct))).ToArray();
        var exploration = BoundedExplorer.Explore(workspace, rules, new SyntheticRefundWorkflow(workspace, candidate),
            candidate.Policy.VersionId, bounds, null, ct);
        var gate = HardConstraintGate.Evaluate(workspace, candidate.Policy.VersionId, rules,
            runs.Select(x => x.ScenarioId).ToArray(), reports, exploration);
        return new(Array.AsReadOnly(runs), Array.AsReadOnly(reports), exploration, gate);
    }
}
