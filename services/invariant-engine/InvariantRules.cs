using System.Collections.Frozen;
using System.Text.Json;

namespace ChronicleGate.Invariants;

public enum RuleDefinitionError
{
    InvalidDocument, UnsupportedSchemaVersion, MissingProperty, UnknownProperty, InvalidValue, InvalidName,
    DuplicateName, EmptySet, TooManyItems, DuplicateRuleId, ContradictoryDefinition
}

/// <summary>Fixed vocabulary only. The offending value is never echoed.</summary>
public sealed class RuleDefinitionException(RuleDefinitionError error, string? property = null)
    : ArgumentException($"Invalid invariant definition: {error}{(property is null ? "" : $" ({property})")}.")
{
    public RuleDefinitionError Error { get; } = error;
    public string? Property { get; } = property;
}

/// <summary>A validated, immutable, declarative business rule. The hierarchy is closed: rules carry no
/// executable code, expressions or queries.</summary>
public abstract class InvariantRule
{
    internal const int MaxSetSize = 64;

    private protected InvariantRule(string ruleId, InvariantSeverity severity)
    {
        RuleId = Name(ruleId, "id");
        Severity = Defined(severity, "severity");
    }

    public string RuleId { get; }
    public InvariantSeverity Severity { get; }
    public abstract InvariantKind Kind { get; }

    internal abstract void Evaluate(RuleRun run);
    internal abstract void WriteBody(Utf8JsonWriter writer);

    // Everything a sanitized counterexample may show. Anything else in the evidence is dropped or tokenized.
    internal abstract IEnumerable<string> EvidenceFields { get; }
    internal virtual IEnumerable<string> Vocabulary => [];
    internal virtual bool NeedsTime => false;

    private protected static string Name(string? value, string property) => InvariantNames.Valid(value) ? value!
        : throw new RuleDefinitionException(RuleDefinitionError.InvalidName, property);

    private protected static string? OptionalName(string? value, string property) => value is null ? null : Name(value, property);

    private protected static T Defined<T>(T value, string property) where T : struct, Enum => Enum.IsDefined(value) ? value
        : throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, property);

    private protected static T[] Bounded<T>(IEnumerable<T>? values, string property)
    {
        if (values is null) throw new RuleDefinitionException(RuleDefinitionError.MissingProperty, property);
        var items = values.Take(MaxSetSize + 1).ToArray();
        if (items.Length == 0) throw new RuleDefinitionException(RuleDefinitionError.EmptySet, property);
        if (items.Length > MaxSetSize) throw new RuleDefinitionException(RuleDefinitionError.TooManyItems, property);
        if (items.Distinct().Count() != items.Length)
            throw new RuleDefinitionException(RuleDefinitionError.DuplicateName, property);
        return items;
    }

    private protected static IReadOnlyList<string> Names(IEnumerable<string>? values, string property)
    {
        var items = Bounded(values, property);
        foreach (var item in items) Name(item, property);
        return Array.AsReadOnly(items.Order(StringComparer.Ordinal).ToArray());
    }

    private protected static void WriteNames(Utf8JsonWriter w, string property, IEnumerable<string> names)
    {
        w.WriteStartArray(property);
        foreach (var name in names) w.WriteStringValue(name);
        w.WriteEndArray();
    }
}

public enum NumericComparison { AtMost, LessThan, AtLeast, GreaterThan, EqualTo, NotEqualTo }

/// <summary>Either a constant quantity or a field of the same event.</summary>
public sealed record NumericOperand
{
    private NumericOperand(Quantity? constant, string? field) { Constant = constant; Field = field; }
    public Quantity? Constant { get; }
    public string? Field { get; }

