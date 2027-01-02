using System.Numerics;
using ChronicleGate.Invariants;

namespace ChronicleGate.Tests;

// Reference semantics written from docs/INVARIANTS.md, by direct quantification over fully known evidence.
// It reads rule definitions and raw events only. It never calls the verifier, explorer or solver.
internal static class Oracle
{
    internal static bool Violated(InvariantRule rule, Guid workspace, IReadOnlyList<EvidenceEvent> events)
    {
        EvidenceEvent[] Of(string? type) => events.Where(x => x.Type == type).ToArray();
        bool Pairs(EvidenceEvent[] items, Func<EvidenceEvent, EvidenceEvent, bool> bad) =>
            items.Any(a => items.Any(b => a.Sequence < b.Sequence && bad(a, b)));
        switch (rule)
        {
            case FieldBoundRule r:
                return Of(r.EventType).Any(e => !Holds(Number(e, r.Field), r.Comparison,
                    r.Bound.Constant is { } c ? (BigInteger)c.Value : Number(e, r.Bound.Field!)));
            case AggregateBoundRule r:
                object Group(EvidenceEvent e) => r.GroupBy is null ? e.SubjectId : e.Fields[r.GroupBy];
                // Running scope: cut the history after each contributing event. Final scope: one cut at the end.
                var cuts = r.Scope == AggregateScope.EveryPrefix ? Of(r.EventType).Select(x => x.Sequence) : [long.MaxValue];
                return cuts.Any(cut => Of(r.EventType).Where(x => x.Sequence <= cut).GroupBy(Group).Any(g =>
                    Sum(g.Select(e => r.AmountField is null ? 1 : Number(e, r.AmountField))) >
                    (r.Limit.Constant is { } c ? (BigInteger)c.Value
                        : Sum(Of(r.LimitEventType).Where(x => x.Sequence <= cut && Group(x).Equals(g.Key)).Select(e => Number(e, r.Limit.Field!))))));
            case MembershipRule r:
                return Of(r.EventType).Any(e => r.Symbols.Contains(Name(e, r.Field)) == (r.Mode == MembershipMode.NoneOf));
            case StateTransitionRule r:
                return Of(r.EventType).GroupBy(x => x.SubjectId).Any(g =>
                {
                    var moves = g.OrderBy(x => x.Sequence).ToArray();
                    return moves.Select((e, i) => (Prior: i == 0 ? r.InitialState : Name(moves[i - 1], r.StateField), e)).Any(x =>
                        r.FromField is not null && Name(x.e, r.FromField) != x.Prior ||
                        !r.Transitions.Any(t => t.From == x.Prior && t.To == Name(x.e, r.StateField)));
                });
            case UniquenessRule r:
                return Pairs(Of(r.EventType), (a, b) => (r.Scope == UniquenessScope.Workspace || a.SubjectId == b.SubjectId) &&
                    r.KeyFields.All(f => a.Fields[f].Equals(b.Fields[f])));
            case SubjectConsistencyRule r:
                return Pairs(events.Where(x => r.EventTypes.Contains(x.Type)).ToArray(), (a, b) =>
                    a.SubjectId == b.SubjectId && !a.Fields[r.Field].Equals(b.Fields[r.Field]));
            case TenantBoundaryRule r:
                return events.Any(e => e.WorkspaceId != workspace || r.ResourceFields.Any(f => f.EventType == e.Type &&
                    ((EvidenceValue.Reference)e.Fields[f.Field]).Id != workspace));
            case ActorConstraintRule r:
                return Of(r.EventType).Any(e => r.RoleField is not null && !r.AllowedRoles.Contains(Name(e, r.RoleField)) ||
                    r.AuthorizedField is not null && e.Fields[r.AuthorizedField] is EvidenceValue.Flag { Value: false });
            case PrecedenceRule r:
                bool Same(EvidenceEvent a, EvidenceEvent b) => a.SubjectId == b.SubjectId && r.MatchFields.All(f => a.Fields[f].Equals(b.Fields[f]));
                bool Authorizes(EvidenceEvent a, EvidenceEvent c) => a.Sequence < c.Sequence && Same(a, c) &&
                    (r.ConditionField is null || Name(a, r.ConditionField) == r.ConditionValue) &&
                    (!r.DistinctActors || a.ActorId != c.ActorId) &&
                    (r.CoverageField is null || Number(a, r.CoverageField) >= Number(c, r.CoverageField)) &&
                    !Of(r.RevocationType).Any(v => v.Sequence > a.Sequence && v.Sequence < c.Sequence && Same(a, v)) &&
                    (r.MaxElapsedSeconds is not int max || (c.OccurredAt!.Value - a.OccurredAt!.Value).TotalSeconds <= max);
                var (granted, needed) = (Of(r.AntecedentType), Of(r.ConsequentType));
                if (!r.SingleUse) return needed.Any(c => !granted.Any(a => Authorizes(a, c)));
                bool Assign(int c, EvidenceEvent[] free) => c == needed.Length ||
                    free.Any(a => Authorizes(a, needed[c]) && Assign(c + 1, free.Where(x => x != a).ToArray()));
                return !Assign(0, granted);
            default: throw new InvalidOperationException("No reference semantics for this kind.");
        }
    }

    internal static bool Applies(InvariantRule rule, IReadOnlyList<EvidenceEvent> events) => rule switch
    {
        FieldBoundRule r => events.Any(x => x.Type == r.EventType),
        AggregateBoundRule r => events.Any(x => x.Type == r.EventType),
        MembershipRule r => events.Any(x => x.Type == r.EventType),
        StateTransitionRule r => events.Any(x => x.Type == r.EventType),
        UniquenessRule r => events.Any(x => x.Type == r.EventType),
        SubjectConsistencyRule r => events.Any(x => r.EventTypes.Contains(x.Type)),
        TenantBoundaryRule => events.Count > 0,
        ActorConstraintRule r => events.Any(x => x.Type == r.EventType),
        PrecedenceRule r => events.Any(x => x.Type == r.ConsequentType),
        _ => false
    };

    internal static bool Holds(BigInteger left, NumericComparison comparison, BigInteger right)
    {
        var sign = left.CompareTo(right);
        return comparison switch
        {
            NumericComparison.AtMost => sign <= 0,
            NumericComparison.LessThan => sign < 0,
            NumericComparison.AtLeast => sign >= 0,
            NumericComparison.GreaterThan => sign > 0,
            NumericComparison.EqualTo => sign == 0,
            NumericComparison.NotEqualTo => sign != 0,
            _ => throw new InvalidOperationException()
        };
    }

    private static BigInteger Sum(IEnumerable<BigInteger> values) => values.Aggregate(BigInteger.Zero, (a, b) => a + b);
    private static BigInteger Number(EvidenceEvent e, string field) => e.Fields[field] is EvidenceValue.Money m ? m.MinorUnits : ((EvidenceValue.Integer)e.Fields[field]).Value;
    private static string Name(EvidenceEvent e, string field) => ((EvidenceValue.Symbol)e.Fields[field]).Name;
}
