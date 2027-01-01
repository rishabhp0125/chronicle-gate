namespace ChronicleGate.Invariants;

/// <summary>An event without identity; the explorer assigns deterministic IDs and order.</summary>
public sealed record ModelEvent(string Type, Guid SubjectId, Guid? ActorId, IReadOnlyDictionary<string, EvidenceValue> Fields);

public sealed record ModelStep<TState>(TState State, IReadOnlyList<ModelEvent> Events);

/// <summary>A registered deterministic synthetic workflow. Apply must be pure: no I/O, clock or randomness,
/// and no mutation of the given state.</summary>
public interface IWorkflowModel<TState, TAction>
{
    TState Initial { get; }
    /// <summary>The finite action alphabet, in a stable order.</summary>
    IReadOnlyList<TAction> Actions { get; }
    /// <summary>A stable name in the symbol grammar, used in the reported path.</summary>
    string Describe(TAction action);
    /// <summary>Null means the action is denied or not enabled in this state.</summary>
    ModelStep<TState>? Apply(TState state, TAction action);
}

public sealed record ExplorationBounds
{
    public static ExplorationBounds Default { get; } = new();
    public const int MaxActions = 32;

    public int MaxDepth { get; init => field = In(value, 1, 12); } = 5;
    public int MaxPaths { get; init => field = In(value, 1, 200_000); } = 20_000;
    /// <summary>Evaluation steps summed over all actions, paths and rules.</summary>
    public long MaxTotalWork { get; init => field = In(value, 1, 1_000_000_000); } = 50_000_000;
    /// <summary>Event references held at once by the current and next search level, which bounds memory.</summary>
    public int MaxRetainedEvents { get; init => field = (int)In(value, 1, 2_000_000); } = 250_000;

    private static int In(int value, int min, int max) => (int)In((long)value, min, max);
    private static long In(long value, long min, long max) => value >= min && value <= max ? value
        : throw new ArgumentOutOfRangeException(nameof(value), "Exploration bound outside the supported range.");
}

public enum ExplorationOutcome { ViolationFound, NoViolationWithinBounds, Inconclusive }

/// <summary>Why a result is Inconclusive. The first four stop the search; the last two do not.</summary>
public enum ExplorationLimit { None, Paths, EventsPerPath, TotalWork, RetainedEvents, UncertainEvidence, NoHardRules }

public sealed class ExplorationResult
{
    internal ExplorationResult(InvariantRuleSet rules, Guid candidate, ExplorationBounds bounds, ExplorationOutcome outcome,
        ExplorationLimit limit, int paths, int completedDepth, bool exhausted, IEnumerable<string> exercised, string[] actions, VerificationReport? violation)
    {
        WorkspaceId = rules.WorkspaceId;
        RuleSetDigest = rules.Digest;
        CandidateId = candidate;
        Bounds = bounds;
        Outcome = outcome;
        Limit = limit;
        PathsExplored = paths;
        CompletedDepth = completedDepth;
        AllPathsTerminated = exhausted;
        ExercisedRuleIds = Array.AsReadOnly(exercised.Order(StringComparer.Ordinal).ToArray());
        ViolatingActions = Array.AsReadOnly(actions);
        Violation = violation;
    }

    public Guid WorkspaceId { get; }
    public string RuleSetDigest { get; }
    public Guid CandidateId { get; }
    public ExplorationBounds Bounds { get; }
    public ExplorationOutcome Outcome { get; }
    public ExplorationLimit Limit { get; }
    public int PathsExplored { get; }
    /// <summary>Every enabled action sequence up to this length was checked. Longer ones were not.</summary>
    public int CompletedDepth { get; }
    /// <summary>No enabled action remained anywhere, so the finite model has no longer behavior.</summary>
    public bool AllPathsTerminated { get; }
    public IReadOnlyList<string> ExercisedRuleIds { get; }
    /// <summary>A shortest violating action sequence for this model and alphabet; empty if none was found.</summary>
    public IReadOnlyList<string> ViolatingActions { get; }
    public VerificationReport? Violation { get; }
}

