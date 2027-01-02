using System.Text.Json;
using System.Text.Json.Nodes;
using ChronicleGate.Invariants;
using FsCheck;
using FsCheck.Fluent;
using Xunit;

namespace ChronicleGate.Tests;

// FsCheck properties of every implemented rule kind against Oracle, which shares no code with the engine.
public sealed class EnginePropertyTests
{
    private static InvariantResult Verify(InvariantRule rule, EvidenceTrace trace, VerificationLimits? limits = null) => Check.One(rule, trace, limits);

    // Everything a consumer could serialize, including the typed values the default serializer omits.
    private static string Disclosed(VerificationReport report) =>
        JsonSerializer.Serialize(report) + string.Concat(report.Results.Select(x => x.Counterexample?.Trace.ToCanonicalJson()));

    [Fact]
    public void FullyKnownEvidenceMatchesTheOracleForEveryRuleKind()
    {
        var seen = new Dictionary<(InvariantKind, InvariantOutcome), int>();
        Property.Check(2301, 6000, Generate.Cases(hide: false), c =>
        {
            var events = c.Known();
            var result = Verify(c.Rule, RuleCase.Trace(events));
            Assert.Equal(Oracle.Violated(c.Rule, TraceBuilder.Workspace, events) ? InvariantOutcome.Fail : InvariantOutcome.Pass, result.Outcome);
            Assert.Equal(Oracle.Applies(c.Rule, events), result.ApplicableEvents > 0);
            seen[(c.Rule.Kind, result.Outcome)] = seen.GetValueOrDefault((c.Rule.Kind, result.Outcome)) + 1;
        });
        foreach (var kind in Enum.GetValues<InvariantKind>().Where(x => x != InvariantKind.Unsupported))
            foreach (var outcome in new[] { InvariantOutcome.Pass, InvariantOutcome.Fail })
                Assert.True(seen.GetValueOrDefault((kind, outcome)) >= 25, $"{kind}/{outcome}: {seen.GetValueOrDefault((kind, outcome))} cases");
    }