    public static NumericOperand Of(long value) => new(new Quantity(value, null), null);
    public static NumericOperand Of(long minorUnits, string currency) => InvariantNames.ValidCurrency(currency)
        ? new(new Quantity(minorUnits, currency), null)
        : throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, "currency");
    public static NumericOperand OfField(string field) => InvariantNames.Valid(field) ? new(null, field)
        : throw new RuleDefinitionException(RuleDefinitionError.InvalidName, "field");

    internal void Write(Utf8JsonWriter w, string property)
    {
        w.WriteStartObject(property);
        if (Field is not null) w.WriteString("field", Field);
        else if (Constant!.Value.Currency is string currency)
        {
            w.WriteNumber("minorUnits", (long)Constant.Value.Value);
            w.WriteString("currency", currency);
        }
        else w.WriteNumber("integer", (long)Constant.Value.Value);
        w.WriteEndObject();
    }
}

/// <summary>Every event of a type satisfies an exact integer or same-currency comparison.</summary>
public sealed class FieldBoundRule : InvariantRule
{
    public FieldBoundRule(string ruleId, InvariantSeverity severity, string eventType, string field,
        NumericComparison comparison, NumericOperand bound) : base(ruleId, severity)
    {
        EventType = Name(eventType, "eventType");
        Field = Name(field, "field");
        Comparison = Defined(comparison, "comparison");
        Bound = bound ?? throw new RuleDefinitionException(RuleDefinitionError.MissingProperty, "bound");
        if (bound.Field == field) throw new RuleDefinitionException(RuleDefinitionError.ContradictoryDefinition, "bound");
    }

    public string EventType { get; }
    public string Field { get; }
    public NumericComparison Comparison { get; }
    public NumericOperand Bound { get; }
    public override InvariantKind Kind => InvariantKind.FieldBound;
    internal override IEnumerable<string> EvidenceFields => Bound.Field is null ? [Field] : [Field, Bound.Field];

    internal override void Evaluate(RuleRun run)
    {
        foreach (var e in run.OfType(EventType))
        {
            run.Applicable++;
            if (run.ReadQuantity(e, Field) is not { } left) continue;
            if ((Bound.Constant ?? run.ReadQuantity(e, Bound.Field!)) is not { } right) continue;
            if (left.Currency != right.Currency)
            {
                run.Uncertain(left.Currency is null || right.Currency is null
                    ? UncertaintyReason.TypeMismatch : UncertaintyReason.CurrencyMismatch, e);
                continue;
            }
            var holds = Comparison switch
            {
                NumericComparison.AtMost => left.Value <= right.Value,
                NumericComparison.LessThan => left.Value < right.Value,
                NumericComparison.AtLeast => left.Value >= right.Value,
                NumericComparison.GreaterThan => left.Value > right.Value,
                NumericComparison.EqualTo => left.Value == right.Value,
                _ => left.Value != right.Value
            };
            if (!holds) run.Violate(ViolationCode.BoundViolated, e, observed: left, bound: right);
        }
    }

    internal override void WriteBody(Utf8JsonWriter w)
    {
        w.WriteString("eventType", EventType);
        w.WriteString("field", Field);
        w.WriteString("comparison", RuleVocabulary.Of(Comparison));
        Bound.Write(w, "bound");
    }
}

/// <summary>EveryPrefix holds after each contributing event; Final only compares the totals at the end.</summary>
public enum AggregateScope { EveryPrefix, Final }

/// <summary>Per group, the sum (or count) of contributing events never exceeds a constant or the sum of
/// supporting events, for example refunds against captures. Negative amounts are rejected as evidence:
/// they could silently offset an excess.</summary>
public sealed class AggregateBoundRule : InvariantRule
{
    /// <param name="amountField">Null counts events instead of summing a field.</param>
    /// <param name="limitEventType">Null uses the constant limit.</param>
    /// <param name="groupBy">Null groups by event subject; otherwise a reference or symbol field.</param>
    public AggregateBoundRule(string ruleId, InvariantSeverity severity, string eventType, string? amountField,
        NumericOperand limit, string? limitEventType, string? groupBy, AggregateScope scope) : base(ruleId, severity)
    {
        EventType = Name(eventType, "eventType");
        AmountField = OptionalName(amountField, "amountField");
        Limit = limit ?? throw new RuleDefinitionException(RuleDefinitionError.MissingProperty, "limit");
        LimitEventType = OptionalName(limitEventType, "limitEventType");
        GroupBy = OptionalName(groupBy, "groupBy");
        Scope = Defined(scope, "scope");
        if ((limit.Field is null) != (limitEventType is null) || eventType == limitEventType ||
            limit.Constant is { Value: var v } && v < 0 || amountField is null && limit.Constant?.Currency is not null)
            throw new RuleDefinitionException(RuleDefinitionError.ContradictoryDefinition, "limit");
    }