/// <summary>Explicit-state breadth-first checking of hard rules over every action sequence up to a bound.
/// This is bounded enumeration, not symbolic solving or a proof: it covers only the supplied model, its
/// finite actions and CompletedDepth. States are not merged, because rules depend on the whole path.
/// Reaching a limit returns Inconclusive. Cancellation instead throws and returns no result; it is checked
/// before every action and during rule evaluation, but cannot interrupt the model's own code.</summary>
public static class BoundedExplorer
{
    public static ExplorationResult Explore<TState, TAction>(Guid authorizedWorkspaceId, InvariantRuleSet rules,
        IWorkflowModel<TState, TAction> model, Guid candidateId, ExplorationBounds? bounds = null,
        VerificationLimits? limits = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(model);
        if (authorizedWorkspaceId == Guid.Empty || rules.WorkspaceId != authorizedWorkspaceId || candidateId == Guid.Empty)
            throw new ArgumentException("Rules must belong to the authorized workspace and a candidate is required.");
        bounds ??= ExplorationBounds.Default;
        limits ??= VerificationLimits.Default;
        var actions = model.Actions.ToArray();
        var names = actions.Select(model.Describe).ToArray();
        if (actions.Length is < 1 or > ExplorationBounds.MaxActions || names.Any(x => !InvariantNames.Valid(x)) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new ArgumentException("Model actions must be bounded and uniquely named.", nameof(model));
        var hard = rules.Rules.Where(x => x.Severity == InvariantSeverity.Hard).ToArray();

        var exercised = new HashSet<string>(StringComparer.Ordinal);
        // No hard rule means nothing was checked, which must not read as a clean result.
        var doubt = hard.Length == 0 ? ExplorationLimit.NoHardRules : ExplorationLimit.None;
        var paths = 0;
        var maxEvents = Math.Min(limits.MaxEvents, EvidenceTrace.MaxEvents);
        var total = new WorkBudget(bounds.MaxTotalWork);
        ExplorationResult Finish(ExplorationOutcome outcome, ExplorationLimit limit, int depth, bool exhausted,
            string[] path, VerificationReport? report) =>
            new(rules, candidateId, bounds, outcome, limit, paths, depth, exhausted, exercised, path, report);
        ExplorationResult Stop(ExplorationLimit limit, int depth) =>
            Finish(ExplorationOutcome.Inconclusive, limit, depth - 1, false, [], null);
        ExplorationResult Complete(int depth, bool exhausted) => Finish(doubt == ExplorationLimit.None
            ? ExplorationOutcome.NoViolationWithinBounds : ExplorationOutcome.Inconclusive, doubt, depth, exhausted, [], null);

        var frontier = new List<(TState State, EvidenceEvent[] Events, int[] Path)> { (model.Initial, [], []) };
        long frontierEvents = 0;
        for (var depth = 1; depth <= bounds.MaxDepth; depth++)
        {
            var next = new List<(TState, EvidenceEvent[], int[])>();
            long nextEvents = 0;
            var anyEnabled = false;
            foreach (var (state, events, path) in frontier)
                for (var a = 0; a < actions.Length; a++)
                {
                    ct.ThrowIfCancellationRequested();
                    try { total.Spend(ct); }
                    catch (WorkLimitException) { return Stop(ExplorationLimit.TotalWork, depth); }
                    if (model.Apply(state, actions[a]) is not { } step) continue;
                    if (paths == bounds.MaxPaths) return Stop(ExplorationLimit.Paths, depth);
                    // Checked before anything is copied, so an oversized step is a limit and not an exception.
                    var length = (long)events.Length + step.Events.Count;
                    if (length > maxEvents) return Stop(ExplorationLimit.EventsPerPath, depth);
                    var retain = depth < bounds.MaxDepth; // The last level is never expanded.
                    if (retain && frontierEvents + nextEvents + length > bounds.MaxRetainedEvents)
                        return Stop(ExplorationLimit.RetainedEvents, depth);
                    paths++;
                    anyEnabled = true;
                    var extended = events.Concat(step.Events.Select((e, i) => new EvidenceEvent(
                        new Guid(events.Length + i + 1, 0, 0, [0xce, 0, 0, 0, 0, 0, 0, 0]), authorizedWorkspaceId,
                        events.Length + i + 1, e.Type, e.SubjectId, e.ActorId, null, e.Fields))).ToArray();
                    int[] taken = [.. path, a];
                    var trace = new EvidenceTrace(authorizedWorkspaceId, extended, EvidenceCompleteness.Complete,
                        EvidenceOrdering.RecordedSequence, EvidenceProvenance.Simulated, candidateId);
                    foreach (var rule in hard)
                    {
                        var result = InvariantVerifier.Evaluate(rule, trace, limits, false, ct, total);
                        if (result.ApplicableEvents > 0) exercised.Add(rule.RuleId);
                        // A recorded violation is certain even if the budget ran out while finding it. Explaining
                        // it uses the separate per-report limits.
                        if (result.Outcome == InvariantOutcome.Fail)
                            return Finish(ExplorationOutcome.ViolationFound, ExplorationLimit.None, depth - 1, false,
                                taken.Select(x => names[x]).ToArray(),
                                InvariantVerifier.Verify(authorizedWorkspaceId, rules, trace, limits, ct));
                        if (total.Exhausted) return Stop(ExplorationLimit.TotalWork, depth);
                        if (result.Outcome != InvariantOutcome.Pass) doubt = ExplorationLimit.UncertainEvidence;
                    }
                    if (!retain) continue;
                    next.Add((step.State, extended, taken));
                    nextEvents += length;
                }
            if (!anyEnabled) return Complete(depth, true);
            frontier = next;
            frontierEvents = nextEvents;
        }
        return Complete(bounds.MaxDepth, false);
    }
}
