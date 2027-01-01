namespace ChronicleGate.Invariants;

public enum GateBlockReason
{
    NoHardRules, MissingScenario, UnexpectedScenario, UnidentifiedScenario, ReusedEvidence, NotSimulated,
    WrongWorkspace, WrongCandidate, WrongRuleSet,
    Violated, Inconclusive, Unsupported, NotExercised, ExplorationViolation, ExplorationInconclusive
}

public sealed record GateBlock(GateBlockReason Reason, string? ScenarioId = null, string? RuleId = null);

/// <summary>Read-only result for a future optimizer (CG-24): check Admissible before computing any score.
/// Admissible means no hard rule was violated in the supplied evidence. It is not approval and does not
/// activate anything; manual review and activation remain separate.</summary>
public sealed class HardConstraintResult
{
    internal HardConstraintResult(Guid workspaceId, Guid candidateId, InvariantRuleSet rules,
        GateBlock[] blocks, string[] scenarios, int? exploredDepth)
    {
        WorkspaceId = workspaceId;
        CandidateId = candidateId;
        RuleSetId = rules.RuleSetId;
        RuleSetDigest = rules.Digest;
        Blocks = Array.AsReadOnly(blocks);
        ScenarioIds = Array.AsReadOnly(scenarios);
        ExploredDepth = exploredDepth;
    }

    public int EngineVersion => InvariantVerifier.Version;
    public Guid WorkspaceId { get; }
    public Guid CandidateId { get; }
    public Guid RuleSetId { get; }
    public string RuleSetDigest { get; }
    public bool Admissible => Blocks.Count == 0;
    public IReadOnlyList<GateBlock> Blocks { get; }
    public IReadOnlyList<string> ScenarioIds { get; }
    /// <summary>Null if only recorded scenarios were checked.</summary>
    public int? ExploredDepth { get; }
}

/// <summary>Fail-closed: every hard rule must pass in every required scenario, and be exercised somewhere.
/// Missing, mismatched, unknown and unsupported evidence all block. Advisory rules never do. Scenario and
/// candidate identity come from each report's own evidence, never from a label supplied here.</summary>
public static class HardConstraintGate
{
    public const int MaxScenarios = 64;

    public static HardConstraintResult Evaluate(Guid authorizedWorkspaceId, Guid candidateId, InvariantRuleSet rules,
        IReadOnlyCollection<string> requiredScenarioIds, IReadOnlyList<VerificationReport> reports,
        ExplorationResult? exploration = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(requiredScenarioIds);
        ArgumentNullException.ThrowIfNull(reports);
        if (authorizedWorkspaceId == Guid.Empty || candidateId == Guid.Empty || rules.WorkspaceId != authorizedWorkspaceId)
            throw new ArgumentException("An authorized workspace and candidate are required.");
        var required = requiredScenarioIds.Take(MaxScenarios + 1).ToHashSet(StringComparer.Ordinal);
        if (required.Count is < 1 or > MaxScenarios || required.Count != requiredScenarioIds.Count ||
            required.Any(x => !InvariantNames.Valid(x)) || reports.Count > MaxScenarios || reports.Any(x => x is null) ||
            reports.Where(x => x.ScenarioId is not null).GroupBy(x => x.ScenarioId, StringComparer.Ordinal).Any(x => x.Count() > 1))
            throw new ArgumentException("Scenarios must be bounded, named and unique.");

        var blocks = new List<GateBlock>();
        var hard = rules.Rules.Where(x => x.Severity == InvariantSeverity.Hard).Select(x => x.RuleId).ToArray();
        var exercised = new HashSet<string>(StringComparer.Ordinal);
        if (hard.Length == 0) blocks.Add(new(GateBlockReason.NoHardRules));
        foreach (var id in required.Order(StringComparer.Ordinal))
            if (reports.All(x => x.ScenarioId != id)) blocks.Add(new(GateBlockReason.MissingScenario, id));

        // Two scenarios cannot share the same recorded events. Empty runs are exempt: they show only that
        // every step was denied, and the exercise check below still applies.
        var reused = reports.Where(x => x.EventCount > 0).GroupBy(x => x.EventsDigest, StringComparer.Ordinal)
            .Where(x => x.Count() > 1).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var report in reports.OrderBy(x => x.ScenarioId, StringComparer.Ordinal))
        {
            var id = report.ScenarioId;
            if (id is null)
            {
                blocks.Add(new(GateBlockReason.UnidentifiedScenario));
                continue;
            }
            if (!required.Contains(id)) blocks.Add(new(GateBlockReason.UnexpectedScenario, id));
            GateBlockReason? mismatch = report.WorkspaceId != authorizedWorkspaceId ? GateBlockReason.WrongWorkspace
                : report.CandidateId != candidateId ? GateBlockReason.WrongCandidate
                : report.RuleSetDigest != rules.Digest ? GateBlockReason.WrongRuleSet
                : report.Provenance != EvidenceProvenance.Simulated ? GateBlockReason.NotSimulated
                : reused.Contains(report.EventsDigest) ? GateBlockReason.ReusedEvidence : null;
            if (mismatch is { } wrong)
            {
                blocks.Add(new(wrong, id)); // Evidence about something else proves nothing here.
                continue;
            }
            foreach (var result in report.Results.Where(x => x.Severity == InvariantSeverity.Hard))
            {
                if (result.ApplicableEvents > 0) exercised.Add(result.RuleId);
                GateBlockReason? reason = result.Outcome switch
                {
                    InvariantOutcome.Pass => null,
                    InvariantOutcome.Fail => GateBlockReason.Violated,
                    InvariantOutcome.Unsupported => GateBlockReason.Unsupported,
                    _ => GateBlockReason.Inconclusive
                };
                if (reason is { } blocked) blocks.Add(new(blocked, id, result.RuleId));
            }
        }

        if (exploration is not null)
        {
            if (exploration.WorkspaceId != authorizedWorkspaceId) blocks.Add(new(GateBlockReason.WrongWorkspace));
            else if (exploration.CandidateId != candidateId) blocks.Add(new(GateBlockReason.WrongCandidate));
            else if (exploration.RuleSetDigest != rules.Digest) blocks.Add(new(GateBlockReason.WrongRuleSet));
            else
            {
                exercised.UnionWith(exploration.ExercisedRuleIds);
                if (exploration.Outcome == ExplorationOutcome.Inconclusive) blocks.Add(new(GateBlockReason.ExplorationInconclusive));
                else if (exploration.Outcome == ExplorationOutcome.ViolationFound)
                    foreach (var result in exploration.Violation!.Results.Where(x =>
                        x.Severity == InvariantSeverity.Hard && x.Outcome == InvariantOutcome.Fail))
                        blocks.Add(new(GateBlockReason.ExplorationViolation, null, result.RuleId));
            }
        }
        foreach (var id in hard)
            if (!exercised.Contains(id)) blocks.Add(new(GateBlockReason.NotExercised, null, id));
        return new(authorizedWorkspaceId, candidateId, rules, blocks.ToArray(),
            reports.Select(x => x.ScenarioId).OfType<string>().Order(StringComparer.Ordinal).ToArray(), exploration?.CompletedDepth);
    }
}
