using System.Text.Json;

namespace ChronicleGate.Invariants;

public sealed record PrecedenceOptions
{
    /// <summary>Fields that must be equal on both events (and on a revocation), for example the refund reference.</summary>
    public IReadOnlyList<string>? MatchFields { get; init; }
    /// <summary>A symbol field the antecedent must hold, for example decision = approved.</summary>
    public string? ConditionField { get; init; }
    public string? ConditionValue { get; init; }
    /// <summary>Separation of duties: the two events need different known actors.</summary>
    public bool DistinctActors { get; init; }
    /// <summary>Each antecedent authorizes at most one consequent.</summary>
    public bool SingleUse { get; init; }
    /// <summary>Quantity on both events; the antecedent must cover the consequent.</summary>
    public string? CoverageField { get; init; }
    /// <summary>An event type that, between the two, cancels the antecedent.</summary>
    public string? RevocationType { get; init; }
    /// <summary>Maximum elapsed time using recorded timestamps, in whole seconds.</summary>
    public int? MaxElapsedSeconds { get; init; }
}

/// <summary>Within a subject, every consequent is preceded by a qualifying antecedent in recorded order,
/// for example an approval before its refund. Timestamps never establish order.</summary>
public sealed class PrecedenceRule : InvariantRule
{
    public PrecedenceRule(string ruleId, InvariantSeverity severity, string antecedentType, string consequentType,
        PrecedenceOptions? options = null) : base(ruleId, severity)
    {
        options ??= new();
        AntecedentType = Name(antecedentType, "antecedentType");
        ConsequentType = Name(consequentType, "consequentType");
        MatchFields = options.MatchFields is null ? [] : Names(options.MatchFields, "matchFields");
        ConditionField = OptionalName(options.ConditionField, "conditionField");
        ConditionValue = OptionalName(options.ConditionValue, "conditionValue");
        CoverageField = OptionalName(options.CoverageField, "coverageField");
        RevocationType = OptionalName(options.RevocationType, "revocationType");
        DistinctActors = options.DistinctActors;
        SingleUse = options.SingleUse;
        MaxElapsedSeconds = options.MaxElapsedSeconds;
        if (MaxElapsedSeconds is < 1) throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, "maxElapsedSeconds");
        if ((ConditionField is null) != (ConditionValue is null))
            throw new RuleDefinitionException(RuleDefinitionError.ContradictoryDefinition, "conditionField");
        if (AntecedentType == ConsequentType || RevocationType == AntecedentType || RevocationType == ConsequentType)
            throw new RuleDefinitionException(RuleDefinitionError.ContradictoryDefinition, "antecedentType");
    }

    public string AntecedentType { get; }
    public string ConsequentType { get; }
    public IReadOnlyList<string> MatchFields { get; }
    public string? ConditionField { get; }
    public string? ConditionValue { get; }
    public bool DistinctActors { get; }
    public bool SingleUse { get; }
    public string? CoverageField { get; }
    public string? RevocationType { get; }
    public int? MaxElapsedSeconds { get; }
    public override InvariantKind Kind => InvariantKind.Precedence;
    internal override IEnumerable<string> EvidenceFields =>
        MatchFields.Concat(new[] { ConditionField, CoverageField }.OfType<string>()).Distinct();
    internal override IEnumerable<string> Vocabulary => ConditionValue is null ? [] : [ConditionValue];
    internal override bool NeedsTime => MaxElapsedSeconds is not null;

    // Exactly one of: qualifies (both null), certainly rejected, or unresolved.
    private readonly record struct Edge(ViolationCode? Rejected, UncertaintyReason? Unresolved);

    private sealed class Subject
    {
        internal readonly List<EvidenceEvent> Antecedents = [], Consequents = [], Revocations = [];
    }

    internal override void Evaluate(RuleRun run)
    {
        var subjects = new Dictionary<Guid, Subject>();
        foreach (var e in run.Local)
        {
            run.Spend();
            if (e.Type != AntecedentType && e.Type != ConsequentType && e.Type != RevocationType) continue;
            if (!subjects.TryGetValue(e.SubjectId, out var subject)) subjects.Add(e.SubjectId, subject = new());
            if (e.Type == AntecedentType) subject.Antecedents.Add(e);
            else if (e.Type == RevocationType) subject.Revocations.Add(e);
            else
            {
                subject.Consequents.Add(e);
                run.Applicable++;
            }
        }
        foreach (var subject in subjects.Values) Evaluate(run, subject);
    }

    private void Evaluate(RuleRun run, Subject subject)
    {
        var count = subject.Antecedents.Count;
        // Two bipartite matchings grow together. `certain` uses only qualifying pairs; `possible` also
        // uses unresolved ones. Augmenting paths make single-use assignment exact, not greedy.
        var certain = new List<int>[subject.Consequents.Count];
        var possible = new List<int>[subject.Consequents.Count];
        var certainOwner = Enumerable.Repeat(-1, count).ToArray();
        var possibleOwner = Enumerable.Repeat(-1, count).ToArray();
        for (var c = 0; c < subject.Consequents.Count; c++)
        {
            var consequent = subject.Consequents[c];
            certain[c] = [];
            possible[c] = [];
            var related = new List<EvidenceEvent>();
            ViolationCode? rejection = null;
            UncertaintyReason? gap = null;
            for (var a = 0; a < count; a++)
            {
                run.Spend();
                var antecedent = subject.Antecedents[a];
                var match = Match(antecedent, consequent, run);
                if (match is false) continue; // A certain mismatch concerns something else.
                related.Add(antecedent);
                var edge = match is null ? new Edge(null, MatchGap(antecedent, consequent))
                    : Judge(run, subject, antecedent, consequent, related);
                if (edge.Rejected is { } code)
                {
                    // The furthest-progressed failure explains best; enum order runs least to most qualified.
                    if (rejection is null || code > rejection) rejection = code;
                    continue;
                }
                possible[c].Add(a);
                if (edge.Unresolved is { } reason) gap ??= reason;
                else certain[c].Add(a);
            }

            var satisfied = SingleUse ? Augment(run, c, certain, certainOwner, new bool[count]) : certain[c].Count > 0;
            var reached = new bool[count];
            var conceivable = SingleUse ? Augment(run, c, possible, possibleOwner, reached) : possible[c].Count > 0;
            if (satisfied) continue;
            if (run.Partial) run.Uncertain(UncertaintyReason.PartialEvidence, consequent);
            // With no gap of its own, an earlier consequent's unresolved pairing is what leaves this one open.
            else if (conceivable) run.Uncertain(gap ?? UncertaintyReason.UnknownValue, consequent);
            else if (possible[c].Count > 0)
            {
                // The failed search reached exactly the antecedents this consequent competes for and the
                // earlier consequents holding them: one more consequent than there are antecedents.
                var used = Enumerable.Range(0, count).Where(i => reached[i]).ToArray();
                var rivals = used.Select(i => possibleOwner[i]).Distinct().Order().Select(i => subject.Consequents[i]);
                var antecedents = used.Select(i => subject.Antecedents[i]).ToArray();
                // Revocations can be why a rival could not use another antecedent, so they stay as context.
                var revocations = subject.Revocations.Where(r => antecedents.Concat(related).Any(x =>
                    x.Type == AntecedentType && Match(x, r, run) is not false));
                run.Violate(ViolationCode.AntecedentAlreadyUsed, consequent, rivals,
                    related.Concat(antecedents).Concat(revocations).DistinctBy(x => x.EventId));
            }
            else run.Violate(rejection ?? ViolationCode.MissingAntecedent, consequent, context: related.DistinctBy(x => x.EventId));
        }
    }

    private static bool Augment(RuleRun run, int consequent, List<int>[] edges, int[] owner, bool[] visited)
    {
        foreach (var a in edges[consequent])
        {
            run.Spend();
            if (visited[a]) continue;
            visited[a] = true;
            if (owner[a] >= 0 && !Augment(run, owner[a], edges, owner, visited)) continue;
            owner[a] = consequent;
            return true;
        }
        return false;
    }

    // True: all equal. False: at least one certain difference. Null: cannot tell.
    private bool? Match(EvidenceEvent left, EvidenceEvent right, RuleRun run)
    {
        bool? result = true;
        foreach (var field in MatchFields)
        {
            run.Spend();
            if (RuleRun.TryRead(left, field, out var a) is not null || RuleRun.TryRead(right, field, out var b) is not null ||
                a.GetType() != b.GetType()) result = null;
            else if (a != b) return false;
        }
        return result;
    }

    private UncertaintyReason MatchGap(EvidenceEvent left, EvidenceEvent right)
    {
        foreach (var field in MatchFields)
            if ((RuleRun.TryRead(left, field, out _) ?? RuleRun.TryRead(right, field, out _)) is { } gap) return gap;
        return UncertaintyReason.TypeMismatch;
    }

    private Edge Judge(RuleRun run, Subject subject, EvidenceEvent antecedent, EvidenceEvent consequent, List<EvidenceEvent> related)
    {
        UncertaintyReason? gap = null;
        // A certain rejection wins over any gap: no missing detail could rescue this pair.
        if (!run.Ordered) gap = UncertaintyReason.OrderingUnverified;
        else if (antecedent.Sequence > consequent.Sequence) return new(ViolationCode.AntecedentAfterConsequent, null);

        if (ConditionField is not null)
        {
            var missing = RuleRun.TryRead(antecedent, ConditionField, out var value);
            if (missing is not null) gap ??= missing;
            else if (value is not EvidenceValue.Symbol symbol) gap ??= UncertaintyReason.TypeMismatch;
            else if (symbol.Name != ConditionValue) return new(ViolationCode.AntecedentConditionNotMet, null);
        }
        if (DistinctActors)
        {
            if (antecedent.ActorId is null || consequent.ActorId is null) gap ??= UncertaintyReason.MissingActor;
            else if (antecedent.ActorId == consequent.ActorId) return new(ViolationCode.AntecedentSameActor, null);
        }
        if (CoverageField is not null)
        {
            var missing = RuleRun.TryQuantity(antecedent, CoverageField, out var granted) ??
                RuleRun.TryQuantity(consequent, CoverageField, out var _);
            RuleRun.TryQuantity(consequent, CoverageField, out var needed);
            if (missing is not null) gap ??= missing;
            else if (granted.Currency != needed.Currency) gap ??= granted.Currency is null || needed.Currency is null
                ? UncertaintyReason.TypeMismatch : UncertaintyReason.CurrencyMismatch;
            else if (granted.Value < needed.Value) return new(ViolationCode.AntecedentInsufficient, null);
        }
        foreach (var revocation in subject.Revocations)
        {
            run.Spend();
            if (run.Ordered && (revocation.Sequence < antecedent.Sequence || revocation.Sequence > consequent.Sequence)) continue;
            var match = Match(antecedent, revocation, run);
            if (match is false) continue;
            related.Add(revocation);
            if (match is true && run.Ordered) return new(ViolationCode.AntecedentRevoked, null);
            gap ??= match is null ? MatchGap(antecedent, revocation) : UncertaintyReason.OrderingUnverified;
        }
        if (MaxElapsedSeconds is int max)
        {
            if (antecedent.OccurredAt is not { } from || consequent.OccurredAt is not { } to) gap ??= UncertaintyReason.MissingTimestamp;
            else if (to < from) gap ??= UncertaintyReason.ClockConflict; // Recorded order and clocks disagree.
            else if (to - from > TimeSpan.FromSeconds(max)) return new(ViolationCode.AntecedentExpired, null);
        }
        return new(null, gap);
    }

    internal override void WriteBody(Utf8JsonWriter w)
    {
        w.WriteString("antecedentType", AntecedentType);
        w.WriteString("consequentType", ConsequentType);
        if (MatchFields.Count > 0) WriteNames(w, "matchFields", MatchFields);
        if (ConditionField is not null)
        {
            w.WriteString("conditionField", ConditionField);
            w.WriteString("conditionValue", ConditionValue);
        }
        if (DistinctActors) w.WriteBoolean("distinctActors", true);
        if (SingleUse) w.WriteBoolean("singleUse", true);
        if (CoverageField is not null) w.WriteString("coverageField", CoverageField);
        if (RevocationType is not null) w.WriteString("revocationType", RevocationType);
        if (MaxElapsedSeconds is int seconds) w.WriteNumber("maxElapsedSeconds", seconds);
    }
}
