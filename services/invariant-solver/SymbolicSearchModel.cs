namespace ChronicleGate.Invariants.Solver;

public enum SymbolicOutcome { NoViolationWithinBounds, ViolationFound, Inconclusive, Unsupported }

public enum SymbolicReason
{
    None,
    /// <summary>The solver's deterministic work limit for one query.</summary>
    ResourceLimit,
    /// <summary>The shared time budget for solver queries. Unlike the work limit it can vary between machines.</summary>
    TimeLimit,
    SolverIncomplete, SolverError,
    /// <summary>The real verifier did not confirm the solver's witness, so it is not reported as a violation.</summary>
    WitnessNotConfirmed,
    /// <summary>The rule kind has no symbolic encoding here.</summary>
    RuleKind,
    /// <summary>The workflow's events do not give the rule the typed, same-currency, nonnegative fields it needs.</summary>
    EvidenceShape
}

public sealed record SymbolicBounds
{
    public static SymbolicBounds Default { get; } = new();

    public int MaxDepth { get; init => field = In(value, 1, 12); } = 5;
    /// <summary>Z3 resource units per query. Deterministic for the pinned solver version.</summary>
    public int MaxResourcePerQuery { get; init => field = In(value, 1, 1_000_000_000); } = 10_000_000;
    /// <summary>Time budget shared by all solver queries of one search, counted from its start. Not a hard limit on
    /// the call: encoding, witness verification and the final garbage collection are not interrupted by it.</summary>
    public int MaxMilliseconds { get; init => field = In(value, 1, 60_000); } = 10_000;

    private static int In(int value, int min, int max) => value >= min && value <= max ? value
        : throw new ArgumentOutOfRangeException(nameof(value), "Symbolic bound outside the supported range.");
}

public sealed record SymbolicStep(string Action, IReadOnlyList<long> ParameterValues);

/// <summary>A concrete run found by the solver and then confirmed by stepping the declared workflow and by the
/// ordinary verifier. Verification holds the usual sanitized counterexample.</summary>
public sealed class SymbolicWitness
{
    internal SymbolicWitness(SymbolicStep[] steps, bool canonical, VerificationReport verification)
    {
        Steps = Array.AsReadOnly(steps);
        IsCanonical = canonical;
        Verification = verification;
    }

    public IReadOnlyList<SymbolicStep> Steps { get; }
    /// <summary>True if this is the first violating run of the shortest length, ordering runs by action
    /// position and then parameter values. False if a limit stopped the reduction; the run is still real.</summary>
    public bool IsCanonical { get; }
    public VerificationReport Verification { get; }
}

public sealed class SymbolicRuleResult
{
    internal SymbolicRuleResult(InvariantRule rule, SymbolicOutcome outcome, SymbolicReason reason, int checkedDepth,
        bool exercised, SymbolicWitness? witness)
    {
        RuleId = rule.RuleId;
        Kind = rule.Kind;
        Outcome = outcome;
        Reason = reason;
        CheckedDepth = checkedDepth;
        Exercised = exercised;
        Witness = witness;
    }

    public string RuleId { get; }
    public InvariantKind Kind { get; }
    public SymbolicOutcome Outcome { get; }
    public SymbolicReason Reason { get; }
    /// <summary>The solver found no violating run of this length or shorter.</summary>
    public int CheckedDepth { get; }
    /// <summary>Some run within the checked depth emits an event the rule constrains. Otherwise no violation is vacuous.</summary>
    public bool Exercised { get; }
    public SymbolicWitness? Witness { get; }
}

/// <summary>Hard rules only. Nothing here is a proof about a real system: it concerns the declared workflow
/// within Bounds, and relies on the encoding and on Z3 for every absence of a violation.</summary>
public sealed class SymbolicSearchResult
{
    internal SymbolicSearchResult(InvariantRuleSet rules, SymbolicWorkflow workflow, Guid candidateId, SymbolicBounds bounds,
        bool terminated, SymbolicRuleResult[] results)
    {
        WorkspaceId = rules.WorkspaceId;
        RuleSetDigest = rules.Digest;
        WorkflowDigest = workflow.Digest;
        CandidateId = candidateId;
        Bounds = bounds;
        AllPathsTerminated = terminated;
        Results = Array.AsReadOnly(results);
    }

    public string SolverVersion => Microsoft.Z3.Version.ToString();
    public Guid WorkspaceId { get; }
    public string RuleSetDigest { get; }
    public string WorkflowDigest { get; }
    public Guid CandidateId { get; }
    public SymbolicBounds Bounds { get; }
    /// <summary>The declared workflow has no longer run than the depth at which the search ended.</summary>
    public bool AllPathsTerminated { get; }
    public IReadOnlyList<SymbolicRuleResult> Results { get; }
}
