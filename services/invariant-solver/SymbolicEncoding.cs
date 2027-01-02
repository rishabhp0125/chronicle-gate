using Microsoft.Z3;

namespace ChronicleGate.Invariants.Solver;

// Unrolls the workflow into linear integer constraints. Integers are unbounded, so nothing can overflow.
internal sealed class WorkflowEncoding
{
    private readonly Context z;
    private readonly List<IntExpr> actions = [];
    private readonly List<IntExpr[][]> parameters = [];
    private readonly Dictionary<string, int> controls = new(StringComparer.Ordinal);
    private ArithExpr control;
    private ArithExpr[] registers;

    internal WorkflowEncoding(Context z, SymbolicWorkflow workflow)
    {
        this.z = z;
        Workflow = workflow;
        control = z.MkInt(Control(workflow.InitialControl));
        registers = workflow.Registers.Select(x => (ArithExpr)z.MkInt(x.Initial)).ToArray();
    }

    internal Context Z => z;
    internal SymbolicWorkflow Workflow { get; }
    internal IntExpr Action(int step) => actions[step];
    internal IntExpr Parameter(int step, int action, int index) => parameters[step][action][index];
    internal BoolExpr Chosen(int step, int action) => z.MkEq(actions[step], z.MkInt(action));

    private int Control(string name)
    {
        if (!controls.TryGetValue(name, out var id)) controls.Add(name, id = controls.Count);
        return id;
    }

    internal BoolExpr Compare(ArithExpr left, NumericComparison comparison, ArithExpr right) => comparison switch
    {
        NumericComparison.AtMost => z.MkLe(left, right),
        NumericComparison.LessThan => z.MkLt(left, right),
        NumericComparison.AtLeast => z.MkGe(left, right),
        NumericComparison.GreaterThan => z.MkGt(left, right),
        NumericComparison.EqualTo => z.MkEq(left, right),
        NumericComparison.NotEqualTo => z.MkNot(z.MkEq(left, right)),
        _ => throw new InvalidOperationException("Validated comparison.")
    };

    internal BoolExpr[] AddStep()
    {
        var step = actions.Count;
        var action = z.MkIntConst($"action_{step}");
        actions.Add(action);
        parameters.Add(Workflow.Actions.Select((a, i) => a.Parameters.Select((_, p) => z.MkIntConst($"p_{step}_{i}_{p}")).ToArray()).ToArray());
        var nextControl = z.MkIntConst($"control_{step + 1}");
        var nextRegisters = registers.Select((_, r) => z.MkIntConst($"r_{step + 1}_{r}")).ToArray();
        var constraints = new List<BoolExpr> { z.MkGe(action, z.MkInt(0)), z.MkLt(action, z.MkInt(Workflow.Actions.Count)) };
        for (var i = 0; i < Workflow.Actions.Count; i++)
        {
            var declared = Workflow.Actions[i];
            var effect = new List<BoolExpr>();
            for (var p = 0; p < declared.Parameters.Count; p++)
            {
                constraints.Add(z.MkGe(Parameter(step, i, p), z.MkInt(declared.Parameters[p].Minimum)));
                constraints.Add(z.MkLe(Parameter(step, i, p), z.MkInt(declared.Parameters[p].Maximum)));
            }
            if (declared.From is not null)
                effect.Add(z.MkOr(declared.From.Select(x => z.MkEq(control, z.MkInt(Control(x))))));
            ArithExpr Linear(LinearExpression e) => z.MkAdd(e.Terms.Select(t => z.MkMul(z.MkInt(t.Coefficient),
                Workflow.RegisterIndex(t.Variable) is >= 0 and var r ? registers[r]
                    : Parameter(step, i, SymbolicWorkflow.ParameterIndex(declared, t.Variable)))).Prepend(z.MkInt(e.Constant)));
            foreach (var guard in declared.Guards) effect.Add(Compare(Linear(guard.Left), guard.Comparison, Linear(guard.Right)));
            effect.Add(z.MkEq(nextControl, declared.To is null ? control : z.MkInt(Control(declared.To))));
            for (var r = 0; r < registers.Length; r++)
                effect.Add(z.MkEq(nextRegisters[r], z.MkAdd(declared.Effects.Where(x => Workflow.RegisterIndex(x.Register) == r)
                    .Select(x => Linear(x.Increase)).Prepend(registers[r]))));
            constraints.Add(z.MkImplies(Chosen(step, i), z.MkAnd(effect)));
        }
        control = nextControl;
        registers = nextRegisters;
        return constraints.ToArray();
    }
}