    [Fact]
    public void CounterexamplesAreRealMinimalAndSanitized()
    {
        var examples = 0;
        Property.Check(2302, 4000, Generate.Cases(hide: false, max: 10), c =>
        {
            var events = c.Known();
            var result = Verify(c.Rule, RuleCase.Trace(events));
            if (result.Outcome != InvariantOutcome.Fail) { Assert.Null(result.Counterexample); return; }
            var example = Assert.IsType<Counterexample>(result.Counterexample);
            examples++;
            Assert.True(example.IsMinimal);
            Assert.True(example.Trace.Events.Count <= events.Length);
            Assert.True(Oracle.Violated(c.Rule, example.Trace.WorkspaceId, example.Trace.Events)); // Judged without the engine.
            Assert.Equal(example.Digest, Verify(c.Rule, RuleCase.Trace(events)).Counterexample!.Digest);
            var text = example.Trace.ToCanonicalJson();
            foreach (var e in events)
                foreach (var id in new[] { e.EventId, e.WorkspaceId, e.SubjectId, e.ActorId!.Value, TraceBuilder.Foreign, TraceBuilder.Ref(1), TraceBuilder.Ref(2) })
                    Assert.DoesNotContain(id.ToString(), text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("private-marker", text, StringComparison.Ordinal); // No rule declares this symbol.
            if (c.Rule is not AggregateBoundRule r) return;
            foreach (var extra in example.Trace.Events.Where(x => x.Type == r.EventType && x.EventId != example.TriggerEventId))
                Assert.False(Oracle.Violated(r, example.Trace.WorkspaceId, example.Trace.Events.Where(x => x.EventId != extra.EventId).ToArray()));
        });
        Assert.True(examples > 1000, $"Only {examples} counterexamples.");
    }

    [Fact]
    public void MissingHiddenOrUnorderedEvidenceNeverProducesAWrongVerdict()
    {
        var outcomes = new int[4];
        var reorderings = from c in Generate.Cases(hide: true).Generator
            from ordered in Gen.Elements(true, true, false)
            from keys in Gen.Choose(0, 1000).ListOf(c.Facts.Length)
            select (Case: c, Ordered: ordered, Keys: keys);
        Property.Check(2303, 8000, Arb.From(reorderings, x => Generate.ShrinkFacts(x.Case.Facts).Select(f => (x.Case with { Facts = f }, x.Ordered, x.Keys))), x =>
        {
            var truth = Oracle.Violated(x.Case.Rule, TraceBuilder.Workspace, x.Case.Known());
            var events = x.Case.Degraded();
            // Arrival order differs from true order, and the producer says order is unverified.
            if (!x.Ordered)
                events = events.Select((e, i) => (e, Key: x.Keys[i])).OrderBy(p => p.Key).Select((p, i) => new EvidenceEvent(p.e.EventId,
                    p.e.WorkspaceId, i + 1, p.e.Type, p.e.SubjectId, p.e.ActorId, p.e.OccurredAt, p.e.Fields)).ToArray();
            var complete = events.Length == x.Case.Facts.Length;
            var outcome = Verify(x.Case.Rule, RuleCase.Trace(events, complete ? EvidenceCompleteness.Complete : EvidenceCompleteness.Partial,
                x.Ordered ? EvidenceOrdering.RecordedSequence : EvidenceOrdering.Unverified)).Outcome;
            outcomes[(int)outcome]++;
            if (outcome == InvariantOutcome.Fail) Assert.True(truth, "Reported a violation that the full history does not contain.");
            if (outcome == InvariantOutcome.Pass)
            {
                Assert.False(truth, "Passed a history that contains a violation.");
                Assert.True(complete);
            }
        });
        Assert.All(outcomes.Take(3), x => Assert.True(x > 500, string.Join(",", outcomes)));
    }

    [Fact]
    public void AnyLimitGivesARepeatableAnswerThatIsNeverWrong()
    {
        var limited = 0;
        var arbitrary = from c in Generate.Cases(hide: false).Generator
            from work in Gen.Choose(1, 60)
            from events in Gen.Choose(1, 9)
            from details in Gen.Choose(1, 3)
            from explain in Gen.Choose(1, 60)
            select (Case: c, Limits: new VerificationLimits { MaxWorkPerRule = work, MaxEvents = events, MaxDetailsPerRule = details, MaxCounterexampleWork = explain });
        Property.Check(2304, 5000, Arb.From(arbitrary, x => Generate.ShrinkFacts(x.Case.Facts).Select(f => (x.Case with { Facts = f }, x.Limits))), x =>
        {
            var (c, limits) = x;
            var events = c.Known();
            var truth = Oracle.Violated(c.Rule, TraceBuilder.Workspace, events);
            var report = InvariantVerifier.Verify(TraceBuilder.Workspace, Check.Set(c.Rule), RuleCase.Trace(events), limits);
            var result = report.Results.Single();
            Assert.Equal(Disclosed(report), Disclosed(InvariantVerifier.Verify(TraceBuilder.Workspace, Check.Set(c.Rule), RuleCase.Trace(events), limits)));
            if (result.Outcome == InvariantOutcome.Inconclusive)
            {
                limited++;
                Assert.Contains(result.Uncertainties, u => u.Reason is UncertaintyReason.WorkLimit or UncertaintyReason.EventLimit);
            }
            else Assert.Equal(truth ? InvariantOutcome.Fail : InvariantOutcome.Pass, result.Outcome);
            Assert.True(result.Violations.Count <= limits.MaxDetailsPerRule);
            if (result.Counterexample is { } example) Assert.True(Oracle.Violated(c.Rule, example.Trace.WorkspaceId, example.Trace.Events));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() => InvariantVerifier.Verify(TraceBuilder.Workspace, Check.Set(c.Rule), RuleCase.Trace(events), limits, cancelled.Token));
        });
        Assert.True(limited > 1000, $"Only {limited} limited cases.");
    }

