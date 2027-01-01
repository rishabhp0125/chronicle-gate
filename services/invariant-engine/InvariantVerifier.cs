namespace ChronicleGate.Invariants;

/// <summary>Pure deterministic verification of supplied evidence. No I/O, clock, randomness, policy change
/// or external effect. Results concern only this evidence within the reported limits; they are not a
/// proof about unobserved behavior. The caller must have authorized the workspace.</summary>
public static class InvariantVerifier
{
    public const int Version = 1;

    public static VerificationReport Verify(Guid authorizedWorkspaceId, InvariantRuleSet rules, EvidenceTrace trace,
        VerificationLimits? limits = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(trace);
        if (authorizedWorkspaceId == Guid.Empty || rules.WorkspaceId != authorizedWorkspaceId ||
            trace.WorkspaceId != authorizedWorkspaceId)
            throw new ArgumentException("Rules and evidence must belong to the authorized workspace.", nameof(authorizedWorkspaceId));
        ct.ThrowIfCancellationRequested();
        limits ??= VerificationLimits.Default;
        var results = new InvariantResult[rules.Rules.Count];
        for (var i = 0; i < results.Length; i++) results[i] = Evaluate(rules.Rules[i], trace, limits, true, ct);
        return new(trace, rules, limits, results);
    }

    internal static InvariantResult Evaluate(InvariantRule rule, EvidenceTrace trace, VerificationLimits limits,
        bool explain, CancellationToken ct, WorkBudget? total = null)
    {
        ct.ThrowIfCancellationRequested();
        var run = new RuleRun(trace, new WorkBudget(limits.MaxWorkPerRule, total), limits.MaxDetailsPerRule, ct);
        if (rule is not UnsupportedRule && trace.Events.Count > limits.MaxEvents)
            run.Uncertain(UncertaintyReason.EventLimit); // Never evaluate a silently truncated trace.
        else
        {
            try { rule.Evaluate(run); }
            catch (WorkLimitException) { run.Uncertain(UncertaintyReason.WorkLimit); }
            if (rule is not (UnsupportedRule or TenantBoundaryRule) && run.HasForeign) run.Uncertain(UncertaintyReason.ForeignEvidence);
            if (run.FindingCount == 0 && run.UnsureCount == 0 && run.Partial) run.Uncertain(UncertaintyReason.PartialEvidence);
        }

        // Rules only record a violation that no gap could excuse, so a violation outranks uncertainty.
        var outcome = rule is UnsupportedRule ? InvariantOutcome.Unsupported :
            run.FindingCount > 0 ? InvariantOutcome.Fail :
            run.UnsureCount > 0 ? InvariantOutcome.Inconclusive : InvariantOutcome.Pass;
        var counterexample = explain && run.Findings.Count > 0
            ? CounterexampleBuilder.Build(rule, trace, run.Findings[0], limits.MaxCounterexampleWork, ct) : null;
        var violations = run.Findings.Select(f => new InvariantViolation(f.Code,
            f.Trigger.WorkspaceId == trace.WorkspaceId ? f.Trigger.EventId : null,
            Array.AsReadOnly(f.Context.Concat(f.Incriminating).DistinctBy(x => x.EventId).OrderBy(x => x.Sequence)
                .Select(x => x.EventId).ToArray()), f.Observed, f.Bound)).ToArray();
        return new(rule, outcome, run.Applicable, violations, run.FindingCount, run.Unsure.ToArray(), run.UnsureCount, counterexample);
    }
}