// The same rule semantics as the verifier, restricted to workflows whose events always carry well-typed
// evidence. Anything the verifier could find inconclusive is refused here instead of being approximated.
internal abstract class RuleEncoding(WorkflowEncoding workflow, int[] applicable)
{
    protected WorkflowEncoding Workflow { get; } = workflow;
    protected Context Z => Workflow.Z;

    internal BoolExpr Applies(int step) => Z.MkOr(applicable.Select(a => Workflow.Chosen(step, a)));

    /// <summary>The rule is broken by the event at this step. Steps are supplied once each, in order.</summary>
    internal abstract BoolExpr Violated(int step);

    internal static RuleEncoding? TryCreate(InvariantRule rule, WorkflowEncoding workflow, out SymbolicReason reason)
    {
        reason = SymbolicReason.EvidenceShape;
        switch (rule)
        {
            case FieldBoundRule r: return FieldBound.Create(r, workflow);
            case AggregateBoundRule r: return Aggregate.Create(r, workflow);
            case StateTransitionRule r: return Transition.Create(r, workflow);
            default: reason = SymbolicReason.RuleKind; return null;
        }
    }

    private static int[] Emitting(WorkflowEncoding workflow, string? type) => type is null ? [] : Enumerable.Range(0, workflow.Workflow.Actions.Count)
        .Where(i => workflow.Workflow.Actions[i].Event?.Type == type).ToArray();

    // A quantity known for every run: a constant, or a parameter with a known range.
    private sealed record Amount(int? Parameter, long Minimum, string? Currency)
    {
        internal ArithExpr At(WorkflowEncoding w, int step, int action) => Parameter is int p ? w.Parameter(step, action, p) : w.Z.MkInt(Minimum);
    }

    private static Amount? Read(SymbolicAction action, string field) => action.Event!.Fields.GetValueOrDefault(field) switch
    {
        SymbolicField.Parameter p => new(SymbolicWorkflow.ParameterIndex(action, p.Name),
            action.Parameters[SymbolicWorkflow.ParameterIndex(action, p.Name)].Minimum, p.Currency),
        SymbolicField.Constant { Value: EvidenceValue.Integer v } => new(null, v.Value, null),
        SymbolicField.Constant { Value: EvidenceValue.Money v } => new(null, v.MinorUnits, v.Currency),
        _ => null
    };

    private static string? ReadSymbol(SymbolicAction action, string field) =>
        action.Event!.Fields.GetValueOrDefault(field) is SymbolicField.Constant { Value: EvidenceValue.Symbol v } ? v.Name : null;

    private sealed class FieldBound(WorkflowEncoding w, int[] applicable, FieldBoundRule rule, (Amount Left, Amount Right)[] sides)
        : RuleEncoding(w, applicable)
    {
        internal static FieldBound? Create(FieldBoundRule rule, WorkflowEncoding w)
        {
            var emitting = Emitting(w, rule.EventType);
            var sides = new (Amount, Amount)[emitting.Length];
            for (var i = 0; i < emitting.Length; i++)
            {
                var action = w.Workflow.Actions[emitting[i]];
                var right = rule.Bound.Constant is { } c ? new Amount(null, (long)c.Value, c.Currency) : Read(action, rule.Bound.Field!);
                if (Read(action, rule.Field) is not { } left || right is null || left.Currency != right.Currency) return null;
                sides[i] = (left, right);
            }
            return new(w, emitting, rule, sides);
        }

        private readonly int[] actions = applicable;
        internal override BoolExpr Violated(int step) => Z.MkOr(actions.Select((a, i) => Z.MkAnd(Workflow.Chosen(step, a),
            Z.MkNot(Workflow.Compare(sides[i].Left.At(Workflow, step, a), rule.Comparison, sides[i].Right.At(Workflow, step, a))))));
    }

