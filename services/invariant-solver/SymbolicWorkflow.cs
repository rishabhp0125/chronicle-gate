using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace ChronicleGate.Invariants.Solver;

/// <summary>A whole-number state variable, for example the amount refunded so far.</summary>
public sealed record SymbolicRegister(string Name, long Initial);

/// <summary>A whole number chosen freely by the solver within an inclusive range each time the action runs.</summary>
public sealed record SymbolicParameter(string Name, long Minimum, long Maximum);

/// <summary>A register or a parameter of the same action, times a constant.</summary>
public sealed record LinearTerm(int Coefficient, string Variable);

/// <summary>Constant plus terms. Linear by construction: variables are never multiplied together.</summary>
public sealed record LinearExpression(long Constant, IReadOnlyList<LinearTerm> Terms)
{
    public static LinearExpression Of(long constant) => new(constant, []);
    public static LinearExpression Sum(params string[] variables) => new(0, variables.Select(x => new LinearTerm(1, x)).ToArray());
}

/// <summary>Evaluated on the state before the action.</summary>
public sealed record SymbolicGuard(LinearExpression Left, NumericComparison Comparison, LinearExpression Right);

/// <summary>Adds an expression over this action's parameters to a register.</summary>
public sealed record SymbolicEffect(string Register, LinearExpression Increase);

/// <summary>How one field of an emitted event gets its value.</summary>
public abstract record SymbolicField
{
    private SymbolicField() { }
    /// <summary>The parameter's value, as money in minor units if a currency is given.</summary>
    public sealed record Parameter(string Name, string? Currency = null) : SymbolicField;
    public sealed record Constant(EvidenceValue Value) : SymbolicField;
}

public sealed record SymbolicEvent(string Type, Guid SubjectId, Guid? ActorId, IReadOnlyDictionary<string, SymbolicField> Fields);

public sealed record SymbolicAction(string Name)
{
    /// <summary>Control states in which the action is enabled. Null means any.</summary>
    public IReadOnlyList<string>? From { get; init; }
    /// <summary>The next control state. Null leaves it unchanged.</summary>
    public string? To { get; init; }
    public IReadOnlyList<SymbolicParameter> Parameters { get; init; } = [];
    public IReadOnlyList<SymbolicGuard> Guards { get; init; } = [];
    public IReadOnlyList<SymbolicEffect> Effects { get; init; } = [];
    /// <summary>Null for an internal step that leaves no evidence.</summary>
    public SymbolicEvent? Event { get; init; }
}

internal sealed record SymbolicState(string Control, Int128[] Registers);

/// <summary>A validated, immutable, declarative workflow over one control state and bounded linear integer
/// arithmetic. It carries no executable code. Search results describe this declaration only; whether it
/// matches a real workflow is the author's responsibility and is not checked here.</summary>
public sealed class SymbolicWorkflow
{
    public const int MaxActions = 32;
    public const int MaxItems = 16;
    public const int MaxParameters = 8;
    public const int MaxCoefficient = 1_000_000;

    private readonly Dictionary<string, int> registerIndex;

    public SymbolicWorkflow(string initialControl, IReadOnlyList<SymbolicRegister> registers, IReadOnlyList<SymbolicAction> actions)
    {
        InitialControl = Name(initialControl);
        Registers = Copy(registers, MaxItems);
        Actions = new ReadOnlyCollection<SymbolicAction>(Copy(actions, MaxActions).Select(Freeze).ToArray());
        if (Actions.Count == 0) throw Invalid("At least one action is required.");
        foreach (var register in Registers) Name(register.Name);
        Distinct(Registers.Select(x => x.Name));
        Distinct(Actions.Select(x => x.Name));
        registerIndex = Registers.Select((x, i) => (x.Name, i)).ToDictionary(x => x.Name, x => x.i, StringComparer.Ordinal);
        foreach (var action in Actions) Validate(action);
        Digest = Convert.ToHexStringLower(SHA256.HashData(Canonical()));
    }

    public string InitialControl { get; }
    public IReadOnlyList<SymbolicRegister> Registers { get; }
    public IReadOnlyList<SymbolicAction> Actions { get; }
    /// <summary>SHA-256 of the canonical declaration, including action order, which decides ties between witnesses.</summary>
    public string Digest { get; }

    internal SymbolicState Initial => new(InitialControl, Registers.Select(x => (Int128)x.Initial).ToArray());
    internal int RegisterIndex(string name) => registerIndex.TryGetValue(name, out var i) ? i : -1;

    internal static int ParameterIndex(SymbolicAction action, string name)
    {
        for (var i = 0; i < action.Parameters.Count; i++) if (action.Parameters[i].Name == name) return i;
        return -1;
    }

