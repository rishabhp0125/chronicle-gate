using System.Diagnostics;

namespace ChronicleGate.DeveloperSdk;

/// <summary>Reference-only propagation for registered, authenticated internal services.
/// These identifiers are not credentials or proof of causality. Never pass arbitrary baggage,
/// tracestate, payload or secrets through this contract.</summary>
public sealed class TraceEnvelope
{
    public const string TraceParentHeader = "traceparent";
    public const string CorrelationHeader = "cg-correlation-id";
    public const string CausationHeader = "cg-causation-id";
    public ActivityTraceId TraceId { get; }
    public ActivitySpanId SpanId { get; }
    public ActivitySpanId? ParentSpanId { get; }
    public Guid CorrelationId { get; }
    public Guid? CausationId { get; }
    public bool Recorded { get; }
    private TraceEnvelope(ActivityTraceId traceId, ActivitySpanId spanId, ActivitySpanId? parent,
        Guid correlationId, Guid? causationId, bool recorded)
    {
        TraceId = traceId; SpanId = spanId; ParentSpanId = parent;
        CorrelationId = correlationId; CausationId = causationId; Recorded = recorded;
    }

    public static TraceEnvelope Start(bool recorded = false) =>
        new(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), null, Guid.NewGuid(), null, recorded);

    /// <summary>Starts a new trace for an already assigned trusted correlation reference.
    /// Correlation is not authentication; caller must enforce workspace and identity separately.</summary>
    public static TraceEnvelope Start(Guid correlationId, bool recorded = false)
    {
        if (correlationId == Guid.Empty) throw new ArgumentException("Correlation reference required.", nameof(correlationId));
        return new(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), null, correlationId, null, recorded);
    }

    /// <summary>Extract one validated internal propagation envelope and start a new local span.
    /// Caller must authenticate the sending service and verify the workspace separately.
    /// Unsupported versions, duplicate headers (comma joined by HTTP), invalid IDs and flags fail closed.</summary>
    public static bool TryContinue(string? traceParent, string? correlation, string? causation,
        out TraceEnvelope? child)
    {
        child = null;
        if (traceParent is null || traceParent.Length != 55 || !traceParent.StartsWith("00-", StringComparison.Ordinal) ||
            traceParent[35] != '-' || traceParent[52] != '-' ||
            !Hex(traceParent.AsSpan(3, 32)) || !Hex(traceParent.AsSpan(36, 16)) ||
            traceParent[53] != '0' || traceParent[54] is not ('0' or '1') ||
            !ActivityContext.TryParse(traceParent, null, true, out var parent) ||
            parent.TraceId == default || parent.SpanId == default ||
            !Guid.TryParseExact(correlation, "D", out var correlationId) || correlationId == Guid.Empty)
            return false;
        Guid? cause = null;
        if (causation is not null)
        {
            if (!Guid.TryParseExact(causation, "D", out var parsed) || parsed == Guid.Empty) return false;
            cause = parsed;
        }
        child = new(parent.TraceId, ActivitySpanId.CreateRandom(), parent.SpanId, correlationId, cause,
            (parent.TraceFlags & ActivityTraceFlags.Recorded) != 0);
        return true;
    }

    /// <summary>Creates a child span linked to an explicitly observed preceding event.</summary>
    public TraceEnvelope Child(Guid precedingEventId)
    {
        if (precedingEventId == Guid.Empty) throw new ArgumentException("Event reference required.", nameof(precedingEventId));
        return new(TraceId, ActivitySpanId.CreateRandom(), SpanId, CorrelationId, precedingEventId, Recorded);
    }

    /// <summary>Only allowlisted propagation headers; no raw baggage or request data.</summary>
    public IReadOnlyDictionary<string, string> Headers()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [TraceParentHeader] = $"00-{TraceId.ToHexString()}-{SpanId.ToHexString()}-{(Recorded ? "01" : "00")}",
            [CorrelationHeader] = CorrelationId.ToString("D")
        };
        if (CausationId is Guid cause) headers[CausationHeader] = cause.ToString("D");
        return headers;
    }

    private static bool Hex(ReadOnlySpan<char> value)
    {
        bool nonzero = false;
        foreach (char c in value)
        {
            if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
            nonzero |= c != '0';
        }
        return nonzero;
    }
}
