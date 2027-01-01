using ChronicleGate.Invariants;
using Xunit;
using static ChronicleGate.Tests.TraceBuilder;

namespace ChronicleGate.Tests;

public sealed class RuleDocumentTests
{
    private static readonly Guid SetId = Guid.Parse("99999999-0000-0000-0000-000000000009");
    private static RuleDocumentResult Parse(string rules) =>
        RuleDocument.Parse(Workspace, SetId, $$"""{"schemaVersion":1,"rules":[{{rules}}]}""");

    private const string Valid = """{"id":"cap","kind":"field-bound","severity":"hard","eventType":"captured","field":"amount","comparison":"at-most","bound":{"minorUnits":500,"currency":"USD"}}""";

    internal static InvariantRule[] EveryKind() =>
    [
        new FieldBoundRule("a", InvariantSeverity.Advisory, "captured", "amount", NumericComparison.GreaterThan, NumericOperand.Of(5, "USD")),
        new AggregateBoundRule("b", InvariantSeverity.Hard, "refunded", null, NumericOperand.Of(3), null, "refund", AggregateScope.Final),
        Check.RefundCap(),
        new MembershipRule("d", InvariantSeverity.Hard, "disclosed", "field", MembershipMode.NoneOf, ["x", "b"]),
        new StateTransitionRule("e", InvariantSeverity.Hard, "moved", "to", "from", "created", [new("created", "done")]),
        new UniquenessRule("f", InvariantSeverity.Hard, "refunded", ["refund"], UniquenessScope.Subject),
        new SubjectConsistencyRule("g", InvariantSeverity.Hard, ["captured", "refunded"], "currency"),
        new TenantBoundaryRule("h", InvariantSeverity.Hard, [new("read", "owner")]),
        new TenantBoundaryRule("i", InvariantSeverity.Hard),
        new ActorConstraintRule("j", InvariantSeverity.Hard, "decided", "role", ["manager"], "allowed"),
        Check.Approval(new() { MatchFields = ["refund"], ConditionField = "decision", ConditionValue = "approved",
            DistinctActors = true, SingleUse = true, CoverageField = "amount", RevocationType = "revoked", MaxElapsedSeconds = 60 })
    ];

    [Fact]
    public void EveryRuleKindRoundTripsWithAnOrderIndependentDigest()
    {
        var original = Check.Set(EveryKind());
        var parsed = RuleDocument.Parse(Workspace, SetId, RuleDocument.Write(original));
        Assert.Empty(parsed.Errors);
        Assert.Equal(RuleDocument.Write(original), RuleDocument.Write(parsed.RuleSet!));
        Assert.Equal(original.Digest, parsed.RuleSet!.Digest);
        Assert.Equal(original.Digest, Check.Set(EveryKind().Reverse().ToArray()).Digest);
        Assert.NotEqual(original.Digest, Check.Set(EveryKind().Skip(1).ToArray()).Digest);
    }

