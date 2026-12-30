using ChronicleGate.DeveloperSdk;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class TraceEnvelopeTests
{
    [Fact]
    public void PropagationPreservesTraceCorrelationAndObservedParentsOnly()
    {
        var root = TraceEnvelope.Start(recorded: true);
        var cause = Guid.NewGuid();
        var local = root.Child(cause);
        Assert.Equal(root.SpanId, local.ParentSpanId);
        var h = local.Headers();
        Assert.Equal(3, h.Count);
        Assert.True(TraceEnvelope.TryContinue(h["traceparent"], h["cg-correlation-id"], h["cg-causation-id"], out var remote));
        Assert.NotNull(remote);
        Assert.Equal(root.TraceId, remote.TraceId);
        Assert.Equal(root.CorrelationId, remote.CorrelationId);
        Assert.Equal(local.SpanId, remote.ParentSpanId);
        Assert.NotEqual(local.SpanId, remote.SpanId);
        Assert.Equal(cause, remote.CausationId);
        Assert.True(remote.Recorded);
        Assert.Throws<ArgumentException>(() => root.Child(Guid.Empty));
        Assert.Equal(2, root.Headers().Count);
    }

    [Fact]
    public void TrustedCorrelationCanStartFreshTraceWithoutInventingCause()
    {
        var correlation = Guid.NewGuid();
        var first = TraceEnvelope.Start(correlation, recorded: true);
        var second = TraceEnvelope.Start(correlation);
        Assert.Equal(correlation, first.CorrelationId);
        Assert.Equal(correlation, second.CorrelationId);
        Assert.NotEqual(first.TraceId, second.TraceId);
        Assert.Null(first.ParentSpanId);
        Assert.Null(first.CausationId);
        Assert.True(first.Recorded);
        Assert.False(second.Recorded);
        Assert.Throws<ArgumentException>(() => TraceEnvelope.Start(Guid.Empty));
    }

    [Theory]
    [InlineData("00-00000000000000000000000000000000-1111111111111111-00")]
    [InlineData("00-11111111111111111111111111111111-0000000000000000-00")]
    [InlineData("00-11111111111111111111111111111111-1111111111111111-ff")]
    [InlineData("00-11111111111111111111111111111111-ABCDEF1111111111-01")]
    [InlineData("01-11111111111111111111111111111111-1111111111111111-01")]
    [InlineData("secret,secret")]
    [InlineData("")]
    [InlineData(null)]
    public void RejectsInvalidTraceParent(string? value)
    {
        Assert.False(TraceEnvelope.TryContinue(value, Guid.NewGuid().ToString("D"), null, out var child));
        Assert.Null(child);
    }

    [Fact]
    public void CorrelationAndCausationMustBeBoundedReferenceIdentifiers()
    {
        var h = TraceEnvelope.Start().Headers();
        Assert.False(TraceEnvelope.TryContinue(h["traceparent"], Guid.Empty.ToString("D"), null, out _));
        Assert.False(TraceEnvelope.TryContinue(h["traceparent"], h["cg-correlation-id"], "secret", out _));
        Assert.False(TraceEnvelope.TryContinue(h["traceparent"], h["cg-correlation-id"] + ",duplicate", null, out _));
        Assert.True(TraceEnvelope.TryContinue(h["traceparent"], h["cg-correlation-id"], null, out var child));
        Assert.Null(child!.CausationId);
        Assert.False(child.Recorded);
    }
}
