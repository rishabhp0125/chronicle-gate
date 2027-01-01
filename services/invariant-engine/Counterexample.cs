namespace ChronicleGate.Invariants;

/// <summary>A small synthetic trace on which the same rule fails with the same code. Identifiers are
/// replaced by ordinals, undeclared symbols by tokens, and fields the rule does not use are dropped;
/// quantities the rule compares are kept because the violation depends on them. It is a witness, not a
/// complete history.</summary>
public sealed class Counterexample
{
    internal Counterexample(ViolationCode code, EvidenceTrace trace, Guid trigger, bool minimal)
    {
        Code = code;
        Trace = trace;
        TriggerEventId = trigger;
        IsMinimal = minimal;
    }

    public ViolationCode Code { get; }
    public EvidenceTrace Trace { get; }
    /// <summary>A sanitized ID inside Trace, not the original event.</summary>
    public Guid TriggerEventId { get; }
    /// <summary>No single incriminating event can be removed without losing the violation. Events that could
    /// have excused it are always kept. False if the work limit stopped the reduction early.</summary>
    public bool IsMinimal { get; }
    public string Digest => Trace.Digest;

    /// <summary>Re-evaluates the rule on this trace alone. Use the rule that produced the counterexample,
    /// or a changed rule to see whether it still rejects the case.</summary>
    public bool Reproduces(InvariantRule rule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return CounterexampleBuilder.Hits(rule, Trace, Code, TriggerEventId,
            new WorkBudget(VerificationLimits.Default.MaxCounterexampleWork), ct);
    }
}

internal static class CounterexampleBuilder
{
    internal static bool Hits(InvariantRule rule, EvidenceTrace trace, ViolationCode code, Guid trigger,
        WorkBudget budget, CancellationToken ct)
    {
        var run = new RuleRun(trace, budget, 1, ct, (code, trigger));
        try { rule.Evaluate(run); }
        catch (WorkLimitException) { }
        return run.TargetHit;
    }

    internal static Counterexample? Build(InvariantRule rule, EvidenceTrace original, Finding finding, int maxWork, CancellationToken ct)
    {
        var budget = new WorkBudget(maxWork);
        var trigger = finding.Trigger.EventId;
        var kept = finding.Context.Concat(finding.Incriminating).Append(finding.Trigger)
            .DistinctBy(x => x.EventId).ToList();
        bool Holds(IEnumerable<EvidenceEvent> events) => Hits(rule, original.With(events), finding.Code, trigger, budget, ct);
        if (!Holds(kept)) return null;

        var removable = finding.Incriminating.Where(x => x.EventId != trigger &&
            finding.Context.All(c => c.EventId != x.EventId)).ToList();
        var minimal = true;
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var candidate in removable.ToArray())
            {
                ct.ThrowIfCancellationRequested();
                if (!Holds(kept.Where(x => x.EventId != candidate.EventId))) continue;
                kept.RemoveAll(x => x.EventId == candidate.EventId);
                removable.Remove(candidate);
                changed = true;
            }
        }
        // After exhaustion every check reports false, so nothing unproven was removed.
        try { budget.Spend(ct); }
        catch (WorkLimitException) { minimal = false; }

        var (trace, sanitizedTrigger) = Sanitize(rule, original, kept, trigger);
        return Hits(rule, trace, finding.Code, sanitizedTrigger, new WorkBudget(maxWork), ct)
            ? new(finding.Code, trace, sanitizedTrigger, minimal) : null;
    }

    private static (EvidenceTrace, Guid) Sanitize(InvariantRule rule, EvidenceTrace original, List<EvidenceEvent> kept, Guid trigger)
    {
        var ids = new Dictionary<Guid, Guid>();
        Guid Id(Guid value)
        {
            if (!ids.TryGetValue(value, out var token)) ids.Add(value, token = new Guid(ids.Count + 1, 0, 0, new byte[8]));
            return token;
        }
        var vocabulary = rule.Vocabulary.ToHashSet(StringComparer.Ordinal);
        var symbols = new Dictionary<string, string>(StringComparer.Ordinal);
        var next = 0;
        string Symbol(string value)
        {
            if (vocabulary.Contains(value)) return value;
            if (symbols.TryGetValue(value, out var token)) return token;
            do token = $"token-{++next}"; while (vocabulary.Contains(token));
            symbols.Add(value, token);
            return token;
        }
        // Every other rule only ever keeps local events whose type it names itself.
        var declaredTypes = rule is TenantBoundaryRule tenant
            ? tenant.ResourceFields.Select(x => x.EventType).ToHashSet(StringComparer.Ordinal) : null;
        var fields = rule.EvidenceFields.ToHashSet(StringComparer.Ordinal);
        var workspace = Id(original.WorkspaceId);
        var ordered = kept.OrderBy(x => x.Sequence).ToArray();
        var origin = ordered.Min(x => x.OccurredAt);
        var epoch = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var events = new EvidenceEvent[ordered.Length];
        for (var i = 0; i < ordered.Length; i++)
        {
            var e = ordered[i];
            if (e.WorkspaceId != original.WorkspaceId)
            {
                // Only the fact that a foreign event was present. Its type, fields, actor and time stay out.
                events[i] = new(Id(e.EventId), Id(e.WorkspaceId), i + 1, "foreign-event", Id(e.SubjectId), null, null,
                    new Dictionary<string, EvidenceValue>());
                continue;
            }
            var values = new Dictionary<string, EvidenceValue>(StringComparer.Ordinal);
            foreach (var name in e.Fields.Keys.Where(fields.Contains).Order(StringComparer.Ordinal))
                values.Add(name, e.Fields[name] switch
                {
                    EvidenceValue.Symbol v => new EvidenceValue.Symbol(Symbol(v.Name)),
                    EvidenceValue.Reference v => new EvidenceValue.Reference(Id(v.Id)),
                    // A tenant rule compares references only, so any other value here is an unneeded payload.
                    _ when rule is TenantBoundaryRule => new EvidenceValue.Unknown(),
                    var v => v
                });
            events[i] = new(Id(e.EventId), Id(e.WorkspaceId), i + 1,
                declaredTypes is null || declaredTypes.Contains(e.Type) ? e.Type : Symbol(e.Type),
                Id(e.SubjectId), e.ActorId is Guid actor ? Id(actor) : null,
                rule.NeedsTime && e.OccurredAt is { } at ? epoch + (at - origin!.Value) : null, values);
        }
        return (new(workspace, events, original.Completeness, original.Ordering, original.Provenance), Id(trigger));
    }
}
