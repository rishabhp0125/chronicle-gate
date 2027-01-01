namespace ChronicleGate.Invariants;

public enum InvariantOutcome { Pass, Fail, Inconclusive, Unsupported }
public enum InvariantSeverity { Advisory, Hard }

public enum InvariantKind
{
    FieldBound, AggregateBound, Membership, StateTransition, Uniqueness, SubjectConsistency,
    TenantBoundary, ActorConstraint, Precedence, Unsupported
}

public enum ViolationCode
{
    BoundViolated, AggregateExceeded, SymbolNotPermitted, IllegalTransition, StateDiscontinuity,
    DuplicateKey, InconsistentValue, ForeignWorkspaceEvent, ForeignResourceReference,
    RoleNotPermitted, NotAuthorized,
    MissingAntecedent, AntecedentAfterConsequent, AntecedentConditionNotMet, AntecedentSameActor,
    AntecedentInsufficient, AntecedentRevoked, AntecedentExpired, AntecedentAlreadyUsed
}

public enum UncertaintyReason
{
    PartialEvidence, MissingField, UnknownValue, TypeMismatch, CurrencyMismatch, NegativeQuantity,
    MissingActor, MissingTimestamp, ClockConflict, OrderingUnverified, ForeignEvidence,
    EventLimit, WorkLimit, UnsupportedRule
}

/// <summary>An exact integer or money quantity. Currency is null for plain integers.</summary>
public readonly record struct Quantity(Int128 Value, string? Currency);

/// <summary>Fixed-vocabulary violation evidence. Event IDs are opaque references in the authorized
/// workspace; a foreign event is reported with a null trigger so its ID is never disclosed.</summary>
public sealed record InvariantViolation(ViolationCode Code, Guid? TriggerEventId, IReadOnlyList<Guid> RelatedEventIds,
    Quantity? Observed = null, Quantity? Bound = null);

public sealed record InvariantUncertainty(UncertaintyReason Reason, Guid? EventId = null);

public sealed class InvariantResult
{
    internal InvariantResult(InvariantRule rule, InvariantOutcome outcome, int applicable,
        InvariantViolation[] violations, int violationCount, InvariantUncertainty[] uncertainties, int uncertaintyCount,
        Counterexample? counterexample)
    {
        RuleId = rule.RuleId;
        Kind = rule.Kind;
        Severity = rule.Severity;
        Outcome = outcome;
        ApplicableEvents = applicable;
        Violations = Array.AsReadOnly(violations);
        ViolationCount = violationCount;
        Uncertainties = Array.AsReadOnly(uncertainties);
        UncertaintyCount = uncertaintyCount;
        Counterexample = counterexample;
    }

    public string RuleId { get; }
    public InvariantKind Kind { get; }
    public InvariantSeverity Severity { get; }
    public InvariantOutcome Outcome { get; }

    /// <summary>Events the rule actually constrained. Zero with Pass means the rule was not exercised.</summary>
    public int ApplicableEvents { get; }
    /// <summary>Recorded details, capped by the limits; ViolationCount is the number found.</summary>
    public IReadOnlyList<InvariantViolation> Violations { get; }
    public int ViolationCount { get; }
    public IReadOnlyList<InvariantUncertainty> Uncertainties { get; }
    public int UncertaintyCount { get; }

    /// <summary>For the first violation. Null if none, or if the work limit prevented a reproduced one.</summary>
    public Counterexample? Counterexample { get; }
}

/// <summary>Deterministic limits. Work is counted in evaluation steps, never wall-clock time, so the
/// same inputs always stop at the same point.</summary>
public sealed record VerificationLimits
{
    public static VerificationLimits Default { get; } = new();

    public int MaxEvents { get; init => field = In(value, 1, EvidenceTrace.MaxEvents); } = 256;
    public int MaxWorkPerRule { get; init => field = In(value, 1, 10_000_000); } = 200_000;
    public int MaxCounterexampleWork { get; init => field = In(value, 1, 10_000_000); } = 1_000_000;
    public int MaxDetailsPerRule { get; init => field = In(value, 1, 100); } = 16;

    private static int In(int value, int min, int max) => value >= min && value <= max ? value
        : throw new ArgumentOutOfRangeException(nameof(value), "Verification limit outside the supported range.");
}

/// <summary>Only the verifier constructs reports, so consumers cannot forge a passing result through this type.</summary>
public sealed class VerificationReport
{
    internal VerificationReport(EvidenceTrace trace, InvariantRuleSet rules, VerificationLimits limits, InvariantResult[] results)
    {
        WorkspaceId = trace.WorkspaceId;
        CandidateId = trace.CandidateId;
        ScenarioId = trace.ScenarioId;
        RuleSetId = rules.RuleSetId;
        RuleSetDigest = rules.Digest;
        EvidenceDigest = trace.Digest;
        EventsDigest = trace.EventsDigest();
        EventCount = trace.Events.Count;
        Completeness = trace.Completeness;
        Ordering = trace.Ordering;
        Provenance = trace.Provenance;
        Limits = limits;
        Results = Array.AsReadOnly(results);
    }

    public int EngineVersion => InvariantVerifier.Version;
    public Guid WorkspaceId { get; }
    public Guid? CandidateId { get; }
    public string? ScenarioId { get; }
    public Guid RuleSetId { get; }
    public string RuleSetDigest { get; }
    public string EvidenceDigest { get; }
    /// <summary>Events only, without the scenario or candidate statement.</summary>
    public string EventsDigest { get; }
    public int EventCount { get; }
    public EvidenceCompleteness Completeness { get; }
    public EvidenceOrdering Ordering { get; }
    public EvidenceProvenance Provenance { get; }
    public VerificationLimits Limits { get; }
    public IReadOnlyList<InvariantResult> Results { get; }

    /// <summary>Fail dominates, then Unsupported, then Inconclusive. An empty rule set cannot exist.</summary>
    public InvariantOutcome Outcome =>
        Results.Any(x => x.Outcome == InvariantOutcome.Fail) ? InvariantOutcome.Fail :
        Results.Any(x => x.Outcome == InvariantOutcome.Unsupported) ? InvariantOutcome.Unsupported :
        Results.Any(x => x.Outcome == InvariantOutcome.Inconclusive) ? InvariantOutcome.Inconclusive : InvariantOutcome.Pass;
}
