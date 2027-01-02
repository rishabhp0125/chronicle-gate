namespace ChronicleGate.Invariants.Solver;

public enum SymbolicBlockReason
{
    ConcreteGateBlocked, WrongWorkspace, WrongCandidate, WrongRuleSet, WrongWorkflow, NoHardRules, DepthNotReached,
    Violated, Inconclusive, Unsupported, NotExercised
}

public sealed record SymbolicBlock(SymbolicBlockReason Reason, string? RuleId = null);

/// <summary>Adds a symbolic search to an existing hard-gate result. It can only add blocks, never remove one.</summary>
public sealed class SymbolicAdmission
{
    private SymbolicAdmission(SymbolicBlock[] blocks) => Blocks = Array.AsReadOnly(blocks);

    public IReadOnlyList<SymbolicBlock> Blocks { get; }
    public bool Admissible => Blocks.Count == 0;

    /// <param name="workflowDigest">The declaration the caller reviewed for this candidate.</param>
    /// <param name="requiredDepth">The run length the caller needs checked. A shorter search blocks unless the
    /// declared workflow has no longer run.</param>
    public static SymbolicAdmission Evaluate(HardConstraintResult gate, SymbolicSearchResult search, string workflowDigest, int requiredDepth)
    {
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(search);
        ArgumentException.ThrowIfNullOrEmpty(workflowDigest);
        ArgumentOutOfRangeException.ThrowIfLessThan(requiredDepth, 1);
        var blocks = new List<SymbolicBlock>();
        if (!gate.Admissible) blocks.Add(new(SymbolicBlockReason.ConcreteGateBlocked));
        SymbolicBlockReason? mismatch = search.WorkspaceId != gate.WorkspaceId ? SymbolicBlockReason.WrongWorkspace
            : search.CandidateId != gate.CandidateId ? SymbolicBlockReason.WrongCandidate
            : search.RuleSetDigest != gate.RuleSetDigest ? SymbolicBlockReason.WrongRuleSet
            : search.WorkflowDigest != workflowDigest ? SymbolicBlockReason.WrongWorkflow : null;
        if (mismatch is { } wrong)
        {
            blocks.Add(new(wrong)); // A search of something else says nothing here.
            return new(blocks.ToArray());
        }
        if (search.Results.Count == 0) blocks.Add(new(SymbolicBlockReason.NoHardRules));
        foreach (var result in search.Results)
        {
            SymbolicBlockReason? reason = result.Outcome switch
            {
                SymbolicOutcome.ViolationFound => SymbolicBlockReason.Violated,
                SymbolicOutcome.Unsupported => SymbolicBlockReason.Unsupported,
                SymbolicOutcome.NoViolationWithinBounds => !result.Exercised ? SymbolicBlockReason.NotExercised
                    : result.CheckedDepth < requiredDepth && !search.AllPathsTerminated ? SymbolicBlockReason.DepthNotReached : null,
                _ => SymbolicBlockReason.Inconclusive
            };
            if (reason is { } blocked) blocks.Add(new(blocked, result.RuleId));
        }
        return new(blocks.ToArray());
    }
}