    /// <summary>Concrete semantics, used to replay solver witnesses. Null means the step is not enabled.</summary>
    internal SymbolicState? Step(SymbolicState state, SymbolicAction action, IReadOnlyList<long> values)
    {
        if (action.From is not null && !action.From.Contains(state.Control, StringComparer.Ordinal)) return null;
        for (var i = 0; i < values.Count; i++)
            if (values[i] < action.Parameters[i].Minimum || values[i] > action.Parameters[i].Maximum) return null;
        // Validated sizes and the depth bound keep every intermediate value far inside Int128.
        Int128 Evaluate(LinearExpression e)
        {
            Int128 total = e.Constant;
            foreach (var t in e.Terms)
                total += t.Coefficient * (RegisterIndex(t.Variable) is >= 0 and var r ? state.Registers[r] : values[ParameterIndex(action, t.Variable)]);
            return total;
        }
        foreach (var guard in action.Guards)
        {
            var (left, right) = (Evaluate(guard.Left), Evaluate(guard.Right));
            if (!(guard.Comparison switch
                {
                    NumericComparison.AtMost => left <= right,
                    NumericComparison.LessThan => left < right,
                    NumericComparison.AtLeast => left >= right,
                    NumericComparison.GreaterThan => left > right,
                    NumericComparison.EqualTo => left == right,
                    _ => left != right
                })) return null;
        }
        var registers = (Int128[])state.Registers.Clone();
        foreach (var effect in action.Effects) registers[RegisterIndex(effect.Register)] += Evaluate(effect.Increase);
        return new(action.To ?? state.Control, registers);
    }

    internal static EvidenceEvent? Emit(Guid workspaceId, SymbolicAction action, IReadOnlyList<long> values, int ordinal) =>
        action.Event is not { } e ? null : new(new Guid(ordinal, 0, 0, [0x5e, 0, 0, 0, 0, 0, 0, 0]), workspaceId, ordinal,
            e.Type, e.SubjectId, e.ActorId, null, e.Fields.ToDictionary(x => x.Key, x => x.Value switch
            {
                SymbolicField.Constant c => c.Value,
                SymbolicField.Parameter { Currency: null } p => new EvidenceValue.Integer(values[ParameterIndex(action, p.Name)]),
                SymbolicField.Parameter p => new EvidenceValue.Money(values[ParameterIndex(action, p.Name)], p.Currency!),
                _ => throw new InvalidOperationException("Closed field hierarchy.")
            }, StringComparer.Ordinal));

    private static ArgumentException Invalid(string message) => new(message);

    // The engine's own symbol grammar, so every name can appear in evidence unchanged.
    private static string Name(string? value) => new EvidenceValue.Symbol(value!).Name;

    private static void Distinct(IEnumerable<string> names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (!names.All(seen.Add)) throw Invalid("Names must be unique.");
    }

