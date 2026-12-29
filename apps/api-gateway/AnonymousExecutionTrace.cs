using System.Diagnostics;
using ChronicleGate.DeveloperSdk;

namespace ChronicleGate.Gateway;

// Capture only trusted server-local call boundaries. Never use Activity.Current,
// incoming trace headers, baggage, decision payloads or request data here.
internal sealed record ObservedScenarioSpan(string Name,string SpanId,string? ParentSpanId,
    Guid EventId,Guid? CausationId,long ElapsedMicroseconds);

internal sealed record ObservedScenarioTrace(string Evidence,string TraceId,Guid CorrelationId,
    IReadOnlyList<ObservedScenarioSpan> Spans);

internal static class AnonymousExecutionTrace
{
    // Scope begins after admission/authorization. Root covers dispatch and fixture
    // evaluation only; no claim of DB commit, network, or full-request latency.
    public static (object Outcome,ObservedScenarioTrace Trace) Observe(string fixtureName,Func<object> execute)
    {
        if (fixtureName is not ("policy-fixture" or "order-fixture"))
            throw new ArgumentException("Unregistered trace boundary.",nameof(fixtureName));
        ArgumentNullException.ThrowIfNull(execute);
        var rootStart=Stopwatch.GetTimestamp();
        var root=TraceEnvelope.Start(recorded:true);
        var rootEvent=Guid.NewGuid(); // Actual observed entry into the registered runner.
        var child= root.Child(rootEvent);
        var childEvent=Guid.NewGuid(); // Actual entry into the registered fixture.
        var childStart=Stopwatch.GetTimestamp();
        var outcome=execute();
        var childElapsed=Stopwatch.GetElapsedTime(childStart).Ticks/10;
        var rootElapsed=Stopwatch.GetElapsedTime(rootStart).Ticks/10;
        return (outcome,new("observed-in-process",root.TraceId.ToHexString(),root.CorrelationId,
            [
                new("registered-scenario",root.SpanId.ToHexString(),null,rootEvent,null,rootElapsed),
                new(fixtureName,child.SpanId.ToHexString(),child.ParentSpanId!.Value.ToHexString(),
                    childEvent,child.CausationId,childElapsed)
            ]));
    }
}
