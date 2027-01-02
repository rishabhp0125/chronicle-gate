using ChronicleGate.Invariants;
using FsCheck;
using FsCheck.Fluent;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace ChronicleGate.Tests;

// FsCheck with a fixed seed per property. A failure reports the seed of the exact failing case and the shrunk
// case; INVARIANT_PROPERTY_SEED replaces every seed to explore other cases locally.
internal static class Property
{
    internal static void Check<T>(ulong seed, int cases, Arbitrary<T> cases_, Action<T> property)
    {
        if (ulong.TryParse(Environment.GetEnvironmentVariable("INVARIANT_PROPERTY_SEED"), out var other)) seed = unchecked(other * 1_000_003 + seed);
        var recorder = Record(new Rnd(seed), null, cases, cases_, property);
        if (recorder.Failure is { } f)
            throw new InvalidOperationException($"Seed {seed}; replay {f.Replay} at size {f.Size}; {f.Shrinks} shrinks.\nShrunk: {f.Shrunk}\nOriginal: {f.Original}", f.Error);
        if (!recorder.Passed) throw new InvalidOperationException("The property did not complete its cases.");
    }

    internal sealed record Counter<T>(T Original, T Shrunk, Rnd Replay, int Size, int Shrinks, Exception? Error);

    internal static Recorder<T> Record<T>(Rnd seed, int? size, int cases, Arbitrary<T> arbitrary, Action<T> property)
    {
        var recorder = new Recorder<T>();
        FsCheck.Check.One(Config.Quick.WithMaxTest(cases).WithRunner(recorder).WithReplay(FSharpOption<FsCheck.Replay>.Some(new(seed,
            size is int s ? FSharpOption<int>.Some(s) : FSharpOption<int>.None))), Prop.ForAll(arbitrary, property));
        return recorder;
    }

    internal sealed class Recorder<T> : IRunner
    {
        internal Counter<T>? Failure { get; private set; }
        internal bool Passed { get; private set; }
        private int shrinks;
        public void OnStartFixture(Type t) { }
        public void OnArguments(int n, FSharpList<object> args, FSharpFunc<int, FSharpFunc<FSharpList<object>, string>> every) { }
        public void OnShrink(FSharpList<object> args, FSharpFunc<FSharpList<object>, string> every) => shrinks++;
        public void OnFinished(string name, TestResult result)
        {
            Passed = result.IsPassed;
            if (result is TestResult.Failed f)
                Failure = new((T)f.Item2.Head, (T)f.Item3.Head, f.Item6, f.Item7, shrinks, (f.Item4 as Outcome.Failed)?.Item);
        }
    }
}

[Flags]
internal enum Hide { None = 0, Amount = 1, Other = 2, Ref = 4, Symbol = 8, From = 16, Flag = 32, Owner = 64, Actor = 128, Time = 256, Missing = 512, Drop = 1024 }

// One fully known event carrying every field any generated rule may read.
internal sealed record Fact(int Type, int Subject, int Actor, long Amount, long Other, int Ref, int Symbol, int From, bool Flag,
    bool Owned, int Elapsed, Hide Hide = Hide.None)
{
    internal static readonly string[] Types = ["alpha", "beta", "gamma"];
    internal static readonly string[] Symbols = ["north", "south", "east", "private-marker"];
}

internal sealed record RuleCase(InvariantRule Rule, Fact[] Facts)
{
    internal static readonly Guid RuleSetId = Guid.Parse("99999999-0000-0000-0000-000000000009");
    public override string ToString() => $"{RuleDocument.Write(Check.Set(Rule))}\n  {string.Join("\n  ", Facts.Select(x => x.ToString()))}";

    internal EvidenceEvent[] Known() => Build(false);
    internal EvidenceEvent[] Degraded() => Build(true);