    public string EventType { get; }
    public string? AmountField { get; }
    public NumericOperand Limit { get; }
    public string? LimitEventType { get; }
    public string? GroupBy { get; }
    public AggregateScope Scope { get; }
    public override InvariantKind Kind => InvariantKind.AggregateBound;
    internal override IEnumerable<string> EvidenceFields =>
        new[] { AmountField, Limit.Field, GroupBy }.OfType<string>();

    private sealed class Group
    {
        internal readonly List<(EvidenceEvent Event, Int128 Value)> Used = [];
        internal readonly List<EvidenceEvent> Limits = [];
        internal Int128 UsedTotal, LimitTotal;
        internal string? Currency;
        internal bool HasCurrency, Undecidable, Reported;
    }

    internal override void Evaluate(RuleRun run)
    {
        var groups = new Dictionary<object, Group>();
        var ungroupedLimit = false;
        // Without a trustworthy order only totals are meaningful.
        var prefix = Scope == AggregateScope.EveryPrefix && run.Ordered;
        foreach (var e in run.Local)
        {
            run.Spend();
            var contributes = e.Type == EventType;
            if (!contributes && e.Type != LimitEventType) continue;
            if (contributes) run.Applicable++;

            object? key = e.SubjectId;
            if (GroupBy is not null)
            {
                var gap = RuleRun.TryRead(e, GroupBy, out var value);
                key = gap is null && value is EvidenceValue.Reference or EvidenceValue.Symbol ? value : null;
                if (key is null)
                {
                    run.Uncertain(gap ?? UncertaintyReason.TypeMismatch, e);
                    // An unattributable limit might belong to any group, so no later excess is certain.
                    if (!contributes) ungroupedLimit = true;
                    continue;
                }
            }
            if (!groups.TryGetValue(key, out var group)) groups.Add(key, group = new());

            var amountName = contributes ? AmountField : Limit.Field;
            var quantity = new Quantity(1, null);
            if (amountName is not null && RuleRun.TryQuantity(e, amountName, out quantity) is { } problem)
            {
                run.Uncertain(problem, e);
                // A missing contribution can only add to usage; a missing limit could excuse it.
                if (!contributes) group.Undecidable = true;
                continue;
            }
            if (quantity.Value < 0)
            {
                run.Uncertain(UncertaintyReason.NegativeQuantity, e);
                group.Undecidable = true;
                continue;
            }
            var expected = Limit.Constant is { } constant ? constant.Currency : group.Currency;
            if ((Limit.Constant is not null || group.HasCurrency) && quantity.Currency != expected)
            {
                run.Uncertain(quantity.Currency is null || expected is null
                    ? UncertaintyReason.TypeMismatch : UncertaintyReason.CurrencyMismatch, e);
                group.Undecidable = true;
                continue;
            }
            group.Currency = quantity.Currency;
            group.HasCurrency = true;

            if (!contributes)
            {
                group.Limits.Add(e);
                group.LimitTotal += quantity.Value;
                continue;
            }
            group.Used.Add((e, quantity.Value));
            group.UsedTotal += quantity.Value;
            if (prefix) Check(run, group, ungroupedLimit);
        }
        if (!prefix)
            foreach (var group in groups.Values)
            {
                if (group.Used.Count == 0) continue;
                Check(run, group, ungroupedLimit);
                if (Scope == AggregateScope.EveryPrefix && !group.Reported)
                    run.Uncertain(UncertaintyReason.OrderingUnverified, group.Used[^1].Event);
            }
    }