    private static ReadOnlyCollection<T> Copy<T>(IReadOnlyList<T>? items, int max) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var copy = items.Take(max + 1).ToArray();
        if (copy.Length > max || copy.Any(x => x is null)) throw Invalid("Workflow parts are bounded and never null.");
        return Array.AsReadOnly(copy);
    }

    // The stated count is checked first, but it is the caller's claim, so the read is bounded as well.
    private static ReadOnlyDictionary<string, SymbolicField> Copy(IReadOnlyDictionary<string, SymbolicField>? fields)
    {
        if (fields is null) throw Invalid("Event fields are required.");
        if (fields.Count > EvidenceEvent.MaxFields) throw Invalid("An event has too many fields.");
        var copy = fields.Take(EvidenceEvent.MaxFields + 1).ToArray();
        if (copy.Length > EvidenceEvent.MaxFields) throw Invalid("An event has too many fields.");
        return copy.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal).AsReadOnly();
    }

    private static LinearExpression Freeze(LinearExpression? e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e with { Terms = Copy(e.Terms, MaxItems) };
    }

    private static SymbolicAction Freeze(SymbolicAction a) => a with
    {
        From = a.From is null ? null : Copy(a.From, MaxItems),
        Parameters = Copy(a.Parameters, MaxParameters),
        Guards = Array.AsReadOnly(Copy(a.Guards, MaxItems).Select(g => g with { Left = Freeze(g.Left), Right = Freeze(g.Right) }).ToArray()),
        Effects = Array.AsReadOnly(Copy(a.Effects, MaxItems).Select(x => x with { Increase = Freeze(x.Increase) }).ToArray()),
        Event = a.Event is null ? null : a.Event with
        {
            Fields = Copy(a.Event.Fields)
        }
    };

    private void Validate(SymbolicAction action)
    {
        Name(action.Name);
        if (action.From is { Count: 0 }) throw Invalid("An action needs at least one source state, or null for any.");
        foreach (var state in action.From ?? []) Name(state);
        if (action.To is not null) Name(action.To);
        foreach (var p in action.Parameters)
        {
            Name(p.Name);
            if (p.Minimum > p.Maximum) throw Invalid("A parameter range is empty.");
        }
        Distinct(action.Parameters.Select(x => x.Name).Concat(Registers.Select(x => x.Name)));

        void Terms(LinearExpression e, bool registersAllowed)
        {
            foreach (var t in e.Terms)
                if (Math.Abs((long)t.Coefficient) > MaxCoefficient || ParameterIndex(action, t.Variable) < 0 &&
                    !(registersAllowed && RegisterIndex(t.Variable) >= 0))
                    throw Invalid("A term has an unknown variable or an oversized coefficient.");
        }
        foreach (var g in action.Guards)
        {
            if (!Enum.IsDefined(g.Comparison)) throw Invalid("Unknown comparison.");
            Terms(g.Left, true);
            Terms(g.Right, true);
        }
        foreach (var e in action.Effects)
        {
            if (RegisterIndex(e.Register) < 0) throw Invalid("An effect names an unknown register.");
            Terms(e.Increase, false);
        }
        foreach (var field in action.Event?.Fields.Values ?? [])
            if (field is null or SymbolicField.Constant { Value: null } ||
                field is SymbolicField.Parameter p && ParameterIndex(action, p.Name) < 0)
                throw Invalid("An event field has no value or names an unknown parameter.");
        // Building one real event applies every evidence rule (names, IDs, currency, field count) up front.
        Emit(new Guid(1, 0, 0, new byte[8]), action, action.Parameters.Select(x => x.Minimum).ToArray(), 1);
    }

    private byte[] Canonical()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            void Expression(string name, LinearExpression e)
            {
                w.WriteStartObject(name);
                w.WriteNumber("constant", e.Constant);
                w.WriteStartArray("terms");
                foreach (var t in e.Terms) { w.WriteStartArray(); w.WriteNumberValue(t.Coefficient); w.WriteStringValue(t.Variable); w.WriteEndArray(); }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteStartObject();
            w.WriteNumber("symbolicWorkflowSchema", 1);
            w.WriteString("initialControl", InitialControl);
            w.WriteStartObject("registers");
            foreach (var r in Registers) w.WriteNumber(r.Name, r.Initial);
            w.WriteEndObject();
            w.WriteStartArray("actions");
            foreach (var a in Actions)
            {
                w.WriteStartObject();
                w.WriteString("name", a.Name);
                if (a.From is not null)
                {
                    w.WriteStartArray("from");
                    foreach (var s in a.From) w.WriteStringValue(s);
                    w.WriteEndArray();
                }
                if (a.To is not null) w.WriteString("to", a.To);
                w.WriteStartArray("parameters");
                foreach (var p in a.Parameters)
                {
                    w.WriteStartArray(); w.WriteStringValue(p.Name); w.WriteNumberValue(p.Minimum); w.WriteNumberValue(p.Maximum); w.WriteEndArray();
                }
                w.WriteEndArray();
                w.WriteStartArray("guards");
                foreach (var g in a.Guards)
                {
                    w.WriteStartObject();
                    w.WriteString("comparison", g.Comparison.ToString());
                    Expression("left", g.Left);
                    Expression("right", g.Right);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteStartArray("effects");
                foreach (var e in a.Effects)
                {
                    w.WriteStartObject();
                    w.WriteString("register", e.Register);
                    Expression("increase", e.Increase);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                if (a.Event is { } ev)
                {
                    w.WriteStartObject("event");
                    w.WriteString("type", ev.Type);
                    w.WriteString("subjectId", ev.SubjectId);
                    if (ev.ActorId is Guid actor) w.WriteString("actorId", actor);
                    w.WriteStartObject("fields");
                    foreach (var name in ev.Fields.Keys.Order(StringComparer.Ordinal))
                        w.WriteString(name, ev.Fields[name] switch
                        {
                            SymbolicField.Parameter p => $"parameter/{p.Name}/{p.Currency}",
                            SymbolicField.Constant { Value: EvidenceValue.Integer v } => string.Create(CultureInfo.InvariantCulture, $"integer/{v.Value}"),
                            SymbolicField.Constant { Value: EvidenceValue.Money v } => string.Create(CultureInfo.InvariantCulture, $"money/{v.MinorUnits}/{v.Currency}"),
                            SymbolicField.Constant { Value: EvidenceValue.Symbol v } => $"symbol/{v.Name}",
                            SymbolicField.Constant { Value: EvidenceValue.Flag v } => $"flag/{v.Value}",
                            SymbolicField.Constant { Value: EvidenceValue.Reference v } => $"reference/{v.Id:N}",
                            _ => "unknown"
                        });
                    w.WriteEndObject();
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return stream.ToArray();
    }
}