    private EvidenceEvent[] Build(bool degrade)
    {
        var events = new List<EvidenceEvent>();
        var seconds = 0;
        for (var i = 0; i < Facts.Length; i++)
        {
            var f = Facts[i];
            seconds += f.Elapsed;
            var hide = degrade ? f.Hide : Hide.None;
            if (hide.HasFlag(Hide.Drop)) continue;
            var fields = new Dictionary<string, EvidenceValue>();
            void Add(string name, Hide bit, EvidenceValue value)
            {
                if (!hide.HasFlag(bit)) fields.Add(name, value);
                else if (!hide.HasFlag(Hide.Missing)) fields.Add(name, new EvidenceValue.Unknown());
            }
            Add("amount", Hide.Amount, TraceBuilder.Usd(f.Amount));
            Add("other", Hide.Other, TraceBuilder.Usd(f.Other));
            Add("ref", Hide.Ref, TraceBuilder.Id(f.Ref + 1));
            Add("symbol", Hide.Symbol, TraceBuilder.Sym(Fact.Symbols[f.Symbol]));
            Add("from", Hide.From, TraceBuilder.Sym(Fact.Symbols[f.From]));
            Add("flag", Hide.Flag, new EvidenceValue.Flag(f.Flag));
            Add("owner", Hide.Owner, new EvidenceValue.Reference(f.Owned ? TraceBuilder.Workspace : TraceBuilder.Foreign));
            events.Add(new(new Guid(i + 1, 7, 7, new byte[8]), TraceBuilder.Workspace, i + 1, Fact.Types[f.Type], TraceBuilder.Ref(100 + f.Subject),
                hide.HasFlag(Hide.Actor) ? null : TraceBuilder.Ref(200 + f.Actor),
                hide.HasFlag(Hide.Time) ? null : TraceBuilder.Start.AddSeconds(seconds), fields));
        }
        return events.ToArray();
    }

    internal static EvidenceTrace Trace(IEnumerable<EvidenceEvent> events, EvidenceCompleteness completeness = EvidenceCompleteness.Complete,
        EvidenceOrdering ordering = EvidenceOrdering.RecordedSequence) =>
        new(TraceBuilder.Workspace, events, completeness, ordering, EvidenceProvenance.Simulated);
}

internal static class Generate
{
    private static Gen<bool> Bool => Gen.Elements(true, false);
    private static Gen<T?> Maybe<T>(Gen<T> gen) where T : class => Gen.OneOf(Gen.Constant<T?>(null), gen.Select(x => (T?)x));

    // Mostly small so rules are often tight; occasionally at the edge of the numeric range.
    private static Gen<long> Amounts => Gen.Frequency((12, Gen.Choose(0, 5).Select(x => (long)x)), (1, Gen.Constant(long.MaxValue)));
    private static Gen<long> Signed => Gen.Frequency((6, Gen.Choose(-4, 5).Select(x => (long)x)), (1, Gen.Elements(long.MinValue, long.MaxValue)));

    internal static Gen<Fact> Fact =>
        from type in Gen.Choose(0, 2)
        from ids in Gen.Choose(0, 1).Three()
        from amount in Amounts
        from other in Signed
        from symbol in Gen.Choose(0, 3).Two()
        from flag in Gen.Frequency((5, Gen.Constant(true)), (1, Gen.Constant(false)))
        from owned in Gen.Frequency((8, Gen.Constant(true)), (1, Gen.Constant(false)))
        from elapsed in Gen.Choose(0, 4)
        select new Fact(type, ids.Item1, ids.Item2, amount, other, ids.Item3, symbol.Item1, symbol.Item2, flag, owned, elapsed);

    private static Gen<Hide> Hidden => Gen.Frequency((3, Gen.Constant(Hide.None)),
        (2, Gen.Choose(0, 10).Two().Select(x => (Hide)(1 << x.Item1 | 1 << x.Item2))));

    private static Gen<NumericComparison> Comparison => Gen.Elements(Enum.GetValues<NumericComparison>());

    internal static Gen<InvariantRule> FieldBound => from c in Comparison
        from constant in Signed
        from useField in Bool
        select (InvariantRule)new FieldBoundRule("r", InvariantSeverity.Hard, "alpha", "other", c,
            useField ? NumericOperand.OfField("amount") : NumericOperand.Of(constant, "USD"));

    internal static Gen<InvariantRule> AggregateBound => from scope in Gen.Elements(Enum.GetValues<AggregateScope>())
        from grouping in Gen.Elements(null, "ref", "symbol")
        from mode in Gen.Choose(0, 2)
        from limit in Gen.Choose(0, 8)
        select (InvariantRule)new AggregateBoundRule("r", InvariantSeverity.Hard, "alpha", mode == 2 ? null : "amount",
            mode == 0 ? NumericOperand.OfField("amount") : mode == 1 ? NumericOperand.Of(limit, "USD") : NumericOperand.Of(limit / 2),
            mode == 0 ? "beta" : null, grouping, scope);

    private static Gen<string[]> SomeSymbols => Gen.SubListOf("north", "south", "east").Where(x => x.Count > 0).Select(x => x.ToArray());

    private static Gen<InvariantRule> Membership => from symbols in SomeSymbols
        from mode in Gen.Elements(Enum.GetValues<MembershipMode>())
        select (InvariantRule)new MembershipRule("r", InvariantSeverity.Hard, "alpha", "symbol", mode, symbols);