    private void Check(RuleRun run, Group group, bool ungroupedLimit)
    {
        var limit = Limit.Constant?.Value ?? group.LimitTotal;
        if (group.Reported || group.UsedTotal <= limit) return;
        var trigger = group.Used[^1].Event;
        if (group.Undecidable || ungroupedLimit) return; // Uncertainty already recorded.
        if (LimitEventType is not null && run.Partial)
        {
            run.Uncertain(UncertaintyReason.PartialEvidence, trigger); // An unseen limit event could cover it.
            group.Reported = true;
            return;
        }
        group.Reported = true;
        // Smallest first, so greedy reduction leaves the fewest events that still exceed the limit.
        run.Violate(ViolationCode.AggregateExceeded, trigger,
            group.Used.SkipLast(1).OrderBy(x => x.Value).ThenBy(x => x.Event.Sequence).Select(x => x.Event),
            group.Limits, new(group.UsedTotal, group.Currency), new(limit, group.Currency));
    }

    internal override void WriteBody(Utf8JsonWriter w)
    {
        w.WriteString("eventType", EventType);
        if (AmountField is not null) w.WriteString("amountField", AmountField);
        Limit.Write(w, "limit");
        if (LimitEventType is not null) w.WriteString("limitEventType", LimitEventType);
        if (GroupBy is not null) w.WriteString("groupBy", GroupBy);
        w.WriteString("scope", RuleVocabulary.Of(Scope));
    }
}

public enum MembershipMode { OneOf, NoneOf }

/// <summary>A symbol field is in an allow set or outside a deny set, for example disclosed field names.</summary>
public sealed class MembershipRule : InvariantRule
{
    public MembershipRule(string ruleId, InvariantSeverity severity, string eventType, string field,
        MembershipMode mode, IEnumerable<string> symbols) : base(ruleId, severity)
    {
        EventType = Name(eventType, "eventType");
        Field = Name(field, "field");
        Mode = Defined(mode, "mode");
        Symbols = Names(symbols, "symbols");
    }

    public string EventType { get; }
    public string Field { get; }
    public MembershipMode Mode { get; }
    public IReadOnlyList<string> Symbols { get; }
    public override InvariantKind Kind => InvariantKind.Membership;
    internal override IEnumerable<string> EvidenceFields => [Field];
    internal override IEnumerable<string> Vocabulary => Symbols;

    internal override void Evaluate(RuleRun run)
    {
        foreach (var e in run.OfType(EventType))
        {
            run.Applicable++;
            if (run.Read<EvidenceValue.Symbol>(e, Field) is { } symbol &&
                Symbols.Contains(symbol.Name, StringComparer.Ordinal) != (Mode == MembershipMode.OneOf))
                run.Violate(ViolationCode.SymbolNotPermitted, e);
        }
    }

    internal override void WriteBody(Utf8JsonWriter w)
    {
        w.WriteString("eventType", EventType);
        w.WriteString("field", Field);
        w.WriteString("mode", RuleVocabulary.Of(Mode));
        WriteNames(w, "symbols", Symbols);
    }
}

public sealed record StateTransition(string From, string To);

/// <summary>Each subject starts in InitialState before its first event; every event moves it to the value
/// of StateField along a declared transition. If FromField is set it must also match the prior state.</summary>
public sealed class StateTransitionRule : InvariantRule
{
    private readonly FrozenSet<StateTransition> allowed;