    [Fact]
    public void ForeignEventsNeverPassAndAreNeverDisclosed()
    {
        var arbitrary = from c in Generate.Cases(hide: false).Generator
            from at in Gen.Choose(0, c.Facts.Length)
            from type in Gen.Choose(0, 2)
            select (Case: c, At: at, Type: type);
        var foreignId = Guid.Parse("f0f0f0f0-1111-2222-3333-444444444444");
        Property.Check(2305, 4000, Arb.From(arbitrary), x =>
        {
            var local = x.Case.Known();
            var intruder = new EvidenceEvent(foreignId, TraceBuilder.Foreign, x.At * 2 + 1, Fact.Types[x.Type], foreignId, foreignId, TraceBuilder.Start.AddDays(-9),
                new Dictionary<string, EvidenceValue> { ["symbol"] = TraceBuilder.Sym("foreign-secret"), ["amount"] = TraceBuilder.Usd(987654321),
                    ["ref"] = new EvidenceValue.Reference(foreignId), ["owner"] = new EvidenceValue.Reference(foreignId) });
            var events = local.Select((e, i) => new EvidenceEvent(e.EventId, e.WorkspaceId, i * 2 + 2, e.Type, e.SubjectId, e.ActorId, e.OccurredAt, e.Fields)).Append(intruder);
            var report = InvariantVerifier.Verify(TraceBuilder.Workspace, Check.Set(x.Case.Rule), RuleCase.Trace(events));
            var outcome = report.Results.Single().Outcome;
            // A foreign event is itself a tenant violation. For other rules it neither excuses nor incriminates.
            if (x.Case.Rule is TenantBoundaryRule) Assert.Equal(InvariantOutcome.Fail, outcome);
            else Assert.Equal(Oracle.Violated(x.Case.Rule, TraceBuilder.Workspace, local) ? InvariantOutcome.Fail : InvariantOutcome.Inconclusive, outcome);
            var text = Disclosed(report);
            foreach (var secret in new[] { foreignId.ToString(), "foreign-secret", "987654321", TraceBuilder.Foreign.ToString() })
                Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void RuleDocumentsRoundTripAndRejectAnyUnknownProperty() => Property.Check(2306, 1500, Arb.From(Generate.Rule), rule =>
    {
        var set = Check.Set(rule);
        var json = RuleDocument.Write(set);
        Assert.Equal(set.Digest, RuleDocument.Parse(set.WorkspaceId, set.RuleSetId, json).RuleSet!.Digest);
        var changed = JsonNode.Parse(json)!;
        changed["rules"]![0]!["surprise"] = 1;
        Assert.Null(RuleDocument.Parse(set.WorkspaceId, set.RuleSetId, changed.ToJsonString()).RuleSet);
    });

    private enum Fault { None, OtherCandidate, OtherRules, Observed, Partial, Omitted, Unlabelled, WorkLimit }
    private sealed record Scenario(Fact[] Facts, Fault Fault);

    [Fact]
    public void TheHardGateAdmitsExactlyWhatTheOracleAllows()
    {
        var admitted = 0;
        var scenario = from facts in Generate.Fact.ListOf(3)
            from fault in Gen.Frequency((14, Gen.Constant(Fault.None)), (1, Gen.Elements(Enum.GetValues<Fault>())))
            select new Scenario(facts.Select(x => x with { Type = x.Type % 2 }).ToArray(), fault);
        var arbitrary = from rule in Generate.Rule
            from items in Gen.Choose(1, 3).SelectMany(n => scenario.ListOf(n))
            from unsupported in Gen.Frequency((9, Gen.Constant(false)), (1, Gen.Constant(true)))
            select (Rule: rule, Items: items, Unsupported: unsupported);
        Property.Check(2307, 4000, Arb.From(arbitrary), x =>
        {
            var candidate = TraceBuilder.Ref(50);
            // An unimplemented hard rule can only arrive as a document.
            var document = JsonNode.Parse(RuleDocument.Write(Check.Set(x.Rule)))!;
            if (x.Unsupported) document["rules"]!.AsArray().Add(JsonNode.Parse("""{"id":"later","severity":"hard","kind":"eventually"}"""));
            var rules = RuleDocument.Parse(TraceBuilder.Workspace, RuleCase.RuleSetId, document.ToJsonString()).RuleSet!;
            var reports = new List<VerificationReport>();
            bool allowed = !x.Unsupported, exercised = false;
            for (var i = 0; i < x.Items.Count; i++)
            {
                var (facts, fault) = x.Items[i];
                var known = new RuleCase(x.Rule, facts).Known();
                // Distinct scenarios have distinct event IDs, as real runs do.
                var events = known.Select(e => new EvidenceEvent(new Guid(e.EventId.GetHashCode(), (short)(i + 1), 3, new byte[8]), e.WorkspaceId,
                    e.Sequence, e.Type, e.SubjectId, e.ActorId, e.OccurredAt, e.Fields)).DistinctBy(e => e.EventId).ToArray();
                allowed &= fault == Fault.None && !Oracle.Violated(x.Rule, TraceBuilder.Workspace, known);
                exercised |= Oracle.Applies(x.Rule, known);
                if (fault == Fault.Omitted) continue;
                reports.Add(InvariantVerifier.Verify(TraceBuilder.Workspace, fault == Fault.OtherRules
                        ? Check.Set(new TenantBoundaryRule("other", InvariantSeverity.Hard)) : rules,
                    new EvidenceTrace(TraceBuilder.Workspace, events, fault == Fault.Partial ? EvidenceCompleteness.Partial : EvidenceCompleteness.Complete,
                        EvidenceOrdering.RecordedSequence, fault == Fault.Observed ? EvidenceProvenance.Observed : EvidenceProvenance.Simulated,
                        fault == Fault.OtherCandidate ? TraceBuilder.Ref(51) : candidate, fault == Fault.Unlabelled ? null : $"scenario-{i}"),
                    fault == Fault.WorkLimit ? new() { MaxWorkPerRule = 1 } : null));
            }
            var gate = HardConstraintGate.Evaluate(TraceBuilder.Workspace, candidate, rules,
                Enumerable.Range(0, x.Items.Count).Select(i => $"scenario-{i}").ToArray(), reports);
            Assert.Equal(allowed && exercised, gate.Admissible);
            if (gate.Admissible) admitted++;
        });
        Assert.True(admitted > 300, $"Only {admitted} admitted.");
    }

    // Evidence for the harness itself: a planted false claim must be found, shrunk to the smallest case and replayed.
    [Fact]
    public void APlantedFalsePropertyShrinksToTheSmallestCaseAndReplaysFromItsSeed()
    {
        var rule = Gen.Constant<InvariantRule>(new AggregateBoundRule("r", InvariantSeverity.Hard, "alpha", "amount",
            NumericOperand.OfField("amount"), "beta", null, AggregateScope.EveryPrefix));
        static void Claim(RuleCase c) => Assert.NotEqual(InvariantOutcome.Fail, Verify(c.Rule, RuleCase.Trace(c.Known())).Outcome);
        var cases = Generate.Cases(hide: true, rules: rule);

        var first = Property.Record(new Rnd(2308), null, 200, cases, Claim).Failure!;
        Assert.True(first.Shrinks > 0);
        // One uncovered refund of one minor unit, and nothing else in the history.
        Assert.Equal(new Fact(0, 0, 0, 1, 0, 0, 0, 0, true, true, 0), Assert.Single(first.Shrunk.Facts));
        Assert.True(Oracle.Violated(first.Shrunk.Rule, TraceBuilder.Workspace, first.Shrunk.Known()));
        Assert.All(Generate.ShrinkFacts(first.Shrunk.Facts), x => Claim(first.Shrunk with { Facts = x })); // Locally minimal.

        var again = Property.Record(new Rnd(2308), null, 200, cases, Claim).Failure!;
        Assert.Equal((first.Original.ToString(), first.Shrunk.ToString(), first.Shrinks), (again.Original.ToString(), again.Shrunk.ToString(), again.Shrinks));
        // The reported seed and size alone regenerate the failing case as the first case.
        var replayed = Property.Record(first.Replay, first.Size, 1, cases, Claim).Failure!;
        Assert.Equal(first.Original.ToString(), replayed.Original.ToString());
        Assert.Equal(first.Shrunk.ToString(), replayed.Shrunk.ToString());
    }
}
