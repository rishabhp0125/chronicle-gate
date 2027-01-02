using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Z3;

namespace ChronicleGate.Invariants.Solver;

/// <summary>Bounded symbolic search for a run of a declared workflow that breaks a hard rule. Unlike
/// BoundedExplorer it covers whole numeric ranges rather than a few sampled amounts. Supports field-bound,
/// aggregate-bound and state-transition rules; every other kind is Unsupported. No I/O, and no effect outside
/// the process. Cancellation throws and returns no result.</summary>
public static class SymbolicSearch
{
    private sealed class OpenRule(InvariantRule rule)
    {
        internal readonly InvariantRule Rule = rule;
        internal RuleEncoding? Encoding;
        internal SymbolicOutcome? Outcome;
        internal SymbolicReason Reason;
        internal int CheckedDepth;
        internal bool Exercised;
        internal SymbolicWitness? Witness;

        internal void Close(SymbolicOutcome outcome, SymbolicReason reason = SymbolicReason.None) => (Outcome, Reason) = (outcome, reason);
    }

    public static SymbolicSearchResult Search(Guid authorizedWorkspaceId, InvariantRuleSet rules, SymbolicWorkflow workflow,
        Guid candidateId, SymbolicBounds? bounds = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(workflow);
        if (authorizedWorkspaceId == Guid.Empty || rules.WorkspaceId != authorizedWorkspaceId || candidateId == Guid.Empty)
            throw new ArgumentException("Rules must belong to the authorized workspace and a candidate is required.");
        ct.ThrowIfCancellationRequested();
        try { return Solve(authorizedWorkspaceId, rules, workflow, candidateId, bounds ?? SymbolicBounds.Default, ct); }
        finally
        {
            // Z3 frees a context's native memory (about 17 MB even for a small search) only once every term
            // created in it is finalized. The collector cannot see that memory, so without this it is not reclaimed.
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    // Separate and never inlined, so no Z3 object is still referenced when the caller collects.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SymbolicSearchResult Solve(Guid authorizedWorkspaceId, InvariantRuleSet rules, SymbolicWorkflow workflow,
        Guid candidateId, SymbolicBounds bounds, CancellationToken ct)
    {
        var open = rules.Rules.Where(x => x.Severity == InvariantSeverity.Hard).Select(x => new OpenRule(x)).ToArray();
        var terminated = false;
        using (var z = new Context())
        using (var queries = new Queries(z, bounds, ct))
        {
            try { terminated = Run(z, queries, authorizedWorkspaceId, rules, workflow, candidateId, bounds, open, ct); }
            catch (Z3Exception)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var rule in open.Where(x => x.Outcome is null)) rule.Close(SymbolicOutcome.Inconclusive, SymbolicReason.SolverError);
            }
        }
        ct.ThrowIfCancellationRequested();
        return new(rules, workflow, candidateId, bounds, terminated, open.Select(x =>
            new SymbolicRuleResult(x.Rule, x.Outcome!.Value, x.Reason, x.CheckedDepth, x.Exercised, x.Witness)).ToArray());
    }

    private static bool Run(Context z, Queries queries, Guid workspace, InvariantRuleSet rules, SymbolicWorkflow workflow,
        Guid candidate, SymbolicBounds bounds, OpenRule[] open, CancellationToken ct)
    {
        var encoding = new WorkflowEncoding(z, workflow);
        foreach (var rule in open)
            if (RuleEncoding.TryCreate(rule.Rule, encoding, out var reason) is { } encoded) rule.Encoding = encoded;
            else rule.Close(SymbolicOutcome.Unsupported, reason);

        var terminated = false;
        for (var depth = 1; depth <= bounds.MaxDepth && open.Any(x => x.Outcome is null); depth++)
        {
            var step = depth - 1;
            queries.Assert(encoding.AddStep());
            var feasible = queries.Check();
            if (feasible == Status.UNSATISFIABLE)
            {
                terminated = true; // No run is this long, so no longer one exists either.
                break;
            }
            foreach (var rule in open.Where(x => x.Outcome is null))
            {
                if (feasible == Status.UNKNOWN)
                {
                    rule.Close(SymbolicOutcome.Inconclusive, queries.Doubt);
                    continue;
                }
                // An undecided answer leaves Exercised false, which a consumer must treat as not exercised.
                rule.Exercised = rule.Exercised || queries.Check(rule.Encoding!.Applies(step)) == Status.SATISFIABLE;
                queries.Push();
                queries.Assert(rule.Encoding!.Violated(step));
                switch (queries.Check())
                {
                    case Status.UNSATISFIABLE: rule.CheckedDepth = depth; break;
                    case Status.UNKNOWN: rule.Close(SymbolicOutcome.Inconclusive, queries.Doubt); break;
                    default:
                        var (steps, canonical) = Reduce(z, queries, encoding, depth);
                        rule.Witness = Confirm(workspace, rules, workflow, candidate, rule.Rule, steps, canonical, ct);
                        if (rule.Witness is null) rule.Close(SymbolicOutcome.Inconclusive, SymbolicReason.WitnessNotConfirmed);
                        else
                        {
                            rule.Exercised = true;
                            rule.Close(SymbolicOutcome.ViolationFound);
                        }
                        break;
                }
                queries.Pop();
            }
        }
        foreach (var rule in open.Where(x => x.Outcome is null)) rule.Close(SymbolicOutcome.NoViolationWithinBounds);
        return terminated;
    }

    // Fixes each action and then each parameter to its smallest feasible value, in run order. The result is the
    // unique first witness, so it does not depend on which model the solver happened to return.
    private static (SymbolicStep[] Steps, bool Canonical) Reduce(Context z, Queries queries, WorkflowEncoding encoding, int depth)
    {
        var model = queries.Model;
        var canonical = true;
        long Value(Expr e) => ((IntNum)model.Eval(e, true)).Int64;

        bool Improve(BoolExpr assumption) // False when refuted or undecided; the latter ends the reduction.
        {
            var status = queries.Check(assumption);
            if (status == Status.SATISFIABLE) model = queries.Model;
            else if (status == Status.UNKNOWN) canonical = false;
            return status == Status.SATISFIABLE;
        }

        for (var i = 0; i < depth && canonical; i++)
        {
            var action = encoding.Action(i);
            for (var a = 0; a < Value(action) && canonical; a++)
                if (Improve(z.MkEq(action, z.MkInt(a)))) break;
            if (!canonical) break;
            var chosen = (int)Value(action);
            queries.Assert(z.MkEq(action, z.MkInt(chosen)));
            for (var p = 0; p < encoding.Workflow.Actions[chosen].Parameters.Count && canonical; p++)
            {
                var variable = encoding.Parameter(i, chosen, p);
                var low = encoding.Workflow.Actions[chosen].Parameters[p].Minimum;
                while (canonical && low < Value(variable))
                {
                    var middle = (long)(((Int128)low + Value(variable) - 1) >> 1); // Floors, so below the known value.
                    if (!Improve(z.MkLe(variable, z.MkInt(middle))) && canonical) low = middle + 1;
                }
                if (canonical) queries.Assert(z.MkEq(variable, z.MkInt(low)));
            }
        }
        var steps = new SymbolicStep[depth];
        for (var i = 0; i < depth; i++)
        {
            var a = (int)Value(encoding.Action(i));
            var action = encoding.Workflow.Actions[a];
            steps[i] = new(action.Name, Array.AsReadOnly(Enumerable.Range(0, action.Parameters.Count)
                .Select(p => Value(encoding.Parameter(i, a, p))).ToArray()));
        }
        return (steps, canonical);
    }

    // A solver answer alone is never reported. The run must be enabled in the declared workflow and the ordinary
    // verifier must fail the same rule on the evidence it produces.
    private static SymbolicWitness? Confirm(Guid workspace, InvariantRuleSet rules, SymbolicWorkflow workflow, Guid candidate,
        InvariantRule rule, SymbolicStep[] steps, bool canonical, CancellationToken ct)
    {
        var state = workflow.Initial;
        var events = new List<EvidenceEvent>();
        foreach (var step in steps)
        {
            var action = workflow.Actions.Single(x => x.Name == step.Action);
            if (workflow.Step(state, action, step.ParameterValues) is not { } next) return null;
            state = next;
            if (SymbolicWorkflow.Emit(workspace, action, step.ParameterValues, events.Count + 1) is { } e) events.Add(e);
        }
        var report = InvariantVerifier.Verify(workspace, rules, new EvidenceTrace(workspace, events, EvidenceCompleteness.Complete,
            EvidenceOrdering.RecordedSequence, EvidenceProvenance.Simulated, candidate), null, ct);
        return report.Results.Single(x => x.RuleId == rule.RuleId).Outcome == InvariantOutcome.Fail
            ? new(steps, canonical, report) : null;
    }

    /// <summary>One incremental solver with a work limit per query, one deadline, and prompt cancellation.</summary>
    private sealed class Queries : IDisposable
    {
        private readonly Context z;
        private readonly Microsoft.Z3.Solver solver;
        private readonly SymbolicBounds bounds;
        private readonly CancellationToken ct;
        private readonly long started = Stopwatch.GetTimestamp();
        private readonly Timer? canceller;

        internal Queries(Context z, SymbolicBounds bounds, CancellationToken ct)
        {
            this.z = z;
            this.bounds = bounds;
            this.ct = ct;
            solver = z.MkSolver();
            // Z3 ignores an interrupt that arrives between queries, so it is repeated until the search ends.
            if (ct.CanBeCanceled) canceller = new(_ => { if (ct.IsCancellationRequested) z.Interrupt(); }, null, 10, 10);
        }

        internal SymbolicReason Doubt { get; private set; }
        internal Model Model => solver.Model;
        internal void Assert(params BoolExpr[] constraints) => solver.Assert(constraints);
        internal void Push() => solver.Push();
        internal void Pop() => solver.Pop();

        internal Status Check(params Expr[] assumptions)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = bounds.MaxMilliseconds - (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (remaining <= 0)
            {
                Doubt = SymbolicReason.TimeLimit;
                return Status.UNKNOWN;
            }
            using var parameters = z.MkParams();
            parameters.Add("random_seed", 0u);
            parameters.Add("rlimit", (uint)bounds.MaxResourcePerQuery);
            parameters.Add("timeout", (uint)remaining);
            solver.Parameters = parameters;
            var status = solver.Check(assumptions);
            ct.ThrowIfCancellationRequested();
            if (status == Status.UNKNOWN)
                // Z3 reports the same text for both limits; only the clock tells them apart.
                Doubt = Stopwatch.GetElapsedTime(started).TotalMilliseconds >= bounds.MaxMilliseconds ? SymbolicReason.TimeLimit
                    : solver.ReasonUnknown.Contains("cancel", StringComparison.Ordinal) ||
                      solver.ReasonUnknown.Contains("resource", StringComparison.Ordinal) ? SymbolicReason.ResourceLimit
                    : SymbolicReason.SolverIncomplete;
            return status;
        }

        public void Dispose()
        {
            if (canceller is not null)
            {
                // The context must outlive any interrupt callback already running.
                using var stopped = new ManualResetEvent(false);
                if (canceller.Dispose(stopped)) stopped.WaitOne();
            }
            solver.Dispose();
        }
    }
}
