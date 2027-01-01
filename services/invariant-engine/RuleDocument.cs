using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ChronicleGate.Invariants;

/// <summary>Immutable bounded rules for one workspace, ordered by ID so results never depend on authoring order.</summary>
public sealed class InvariantRuleSet
{
    public const int MaxRules = 64;

    public InvariantRuleSet(Guid workspaceId, Guid ruleSetId, IEnumerable<InvariantRule> rules)
    {
        if (workspaceId == Guid.Empty || ruleSetId == Guid.Empty)
            throw new ArgumentException("Nonempty workspace and rule set IDs are required.");
        ArgumentNullException.ThrowIfNull(rules);
        var items = rules.Take(MaxRules + 1).ToArray();
        if (items.Length == 0) throw new RuleDefinitionException(RuleDefinitionError.EmptySet, "rules");
        if (items.Length > MaxRules) throw new RuleDefinitionException(RuleDefinitionError.TooManyItems, "rules");
        if (items.Any(x => x is null)) throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, "rules");
        if (items.Select(x => x.RuleId).Distinct(StringComparer.Ordinal).Count() != items.Length)
            throw new RuleDefinitionException(RuleDefinitionError.DuplicateRuleId, "rules");
        WorkspaceId = workspaceId;
        RuleSetId = ruleSetId;
        Rules = Array.AsReadOnly(items.OrderBy(x => x.RuleId, StringComparer.Ordinal).ToArray());
        Digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(RuleDocument.Write(Rules))));
    }

    public Guid WorkspaceId { get; }
    public Guid RuleSetId { get; }
    public IReadOnlyList<InvariantRule> Rules { get; }
    /// <summary>SHA-256 of the canonical rule document: changing any rule changes it.</summary>
    public string Digest { get; }
}

/// <summary>RuleIndex is null for a document-level problem.</summary>
public sealed record RuleDocumentError(int? RuleIndex, RuleDefinitionError Error, string? Property);

public sealed class RuleDocumentResult
{
    internal RuleDocumentResult(InvariantRuleSet? ruleSet, IEnumerable<RuleDocumentError> errors)
    {
        RuleSet = ruleSet;
        Errors = Array.AsReadOnly(errors.ToArray());
    }

    /// <summary>Null if anything is invalid. A partially valid document never yields a smaller rule set.</summary>
    public InvariantRuleSet? RuleSet { get; }
    public IReadOnlyList<RuleDocumentError> Errors { get; }
}

internal static class RuleVocabulary
{
    private static readonly Dictionary<Enum, string> Names = new()
    {
        [InvariantSeverity.Hard] = "hard", [InvariantSeverity.Advisory] = "advisory",
        [InvariantKind.FieldBound] = "field-bound", [InvariantKind.AggregateBound] = "aggregate-bound",
        [InvariantKind.Membership] = "membership", [InvariantKind.StateTransition] = "state-transition",
        [InvariantKind.Uniqueness] = "uniqueness", [InvariantKind.SubjectConsistency] = "subject-consistency",
        [InvariantKind.TenantBoundary] = "tenant-boundary", [InvariantKind.ActorConstraint] = "actor-constraint",
        [InvariantKind.Precedence] = "precedence",
        [NumericComparison.AtMost] = "at-most", [NumericComparison.LessThan] = "less-than",
        [NumericComparison.AtLeast] = "at-least", [NumericComparison.GreaterThan] = "greater-than",
        [NumericComparison.EqualTo] = "equal-to", [NumericComparison.NotEqualTo] = "not-equal-to",
        [AggregateScope.EveryPrefix] = "every-prefix", [AggregateScope.Final] = "final",
        [MembershipMode.OneOf] = "one-of", [MembershipMode.NoneOf] = "none-of",
        [UniquenessScope.Workspace] = "workspace", [UniquenessScope.Subject] = "subject"
    };

    internal static string Of(Enum value) => Names[value];

    internal static T? Parse<T>(string name) where T : struct, Enum
    {
        foreach (var pair in Names)
            if (pair.Key is T value && pair.Value == name) return value;
        return null;
    }
}

/// <summary>Strict, bounded, versioned JSON form of the typed rules. Unknown properties are errors, never
/// ignored: a misspelled constraint must not silently weaken a rule.</summary>
public static class RuleDocument
{
    public const int SchemaVersion = 1;
    public const int MaxCharacters = 65_536;

    public static string Write(InvariantRuleSet ruleSet)
    {
        ArgumentNullException.ThrowIfNull(ruleSet);
        return Write(ruleSet.Rules);
    }