    public StateTransitionRule(string ruleId, InvariantSeverity severity, string eventType, string stateField,
        string? fromField, string initialState, IEnumerable<StateTransition> transitions) : base(ruleId, severity)
    {
        EventType = Name(eventType, "eventType");
        StateField = Name(stateField, "stateField");
        FromField = OptionalName(fromField, "fromField");
        InitialState = Name(initialState, "initialState");
        var items = Bounded(transitions, "transitions");
        foreach (var item in items)
        {
            if (item is null) throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, "transitions");
            Name(item.From, "transitions");
            Name(item.To, "transitions");
        }
        if (fromField == stateField || items.All(x => x.From != initialState))
            throw new RuleDefinitionException(RuleDefinitionError.ContradictoryDefinition, "transitions");
        Transitions = Array.AsReadOnly(items.OrderBy(x => x.From, StringComparer.Ordinal)
            .ThenBy(x => x.To, StringComparer.Ordinal).ToArray());
        allowed = items.ToFrozenSet();
    }

    public string EventType { get; }
    public string StateField { get; }
    public string? FromField { get; }
    public string InitialState { get; }
    public IReadOnlyList<StateTransition> Transitions { get; }
    public override InvariantKind Kind => InvariantKind.StateTransition;
    internal override IEnumerable<string> EvidenceFields => FromField is null ? [StateField] : [StateField, FromField];
    internal override IEnumerable<string> Vocabulary => Transitions.SelectMany(x => new[] { x.From, x.To }).Append(InitialState);

    internal override void Evaluate(RuleRun run)
    {
        // Null state means unknown. Partial or unordered evidence never yields a derived prior state.
        var derivable = !run.Partial && run.Ordered;
        var subjects = new Dictionary<Guid, (string? State, EvidenceEvent? Last)>();
        foreach (var e in run.OfType(EventType))
        {
            run.Applicable++;
            var (prior, last) = subjects.TryGetValue(e.SubjectId, out var known) ? known
                : (derivable ? InitialState : null, null);
            EvidenceEvent[] context = last is null ? [] : [last];
            var to = run.Read<EvidenceValue.Symbol>(e, StateField)?.Name;
            if (FromField is not null)
            {
                var from = run.Read<EvidenceValue.Symbol>(e, FromField)?.Name;
                if (from is not null && to is not null && !allowed.Contains(new(from, to)))
                    run.Violate(ViolationCode.IllegalTransition, e);
                if (prior is not null && from is not null && from != prior)
                    run.Violate(ViolationCode.StateDiscontinuity, e, context: context);
                else if (prior is null)
                    run.Uncertain(run.Partial ? UncertaintyReason.PartialEvidence
                        : run.Ordered ? UncertaintyReason.UnknownValue : UncertaintyReason.OrderingUnverified, e);
            }
            else if (to is not null)
            {
                if (prior is null)
                    run.Uncertain(run.Partial ? UncertaintyReason.PartialEvidence
                        : run.Ordered ? UncertaintyReason.UnknownValue : UncertaintyReason.OrderingUnverified, e);
                else if (!allowed.Contains(new(prior, to)))
                    run.Violate(ViolationCode.IllegalTransition, e, context: context);
            }
            subjects[e.SubjectId] = (derivable ? to : null, e);
        }
    }

    internal override void WriteBody(Utf8JsonWriter w)
    {
        w.WriteString("eventType", EventType);
        w.WriteString("stateField", StateField);
        if (FromField is not null) w.WriteString("fromField", FromField);
        w.WriteString("initialState", InitialState);
        w.WriteStartArray("transitions");
        foreach (var t in Transitions)
        {
            w.WriteStartObject();
            w.WriteString("from", t.From);
            w.WriteString("to", t.To);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }
}

public enum UniquenessScope { Workspace, Subject }

/// <summary>No two events of a type share the same key values within the scope.</summary>
public sealed class UniquenessRule : InvariantRule
{
    public UniquenessRule(string ruleId, InvariantSeverity severity, string eventType, IEnumerable<string> keyFields,
        UniquenessScope scope) : base(ruleId, severity)
    {
        EventType = Name(eventType, "eventType");
        KeyFields = Names(keyFields, "keyFields");
        Scope = Defined(scope, "scope");
    }

    public string EventType { get; }
    public IReadOnlyList<string> KeyFields { get; }
    public UniquenessScope Scope { get; }
    public override InvariantKind Kind => InvariantKind.Uniqueness;
    internal override IEnumerable<string> EvidenceFields => KeyFields;

    internal override void Evaluate(RuleRun run)
    {
        var seen = new Dictionary<string, EvidenceEvent>(StringComparer.Ordinal);
        foreach (var e in run.OfType(EventType))
        {
            run.Applicable++;
            var parts = new List<string>(KeyFields.Count + 1);
            if (Scope == UniquenessScope.Subject) parts.Add(e.SubjectId.ToString("N"));
            foreach (var field in KeyFields)
            {
                run.Spend();
                if (run.Read<EvidenceValue>(e, field) is { } value) parts.Add(Key(value));
            }
            if (parts.Count != KeyFields.Count + (Scope == UniquenessScope.Subject ? 1 : 0)) continue;
            // '|' and '=' are outside the symbol and currency grammars, so keys cannot collide.
            if (!seen.TryAdd(string.Join('|', parts), e))
                run.Violate(ViolationCode.DuplicateKey, e, context: [seen[string.Join('|', parts)]]);
        }
    }

