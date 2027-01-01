using ChronicleGate.Invariants;

namespace ChronicleGate.Tests;

// Small trace builder. Event IDs are deterministic so failures are easy to reproduce.
internal sealed class TraceBuilder(Guid workspace)
{
    internal static readonly Guid Workspace = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    internal static readonly Guid Foreign = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    internal static readonly Guid Order = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    internal static readonly Guid Agent = Guid.Parse("dddddddd-0000-0000-0000-000000000004");
    internal static readonly Guid Manager = Guid.Parse("eeeeeeee-0000-0000-0000-000000000005");
    internal static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    internal readonly List<EvidenceEvent> Events = [];
    internal TraceBuilder() : this(Workspace) { }

    internal static Guid Ref(int n) => new(n, 1, 1, new byte[8]);
    internal static EvidenceValue Usd(long minor) => new EvidenceValue.Money(minor, "USD");
    internal static EvidenceValue Int(long value) => new EvidenceValue.Integer(value);
    internal static EvidenceValue Sym(string value) => new EvidenceValue.Symbol(value);
    internal static EvidenceValue Id(int n) => new EvidenceValue.Reference(Ref(n));

    internal TraceBuilder Add(string type, Guid? actor = null, Guid? subject = null, Guid? inWorkspace = null,
        int? seconds = null, params (string Name, EvidenceValue Value)[] fields)
    {
        var n = Events.Count + 1;
        Events.Add(new(new Guid(n, 7, 7, new byte[8]), inWorkspace ?? workspace, n, type, subject ?? Order, actor,
            seconds is int s ? Start.AddSeconds(s) : null, fields.ToDictionary(x => x.Name, x => x.Value)));
        return this;
    }

    internal TraceBuilder Capture(long minor) => Add("captured", fields: ("amount", Usd(minor)));
    internal TraceBuilder Refund(long minor, int refund = 1, Guid? actor = null, int? seconds = null) =>
        Add("refunded", actor ?? Agent, seconds: seconds, fields: [("amount", Usd(minor)), ("refund", Id(refund))]);
    internal TraceBuilder Approve(long minor, int refund = 1, Guid? actor = null, string decision = "approved", int? seconds = null) =>
        Add("decided", actor ?? Manager, seconds: seconds,
            fields: [("amount", Usd(minor)), ("refund", Id(refund)), ("decision", Sym(decision))]);

    internal EvidenceTrace Build(EvidenceCompleteness completeness = EvidenceCompleteness.Complete,
        EvidenceOrdering ordering = EvidenceOrdering.RecordedSequence, Guid? candidate = null, string? scenario = null,
        EvidenceProvenance provenance = EvidenceProvenance.Simulated) =>
        new(workspace, Events, completeness, ordering, provenance, candidate, scenario);
}

internal static class Check
{
    internal static InvariantRuleSet Set(params InvariantRule[] rules) =>
        new(TraceBuilder.Workspace, Guid.Parse("99999999-0000-0000-0000-000000000009"), rules);

    internal static InvariantResult One(InvariantRule rule, EvidenceTrace trace, VerificationLimits? limits = null) =>
        InvariantVerifier.Verify(TraceBuilder.Workspace, Set(rule), trace, limits).Results.Single();

    internal static AggregateBoundRule RefundCap(AggregateScope scope = AggregateScope.EveryPrefix) =>
        new("refund-cap", InvariantSeverity.Hard, "refunded", "amount", NumericOperand.OfField("amount"), "captured", null, scope);

    internal static PrecedenceRule Approval(PrecedenceOptions? options = null) =>
        new("approval-first", InvariantSeverity.Hard, "decided", "refunded", options ?? new()
        {
            MatchFields = ["refund"], ConditionField = "decision", ConditionValue = "approved", DistinctActors = true,
            CoverageField = "amount"
        });
}