    internal static string Write(IReadOnlyList<InvariantRule> rules)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", SchemaVersion);
            w.WriteStartArray("rules");
            foreach (var rule in rules)
            {
                w.WriteStartObject();
                w.WriteString("id", rule.RuleId);
                w.WriteString("severity", RuleVocabulary.Of(rule.Severity));
                if (rule is not UnsupportedRule) w.WriteString("kind", RuleVocabulary.Of(rule.Kind));
                rule.WriteBody(w);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static RuleDocumentResult Parse(Guid workspaceId, Guid ruleSetId, string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (workspaceId == Guid.Empty || ruleSetId == Guid.Empty)
            throw new ArgumentException("Nonempty workspace and rule set IDs are required.");
        static RuleDocumentResult Reject(RuleDefinitionError error, string? property = null) =>
            new(null, [new(null, error, property)]);
        if (json.Length > MaxCharacters) return Reject(RuleDefinitionError.TooManyItems);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
        }
        catch (JsonException) { return Reject(RuleDefinitionError.InvalidDocument); }
        using (document)
        {
            var errors = new List<RuleDocumentError>();
            var rules = new List<InvariantRule>();
            try
            {
                var root = new Reader(document.RootElement, "document");
                if (root.Integer("schemaVersion") != SchemaVersion)
                    return Reject(RuleDefinitionError.UnsupportedSchemaVersion, "schemaVersion");
                var items = root.Array("rules", InvariantRuleSet.MaxRules)
                    ?? throw new RuleDefinitionException(RuleDefinitionError.MissingProperty, "rules");
                root.Close();
                for (var i = 0; i < items.Length; i++)
                    try { rules.Add(ParseRule(items[i])); }
                    catch (RuleDefinitionException e) { errors.Add(new(i, e.Error, e.Property)); }
                if (errors.Count > 0) return new(null, errors);
                return new(new InvariantRuleSet(workspaceId, ruleSetId, rules), []);
            }
            catch (RuleDefinitionException e) { return Reject(e.Error, e.Property); }
        }
    }

    private static InvariantRule ParseRule(JsonElement element)
    {
        var r = new Reader(element, "rule");
        var id = r.Required("id");
        var severity = r.Enum<InvariantSeverity>("severity");
        var kindName = r.Required("kind");
        if (!InvariantNames.Valid(kindName)) throw new RuleDefinitionException(RuleDefinitionError.InvalidName, "kind");
        InvariantRule rule;
        switch (RuleVocabulary.Parse<InvariantKind>(kindName))
        {
            case InvariantKind.FieldBound:
                rule = new FieldBoundRule(id, severity, r.Required("eventType"), r.Required("field"),
                    r.Enum<NumericComparison>("comparison"), r.Operand("bound"));
                break;
            case InvariantKind.AggregateBound:
                rule = new AggregateBoundRule(id, severity, r.Required("eventType"), r.Optional("amountField"),
                    r.Operand("limit"), r.Optional("limitEventType"), r.Optional("groupBy"), r.Enum<AggregateScope>("scope"));
                break;
            case InvariantKind.Membership:
                rule = new MembershipRule(id, severity, r.Required("eventType"), r.Required("field"),
                    r.Enum<MembershipMode>("mode"), r.RequiredStrings("symbols"));
                break;
            case InvariantKind.StateTransition:
                rule = new StateTransitionRule(id, severity, r.Required("eventType"), r.Required("stateField"),
                    r.Optional("fromField"), r.Required("initialState"), r.Pairs("transitions", "from", "to")
                        ?.Select(x => new StateTransition(x.Item1, x.Item2))
                        ?? throw new RuleDefinitionException(RuleDefinitionError.MissingProperty, "transitions"));
                break;
            case InvariantKind.Uniqueness:
                rule = new UniquenessRule(id, severity, r.Required("eventType"), r.RequiredStrings("keyFields"),
                    r.Enum<UniquenessScope>("scope"));
                break;
            case InvariantKind.SubjectConsistency:
                rule = new SubjectConsistencyRule(id, severity, r.RequiredStrings("eventTypes"), r.Required("field"));
                break;
            case InvariantKind.TenantBoundary:
                rule = new TenantBoundaryRule(id, severity, r.Pairs("resourceFields", "eventType", "field")
                    ?.Select(x => new TenantResourceField(x.Item1, x.Item2)));
                break;
            case InvariantKind.ActorConstraint:
                rule = new ActorConstraintRule(id, severity, r.Required("eventType"), r.Optional("roleField"),
                    r.Strings("allowedRoles"), r.Optional("authorizedField"));
                break;
            case InvariantKind.Precedence:
                rule = new PrecedenceRule(id, severity, r.Required("antecedentType"), r.Required("consequentType"), new()
                {
                    MatchFields = r.Strings("matchFields"), ConditionField = r.Optional("conditionField"),
                    ConditionValue = r.Optional("conditionValue"), DistinctActors = r.Boolean("distinctActors"),
                    SingleUse = r.Boolean("singleUse"), CoverageField = r.Optional("coverageField"),
                    RevocationType = r.Optional("revocationType"), MaxElapsedSeconds = r.OptionalInteger("maxElapsedSeconds")
                });
                break;
            default:
                // Well formed but not implemented: keep it visible and blocking.
                return new UnsupportedRule(id, severity, element);
        }
        r.Close();
        return rule;
    }