    [Theory]
    [InlineData("""{"id":"cap","severity":"hard"}""", RuleDefinitionError.MissingProperty, "kind")]
    [InlineData("""{"id":"Bad Id","kind":"tenant-boundary","severity":"hard"}""", RuleDefinitionError.InvalidName, "id")]
    [InlineData("""{"id":"cap","kind":"tenant-boundary","severity":"critical"}""", RuleDefinitionError.InvalidValue, "severity")]
    [InlineData("""{"id":"cap","kind":"tenant-boundary","severity":"hard","resorceFields":[]}""", RuleDefinitionError.UnknownProperty, null)]
    [InlineData("""{"id":"cap","kind":"uniqueness","severity":"hard","eventType":"x","keyFields":[],"scope":"subject"}""", RuleDefinitionError.EmptySet, "keyFields")]
    [InlineData("""{"id":"cap","kind":"uniqueness","severity":"hard","eventType":"x","keyFields":["a","a"],"scope":"subject"}""", RuleDefinitionError.DuplicateName, "keyFields")]
    [InlineData("""{"id":"cap","kind":"uniqueness","severity":"hard","eventType":"x","keyFields":["\ud800"],"scope":"subject"}""", RuleDefinitionError.InvalidValue, "keyFields")]
    [InlineData("""{"id":"cap","kind":"precedence","severity":"hard","antecedentType":"x","consequentType":"x"}""", RuleDefinitionError.ContradictoryDefinition, "antecedentType")]
    [InlineData("""{"id":"cap","kind":"precedence","severity":"hard","antecedentType":"x","consequentType":"y","conditionField":"z"}""", RuleDefinitionError.ContradictoryDefinition, "conditionField")]
    [InlineData("""{"id":"cap","kind":"precedence","severity":"hard","antecedentType":"x","consequentType":"y","maxElapsedSeconds":0}""", RuleDefinitionError.InvalidValue, "maxElapsedSeconds")]
    [InlineData("""{"id":"cap","kind":"field-bound","severity":"hard","eventType":"x","field":"a","comparison":"at-most","bound":{"integer":1.5}}""", RuleDefinitionError.InvalidValue, "integer")]
    [InlineData("""{"id":"cap","kind":"field-bound","severity":"hard","eventType":"x","field":"a","comparison":"at-most","bound":{"integer":1,"currency":"USD"}}""", RuleDefinitionError.UnknownProperty, null)]
    [InlineData("""{"id":"cap","kind":"aggregate-bound","severity":"hard","eventType":"x","limit":{"field":"a"},"scope":"final"}""", RuleDefinitionError.ContradictoryDefinition, "limit")]
    [InlineData("""{"id":"cap","kind":"aggregate-bound","severity":"hard","eventType":"x","limit":{"integer":-1},"scope":"final"}""", RuleDefinitionError.ContradictoryDefinition, "limit")]
    [InlineData("""{"id":"cap","kind":"state-transition","severity":"hard","eventType":"x","stateField":"s","initialState":"a","transitions":[{"from":"b","to":"c"}]}""", RuleDefinitionError.ContradictoryDefinition, "transitions")]
    [InlineData("\"text\"", RuleDefinitionError.InvalidValue, "rule")]
    public void MalformedRulesRejectTheWholeDocument(string rule, RuleDefinitionError error, string? property)
    {
        var result = Parse(Valid.Replace("\"cap\"", "\"good\"") + "," + rule);
        Assert.Null(result.RuleSet); // The valid rule is not silently kept on its own.
        Assert.Equal(new RuleDocumentError(1, error, property), Assert.Single(result.Errors));
    }

    [Fact]
    public void MalformedDocumentsAreRejectedWithoutEchoingInput()
    {
        foreach (var json in new[] { "", "{", "[]", "null", """{"schemaVersion":1}""", """{"schemaVersion":1,"rules":[]}""",
            """{"schemaVersion":1,"schemaVersion":1,"rules":[]}""", """{"schemaVersion":1,"rules":[],"secret-value":1}""",
            new string(' ', RuleDocument.MaxCharacters + 1) })
        {
            var result = RuleDocument.Parse(Workspace, SetId, json);
            Assert.Null(result.RuleSet);
            Assert.NotEmpty(result.Errors);
            Assert.DoesNotContain("secret-value", result.Errors[0].ToString());
        }
        Assert.Equal(RuleDefinitionError.UnsupportedSchemaVersion,
            Assert.Single(RuleDocument.Parse(Workspace, SetId, """{"schemaVersion":2,"rules":[]}""").Errors).Error);
        Assert.Equal(RuleDefinitionError.DuplicateRuleId, Assert.Single(Parse(Valid + "," + Valid).Errors).Error);
        var tooMany = string.Join(',', Enumerable.Range(0, InvariantRuleSet.MaxRules + 1).Select(i => Valid.Replace("\"cap\"", $"\"cap-{i}\"")));
        Assert.Equal(RuleDefinitionError.TooManyItems, Assert.Single(Parse(tooMany).Errors).Error);
    }

    [Fact]
    public void UnimplementedKindStaysVisibleAndUnsupported()
    {
        var result = Parse("""{"id":"eventually","kind":"bounded-liveness","severity":"hard","within":5}""" + "," + Valid);
        Assert.Empty(result.Errors);
        var report = InvariantVerifier.Verify(Workspace, result.RuleSet!, new TraceBuilder().Capture(500).Build());
        Assert.Equal(InvariantOutcome.Unsupported, report.Results.Single(x => x.RuleId == "eventually").Outcome);
        Assert.Equal(InvariantOutcome.Pass, report.Results.Single(x => x.RuleId == "cap").Outcome);
        Assert.Equal(InvariantOutcome.Unsupported, report.Outcome);
        var changed = Parse("""{"id":"eventually","kind":"bounded-liveness","severity":"hard","within":6}""" + "," + Valid);
        Assert.NotEqual(result.RuleSet!.Digest, changed.RuleSet!.Digest);
        Assert.Equal(result.RuleSet.Digest, RuleDocument.Parse(Workspace, SetId, RuleDocument.Write(result.RuleSet)).RuleSet!.Digest);
    }
}