    private sealed class Aggregate(WorkflowEncoding w, int[] applicable, long? constantLimit,
        (int Action, Amount Amount, bool Limit)[][] groups) : RuleEncoding(w, applicable)
    {
        private readonly ArithExpr[] used = groups.Select(_ => (ArithExpr)w.Z.MkInt(0)).ToArray();
        private readonly ArithExpr[] limits = groups.Select(_ => (ArithExpr)w.Z.MkInt(constantLimit ?? 0)).ToArray();

        internal static Aggregate? Create(AggregateBoundRule rule, WorkflowEncoding w)
        {
            var groups = new Dictionary<object, List<(int, Amount, bool)>>();
            var currencies = new Dictionary<object, string?>();
            var contributing = Emitting(w, rule.EventType);
            foreach (var (a, limit) in contributing.Select(a => (a, false)).Concat(Emitting(w, rule.LimitEventType).Select(a => (a, true))))
            {
                var action = w.Workflow.Actions[a];
                object? key = rule.GroupBy is null ? action.Event!.SubjectId
                    : action.Event!.Fields.GetValueOrDefault(rule.GroupBy) is SymbolicField.Constant
                        { Value: EvidenceValue.Reference or EvidenceValue.Symbol } c ? c.Value : null;
                var field = limit ? rule.Limit.Field : rule.AmountField;
                var amount = field is null ? new Amount(null, 1, null) : Read(action, field);
                if (key is null || amount is null || amount.Minimum < 0) return null;
                if (!groups.TryGetValue(key, out var group))
                {
                    groups.Add(key, group = []);
                    currencies.Add(key, rule.Limit.Constant is { } constant ? constant.Currency : amount.Currency);
                }
                if (currencies[key] != amount.Currency) return null;
                group.Add((a, amount, limit));
            }
            return new(w, contributing, rule.Limit.Constant is { } x ? (long)x.Value : null, groups.Values.Select(x => x.ToArray()).ToArray());
        }

        // Limits only grow, so a total above its limit here means a contributing event put it there. That makes
        // the running and the final scope agree at the first violating length.
        internal override BoolExpr Violated(int step)
        {
            for (var g = 0; g < groups.Length; g++)
                foreach (var (action, amount, limit) in groups[g])
                {
                    var totals = limit ? limits : used;
                    totals[g] = Z.MkAdd(totals[g], (ArithExpr)Z.MkITE(Workflow.Chosen(step, action), amount.At(Workflow, step, action), Z.MkInt(0)));
                }
            return Z.MkOr(groups.Select((_, g) => Z.MkGt(used[g], limits[g])));
        }
    }

    private sealed class Transition(WorkflowEncoding w, int[] applicable, StateTransitionRule rule, (string? From, string To)[] moves)
        : RuleEncoding(w, applicable)
    {
        private readonly int[] actions = applicable;
        private readonly Dictionary<Guid, ArithExpr> prior = [];
        private readonly Dictionary<string, int> states = new(StringComparer.Ordinal);

        internal static Transition? Create(StateTransitionRule rule, WorkflowEncoding w)
        {
            var emitting = Emitting(w, rule.EventType);
            var moves = new (string?, string)[emitting.Length];
            for (var i = 0; i < emitting.Length; i++)
            {
                var action = w.Workflow.Actions[emitting[i]];
                var from = rule.FromField is null ? null : ReadSymbol(action, rule.FromField);
                if (ReadSymbol(action, rule.StateField) is not { } to || rule.FromField is not null && from is null) return null;
                moves[i] = (from, to);
            }
            return new(w, emitting, rule, moves);
        }

        private IntNum State(string name)
        {
            if (!states.TryGetValue(name, out var id)) states.Add(name, id = states.Count);
            return Z.MkInt(id);
        }

        internal override BoolExpr Violated(int step)
        {
            var broken = new List<BoolExpr>();
            var next = new Dictionary<Guid, ArithExpr>();
            for (var i = 0; i < actions.Length; i++)
            {
                var (from, to) = moves[i];
                var subject = Workflow.Workflow.Actions[actions[i]].Event!.SubjectId;
                if (!prior.TryGetValue(subject, out var before)) prior.Add(subject, before = State(rule.InitialState));
                var legal = from is null
                    ? Z.MkOr(rule.Transitions.Where(x => x.To == to).Select(x => Z.MkEq(before, State(x.From))))
                    : rule.Transitions.Contains(new(from, to)) ? Z.MkEq(before, State(from)) : Z.MkFalse();
                var chosen = Workflow.Chosen(step, actions[i]);
                broken.Add(Z.MkAnd(chosen, Z.MkNot(legal)));
                next[subject] = (ArithExpr)Z.MkITE(chosen, State(to), next.GetValueOrDefault(subject, before));
            }
            foreach (var (subject, state) in next) prior[subject] = state;
            return Z.MkOr(broken);
        }
    }
}