    internal static Gen<InvariantRule> Transitions => from pairs in Gen.Choose(0, 2).Two().ListOf(7)
        from first in Gen.Choose(0, 2)
        from useFrom in Bool
        select (InvariantRule)new StateTransitionRule("r", InvariantSeverity.Hard, "alpha", "symbol", useFrom ? "from" : null, "north",
            pairs.Append((0, first)).Distinct().Select(x => new StateTransition(Tests.Fact.Symbols[x.Item1], Tests.Fact.Symbols[x.Item2])));

    private static Gen<InvariantRule> Uniqueness => from keys in Gen.SubListOf("ref", "symbol", "flag", "amount").Where(x => x.Count > 0)
        from scope in Gen.Elements(Enum.GetValues<UniquenessScope>())
        select (InvariantRule)new UniquenessRule("r", InvariantSeverity.Hard, "alpha", keys, scope);

    private static Gen<InvariantRule> Consistency => from types in Gen.SubListOf(Tests.Fact.Types).Where(x => x.Count > 0)
        from name in Gen.Elements("symbol", "ref", "flag", "amount")
        select (InvariantRule)new SubjectConsistencyRule("r", InvariantSeverity.Hard, types, name);

    private static Gen<InvariantRule> Tenant => Gen.SubListOf(Tests.Fact.Types).Select(types =>
        (InvariantRule)new TenantBoundaryRule("r", InvariantSeverity.Hard, types.Select(x => new TenantResourceField(x, "owner"))));

    private static Gen<InvariantRule> Actor => from roles in Maybe(SomeSymbols)
        from flag in Bool
        select (InvariantRule)new ActorConstraintRule("r", InvariantSeverity.Hard, "alpha", roles is null ? null : "symbol", roles, flag ? "flag" : null);

    private static Gen<InvariantRule> Precedence => from match in Bool
        from condition in Bool
        from distinct in Bool
        from single in Bool
        from coverage in Bool
        from revoke in Bool
        from expiry in Gen.Frequency((2, Gen.Constant(0)), (1, Gen.Choose(1, 6)))
        select (InvariantRule)new PrecedenceRule("r", InvariantSeverity.Hard, "beta", "alpha", new()
        {
            MatchFields = match ? ["ref"] : null, ConditionField = condition ? "symbol" : null, ConditionValue = condition ? "north" : null,
            DistinctActors = distinct, SingleUse = single, CoverageField = coverage ? "amount" : null,
            RevocationType = revoke ? "gamma" : null, MaxElapsedSeconds = expiry == 0 ? null : expiry
        });

    internal static Gen<InvariantRule> Rule => Gen.Frequency((1, FieldBound), (2, AggregateBound), (1, Membership), (1, Transitions),
        (1, Uniqueness), (1, Consistency), (1, Tenant), (1, Actor), (4, Precedence));

    internal static IEnumerable<Fact[]> ShrinkFacts(Fact[] facts)
    {
        for (var i = 0; i < facts.Length; i++) yield return facts.Where((_, n) => n != i).ToArray();
        for (var i = 0; i < facts.Length; i++)
            foreach (var smaller in Shrink(facts[i])) yield return facts.Select((x, n) => n == i ? smaller : x).ToArray();
    }

    // Every candidate is strictly simpler than its source, so shrinking always ends.
    private static IEnumerable<Fact> Shrink(Fact f)
    {
        if (f.Hide != Hide.None) yield return f with { Hide = Hide.None };
        foreach (var amount in new[] { 0, f.Amount / 2, f.Amount - 1 }.Where(x => x >= 0 && x < f.Amount).Distinct()) yield return f with { Amount = amount };
        if (f.Other != 0) yield return f with { Other = f.Other / 2 };
        if (f.Subject != 0) yield return f with { Subject = 0 };
        if (f.Actor != 0) yield return f with { Actor = 0 };
        if (f.Ref != 0) yield return f with { Ref = 0 };
        if (f.Symbol != 0) yield return f with { Symbol = 0 };
        if (f.From != 0) yield return f with { From = 0 };
        if (f.Elapsed != 0) yield return f with { Elapsed = 0 };
        if (!f.Flag) yield return f with { Flag = true };
        if (!f.Owned) yield return f with { Owned = true };
    }

    internal static Arbitrary<RuleCase> Cases(bool hide, int max = 8, Gen<InvariantRule>? rules = null) => Arb.From(
        from rule in rules ?? Rule
        from length in Gen.Choose(0, max)
        from facts in Fact.ListOf(length)
        from hidden in (hide ? Hidden : Gen.Constant(Hide.None)).ListOf(length)
        select new RuleCase(rule, facts.Select((x, i) => x with { Hide = hidden[i] }).ToArray()),
        c => ShrinkFacts(c.Facts).Select(x => c with { Facts = x }));
}