    // Tracks every consumed property so leftovers can be rejected.
    private sealed class Reader
    {
        private readonly Dictionary<string, JsonElement> remaining = new(StringComparer.Ordinal);

        internal Reader(JsonElement element, string name)
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, name);
            foreach (var p in element.EnumerateObject()) remaining.Add(p.Name, p.Value);
        }

        private bool Take(string name, JsonValueKind kind, out JsonElement value)
        {
            if (!remaining.Remove(name, out value)) return false;
            if (value.ValueKind != kind) throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, name);
            return true;
        }

        // An unpaired surrogate escape is valid JSON syntax but not a readable string.
        private static string Text(JsonElement value, string name)
        {
            if (value.ValueKind == JsonValueKind.String)
                try { return value.GetString()!; }
                catch (InvalidOperationException) { }
            throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, name);
        }

        internal string? Optional(string name) => Take(name, JsonValueKind.String, out var v) ? Text(v, name) : null;
        internal string Required(string name) => Optional(name) ?? throw new RuleDefinitionException(RuleDefinitionError.MissingProperty, name);

        internal T Enum<T>(string name) where T : struct, Enum => RuleVocabulary.Parse<T>(Required(name))
            ?? throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, name);

        internal bool Boolean(string name)
        {
            if (!remaining.Remove(name, out var value)) return false;
            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, name)
            };
        }

        internal long? Long(string name)
        {
            if (!Take(name, JsonValueKind.Number, out var value)) return null;
            return value.TryGetInt64(out var number) ? number
                : throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, name);
        }

        internal long Integer(string name) => Long(name) ?? throw new RuleDefinitionException(RuleDefinitionError.MissingProperty, name);

        internal int? OptionalInteger(string name) => Long(name) switch
        {
            null => null,
            >= int.MinValue and <= int.MaxValue and var v => (int)v,
            _ => throw new RuleDefinitionException(RuleDefinitionError.InvalidValue, name)
        };

        internal JsonElement[]? Array(string name, int max)
        {
            if (!Take(name, JsonValueKind.Array, out var value)) return null;
            return value.GetArrayLength() <= max ? value.EnumerateArray().ToArray()
                : throw new RuleDefinitionException(RuleDefinitionError.TooManyItems, name);
        }

        internal string[]? Strings(string name) =>
            Array(name, InvariantRule.MaxSetSize)?.Select(x => Text(x, name)).ToArray();

        internal string[] RequiredStrings(string name) =>
            Strings(name) ?? throw new RuleDefinitionException(RuleDefinitionError.MissingProperty, name);

        internal (string, string)[]? Pairs(string name, string first, string second) =>
            Array(name, InvariantRule.MaxSetSize)?.Select(x =>
            {
                var item = new Reader(x, name);
                var pair = (item.Required(first), item.Required(second));
                item.Close();
                return pair;
            }).ToArray();

        internal NumericOperand Operand(string name)
        {
            if (!Take(name, JsonValueKind.Object, out var value))
                throw new RuleDefinitionException(RuleDefinitionError.MissingProperty, name);
            var item = new Reader(value, name);
            var operand = item.Optional("field") is string field ? NumericOperand.OfField(field)
                : item.Long("integer") is long integer ? NumericOperand.Of(integer)
                : NumericOperand.Of(item.Integer("minorUnits"), item.Required("currency"));
            item.Close();
            return operand;
        }

        // The property name itself is untrusted input, so it is not echoed.
        internal void Close()
        {
            if (remaining.Count > 0) throw new RuleDefinitionException(RuleDefinitionError.UnknownProperty);
        }
    }
}