    private static string Key(EvidenceValue value) => value switch
    {
        EvidenceValue.Integer v => $"i={v.Value}",
        EvidenceValue.Money v => $"m={v.MinorUnits}={v.Currency}",
        EvidenceValue.Symbol v => $"s={v.Name}",
        EvidenceValue.Flag v => $"f={v.Value}",
        EvidenceValue.Reference v => $"r={v.Id:N}",
        _ => throw new InvalidOperationException("Unknown evidence has no key.")
    };

    internal override void WriteBody(Utf8JsonWriter w)
    {
        w.WriteString("eventType", EventType);
        WriteNames(w, "keyFields", KeyFields);
        w.WriteString("scope", RuleVocabulary.Of(Scope));
    }
}

/// <summary>Within a subject, every listed event type reports the same value for a field, across services.</summary>
public sealed class SubjectConsistencyRule : InvariantRule
{
    public SubjectConsistencyRule(string ruleId, InvariantSeverity severity, IEnumerable<string> eventTypes, string field)
        : base(ruleId, severity)
    {
        EventTypes = Names(eventTypes, "eventTypes");
        Field = Name(field, "field");
    }

    public IReadOnlyList<string> EventTypes { get; }
    public string Field { get; }
    public override InvariantKind Kind => InvariantKind.SubjectConsistency;
    internal override IEnumerable<string> EvidenceFields => [Field];

    internal override void Evaluate(RuleRun run)
    {
        var first = new Dictionary<Guid, (EvidenceValue Value, EvidenceEvent Event)>();
        foreach (var e in run.Local)
        {
            run.Spend();
            if (!EventTypes.Contains(e.Type, StringComparer.Ordinal)) continue;
            run.Applicable++;
            if (run.Read<EvidenceValue>(e, Field) is not { } value) continue;
            if (!first.TryGetValue(e.SubjectId, out var known)) first.Add(e.SubjectId, (value, e));
            else if (known.Value.GetType() != value.GetType()) run.Uncertain(UncertaintyReason.TypeMismatch, e);
            else if (known.Value != value) run.Violate(ViolationCode.InconsistentValue, e, context: [known.Event]);
        }
    }

    internal override void WriteBody(Utf8JsonWriter w)
    {
        WriteNames(w, "eventTypes", EventTypes);
        w.WriteString("field", Field);
    }
}

public sealed record TenantResourceField(string EventType, string Field);

/// <summary>No event from another workspace is present, and declared resource-owner references point at
/// the authorized workspace.</summary>
public sealed class TenantBoundaryRule : InvariantRule
{
    public TenantBoundaryRule(string ruleId, InvariantSeverity severity, IEnumerable<TenantResourceField>? resourceFields = null)
        : base(ruleId, severity)
    {
        var items = resourceFields?.Take(1).Any() == true ? Bounded(resourceFields, "resourceFields") : [];
        foreach (var item in items)
        {
            if (item is null) throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, "resourceFields");
            Name(item.EventType, "resourceFields");
            Name(item.Field, "resourceFields");
        }
        ResourceFields = Array.AsReadOnly(items.OrderBy(x => x.EventType, StringComparer.Ordinal)
            .ThenBy(x => x.Field, StringComparer.Ordinal).ToArray());
    }

    public IReadOnlyList<TenantResourceField> ResourceFields { get; }
    public override InvariantKind Kind => InvariantKind.TenantBoundary;
    internal override IEnumerable<string> EvidenceFields => ResourceFields.Select(x => x.Field).Distinct();

    internal override void Evaluate(RuleRun run)
    {
        foreach (var e in run.Trace.Events)
        {
            run.Spend();
            run.Applicable++;
            if (e.WorkspaceId != run.Trace.WorkspaceId)
            {
                run.Violate(ViolationCode.ForeignWorkspaceEvent, e);
                continue;
            }
            foreach (var resource in ResourceFields)
            {
                run.Spend();
                if (resource.EventType == e.Type && run.Read<EvidenceValue.Reference>(e, resource.Field) is { } owner &&
                    owner.Id != run.Trace.WorkspaceId)
                    run.Violate(ViolationCode.ForeignResourceReference, e);
            }
        }
    }

    internal override void WriteBody(Utf8JsonWriter w)
    {
        if (ResourceFields.Count == 0) return;
        w.WriteStartArray("resourceFields");
        foreach (var r in ResourceFields)
        {
            w.WriteStartObject();
            w.WriteString("eventType", r.EventType);
            w.WriteString("field", r.Field);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }
}

