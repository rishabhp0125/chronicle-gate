namespace ChronicleGate.Invariants;

internal sealed class WorkLimitException : Exception;

internal sealed class WorkBudget(long limit, WorkBudget? total = null)
{
    private long used;
    internal bool Exhausted => used > limit;
    internal void Spend(CancellationToken ct)
    {
        if ((used & 0xFF) == 0) ct.ThrowIfCancellationRequested();
        total?.Spend(ct);
        if (++used > limit) throw new WorkLimitException();
    }
}

// Incriminating events caused the violation and may be dropped if it survives without them, most
// dispensable first. Context events could have excused it (limits, approvals) and are never dropped:
// removing them would manufacture a violation that the original evidence does not show.
internal sealed record Finding(ViolationCode Code, EvidenceEvent Trigger, EvidenceEvent[] Incriminating,
    EvidenceEvent[] Context, Quantity? Observed, Quantity? Bound);

internal sealed class RuleRun
{
    private readonly WorkBudget budget;
    private readonly CancellationToken ct;
    private readonly int maxDetails;
    private readonly (ViolationCode Code, Guid EventId)? target;

    internal RuleRun(EvidenceTrace trace, WorkBudget budget, int maxDetails, CancellationToken ct,
        (ViolationCode, Guid)? target = null)
    {
        Trace = trace;
        this.budget = budget;
        this.maxDetails = maxDetails;
        this.ct = ct;
        this.target = target;
        Local = trace.Events.Where(e => e.WorkspaceId == trace.WorkspaceId).ToArray();
    }

    internal EvidenceTrace Trace { get; }
    internal EvidenceEvent[] Local { get; }
    internal bool HasForeign => Local.Length != Trace.Events.Count;
    internal bool Partial => Trace.Completeness != EvidenceCompleteness.Complete;
    internal bool Ordered => Trace.Ordering == EvidenceOrdering.RecordedSequence;
    internal int Applicable { get; set; }
    internal List<Finding> Findings { get; } = [];
    internal int FindingCount { get; private set; }
    internal List<InvariantUncertainty> Unsure { get; } = [];
    internal int UnsureCount { get; private set; }
    internal bool TargetHit { get; private set; }

    internal void Spend() => budget.Spend(ct);

    internal IEnumerable<EvidenceEvent> OfType(string type)
    {
        foreach (var e in Local)
        {
            Spend();
            if (e.Type == type) yield return e;
        }
    }

    internal void Violate(ViolationCode code, EvidenceEvent trigger, IEnumerable<EvidenceEvent>? incriminating = null,
        IEnumerable<EvidenceEvent>? context = null, Quantity? observed = null, Quantity? bound = null)
    {
        FindingCount++;
        if (target is { } t && t.Code == code && t.EventId == trigger.EventId) TargetHit = true;
        if (Findings.Count < maxDetails)
            Findings.Add(new(code, trigger, incriminating?.ToArray() ?? [], context?.ToArray() ?? [], observed, bound));
    }

    internal void Uncertain(UncertaintyReason reason, EvidenceEvent? e = null)
    {
        UnsureCount++;
        // A foreign event ID must not be disclosed to this workspace.
        if (Unsure.Count < maxDetails)
            Unsure.Add(new(reason, e is not null && e.WorkspaceId == Trace.WorkspaceId ? e.EventId : null));
    }

    // Absent and withheld values are evidence gaps, never mismatches or matches.
    internal static UncertaintyReason? TryRead(EvidenceEvent e, string field, out EvidenceValue value)
    {
        if (!e.Fields.TryGetValue(field, out value!)) return UncertaintyReason.MissingField;
        return value is EvidenceValue.Unknown ? UncertaintyReason.UnknownValue : null;
    }

    internal T? Read<T>(EvidenceEvent e, string field) where T : EvidenceValue
    {
        var gap = TryRead(e, field, out var value);
        if (gap is null && value is T typed) return typed;
        Uncertain(gap ?? UncertaintyReason.TypeMismatch, e);
        return null;
    }

    internal static UncertaintyReason? TryQuantity(EvidenceEvent e, string field, out Quantity quantity)
    {
        quantity = default;
        if (TryRead(e, field, out var value) is { } gap) return gap;
        switch (value)
        {
            case EvidenceValue.Integer v: quantity = new(v.Value, null); return null;
            case EvidenceValue.Money v: quantity = new(v.MinorUnits, v.Currency); return null;
            default: return UncertaintyReason.TypeMismatch;
        }
    }

    internal Quantity? ReadQuantity(EvidenceEvent e, string field)
    {
        if (TryQuantity(e, field, out var quantity) is not { } gap) return quantity;
        Uncertain(gap, e);
        return null;
    }
}