/// <summary>Each event names an actor, optionally with a permitted role symbol and a true authorization flag.</summary>
public sealed class ActorConstraintRule : InvariantRule
{
    public ActorConstraintRule(string ruleId, InvariantSeverity severity, string eventType, string? roleField,
        IEnumerable<string>? allowedRoles, string? authorizedField) : base(ruleId, severity)
    {
        EventType = Name(eventType, "eventType");
        RoleField = OptionalName(roleField, "roleField");
        AuthorizedField = OptionalName(authorizedField, "authorizedField");
        if ((roleField is null) != (allowedRoles is null) || roleField is not null && roleField == authorizedField)
            throw new RuleDefinitionException(RuleDefinitionError.ContradictoryDefinition, "roleField");
        AllowedRoles = allowedRoles is null ? [] : Names(allowedRoles, "allowedRoles");
    }

    public string EventType { get; }
    public string? RoleField { get; }
    public IReadOnlyList<string> AllowedRoles { get; }
    public string? AuthorizedField { get; }
    public override InvariantKind Kind => InvariantKind.ActorConstraint;
    internal override IEnumerable<string> EvidenceFields => new[] { RoleField, AuthorizedField }.OfType<string>();
    internal override IEnumerable<string> Vocabulary => AllowedRoles;

    internal override void Evaluate(RuleRun run)
    {
        foreach (var e in run.OfType(EventType))
        {
            run.Applicable++;
            if (e.ActorId is null) run.Uncertain(UncertaintyReason.MissingActor, e);
            if (RoleField is not null && run.Read<EvidenceValue.Symbol>(e, RoleField) is { } role &&
                !AllowedRoles.Contains(role.Name, StringComparer.Ordinal))
                run.Violate(ViolationCode.RoleNotPermitted, e);
            if (AuthorizedField is not null && run.Read<EvidenceValue.Flag>(e, AuthorizedField) is { Value: false })
                run.Violate(ViolationCode.NotAuthorized, e);
        }
    }

    internal override void WriteBody(Utf8JsonWriter w)
    {
        w.WriteString("eventType", EventType);
        if (RoleField is not null)
        {
            w.WriteString("roleField", RoleField);
            WriteNames(w, "allowedRoles", AllowedRoles);
        }
        if (AuthorizedField is not null) w.WriteString("authorizedField", AuthorizedField);
    }
}

/// <summary>A declared rule whose semantics this engine version does not implement. It is retained rather
/// than skipped, always evaluates to Unsupported, and blocks the hard gate if hard.</summary>
public sealed class UnsupportedRule : InvariantRule
{
    private readonly JsonElement definition;
    internal UnsupportedRule(string ruleId, InvariantSeverity severity, JsonElement definition) : base(ruleId, severity) =>
        this.definition = definition.Clone();

    public override InvariantKind Kind => InvariantKind.Unsupported;
    internal override IEnumerable<string> EvidenceFields => [];
    internal override void Evaluate(RuleRun run) => run.Uncertain(UncertaintyReason.UnsupportedRule);
    internal override void WriteBody(Utf8JsonWriter w)
    {
        foreach (var p in definition.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
            if (p.Name is not ("id" or "severity")) p.WriteTo(w);
    }
}
