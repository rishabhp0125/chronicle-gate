using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ChronicleGate.Invariants;

internal static class InvariantNames
{
    public const int MaxLength = 64;

    // Same closed grammar as policy names, so policy/resource/field names map across unchanged.
    public static bool Valid(string? value) => value is { Length: > 0 and <= MaxLength } &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or ':' or '-' or '_');

    public static bool ValidCurrency(string? value) => value is { Length: 3 } && value.All(c => c is >= 'A' and <= 'Z');
}

/// <summary>Closed set of typed evidence values. There is deliberately no free-text value:
/// raw payloads, personal data and credentials have no representation here.</summary>
public abstract record EvidenceValue
{
    private EvidenceValue() { }

    public sealed record Integer(long Value) : EvidenceValue;

    /// <summary>Exact minor units (for example cents). Floating point is never used.</summary>
    public sealed record Money : EvidenceValue
    {
        public Money(long minorUnits, string currency)
        {
            if (!InvariantNames.ValidCurrency(currency)) throw new ArgumentException("Three-letter uppercase currency required.");
            MinorUnits = minorUnits;
            Currency = currency;
        }
        public long MinorUnits { get; }
        public string Currency { get; }
    }

    public sealed record Symbol : EvidenceValue
    {
        public Symbol(string name)
        {
            if (!InvariantNames.Valid(name)) throw new ArgumentException("Invalid bounded symbol.");
            Name = name;
        }
        public string Name { get; }
    }

    public sealed record Flag(bool Value) : EvidenceValue;

    public sealed record Reference : EvidenceValue
    {
        public Reference(Guid id)
        {
            if (id == Guid.Empty) throw new ArgumentException("Nonempty reference required.");
            Id = id;
        }
        public Guid Id { get; }
    }

    /// <summary>The field was recorded but its value was withheld or not captured. Never treated as a match.</summary>
    public sealed record Unknown : EvidenceValue;
}

/// <summary>One immutable typed observation. Sequence is the recorded ordinal, not a timestamp.</summary>
public sealed class EvidenceEvent
{
    public const int MaxFields = 32;

    public EvidenceEvent(Guid eventId, Guid workspaceId, long sequence, string type, Guid subjectId, Guid? actorId,
        DateTimeOffset? occurredAt, IReadOnlyDictionary<string, EvidenceValue> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (eventId == Guid.Empty || workspaceId == Guid.Empty || subjectId == Guid.Empty || actorId == Guid.Empty ||
            sequence < 0 || occurredAt == default(DateTimeOffset) || !InvariantNames.Valid(type) || fields.Count > MaxFields)
            throw new ArgumentException("Invalid evidence event.");
        var copy = new Dictionary<string, EvidenceValue>(StringComparer.Ordinal);
        foreach (var pair in fields)
            if (!InvariantNames.Valid(pair.Key) || pair.Value is null || !copy.TryAdd(pair.Key, pair.Value))
                throw new ArgumentException("Invalid evidence field.");
        EventId = eventId;
        WorkspaceId = workspaceId;
        Sequence = sequence;
        Type = type;
        SubjectId = subjectId;
        ActorId = actorId;
        OccurredAt = occurredAt?.ToUniversalTime();
        Fields = copy.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public Guid EventId { get; }
    public Guid WorkspaceId { get; }
    public long Sequence { get; }
    public string Type { get; }
    public Guid SubjectId { get; }
    public Guid? ActorId { get; }
    public DateTimeOffset? OccurredAt { get; }
    public FrozenDictionary<string, EvidenceValue> Fields { get; }
}

/// <summary>Complete means the producer asserts every relevant event for these subjects is present.
/// Partial evidence can prove some violations but can never prove a pass.</summary>
public enum EvidenceCompleteness { Partial, Complete }

/// <summary>Unverified means sequence values are only an arrival or timestamp order and prove nothing about order.</summary>
public enum EvidenceOrdering { Unverified, RecordedSequence }

public enum EvidenceProvenance { Observed, Simulated }

/// <summary>Immutable bounded evidence for one workspace. Events are held in sequence order whatever
/// order the caller supplies. The trusted producer that ran a registered scenario states which scenario and
/// candidate generated it; a later consumer cannot relabel it.</summary>
public sealed class EvidenceTrace
{
    public const int MaxEvents = 1024;
    private string? digest;

    public EvidenceTrace(Guid workspaceId, IEnumerable<EvidenceEvent> events, EvidenceCompleteness completeness,
        EvidenceOrdering ordering, EvidenceProvenance provenance, Guid? candidateId = null,
        string? scenarioId = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (workspaceId == Guid.Empty || candidateId == Guid.Empty ||
            scenarioId is not null && !InvariantNames.Valid(scenarioId) || !Enum.IsDefined(completeness) ||
            !Enum.IsDefined(ordering) || !Enum.IsDefined(provenance))
            throw new ArgumentException("Invalid evidence trace.");
        var items = events.Take(MaxEvents + 1).ToArray();
        if (items.Length > MaxEvents || items.Any(x => x is null) ||
            items.Select(x => x.EventId).Distinct().Count() != items.Length ||
            items.Select(x => x.Sequence).Distinct().Count() != items.Length)
            throw new ArgumentException("Evidence is bounded; event IDs and sequence values must be unique.");
        Array.Sort(items, (a, b) => a.Sequence.CompareTo(b.Sequence));
        WorkspaceId = workspaceId;
        Events = Array.AsReadOnly(items);
        Completeness = completeness;
        Ordering = ordering;
        Provenance = provenance;
        CandidateId = candidateId;
        ScenarioId = scenarioId;
    }

    public Guid WorkspaceId { get; }
    public IReadOnlyList<EvidenceEvent> Events { get; }
    public EvidenceCompleteness Completeness { get; }
    public EvidenceOrdering Ordering { get; }
    public EvidenceProvenance Provenance { get; }
    public Guid? CandidateId { get; }
    public string? ScenarioId { get; }

    /// <summary>SHA-256 of the canonical form. Identifies content; it is not a signature or proof of origin.</summary>
    public string Digest => digest ??= Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ToCanonicalJson())));

    internal EvidenceTrace With(IEnumerable<EvidenceEvent> events) =>
        new(WorkspaceId, events, Completeness, Ordering, Provenance, CandidateId, ScenarioId);

    public string ToCanonicalJson()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", 1);
            w.WriteString("workspaceId", WorkspaceId);
            w.WriteString("completeness", Completeness.ToString());
            w.WriteString("ordering", Ordering.ToString());
            w.WriteString("provenance", Provenance.ToString());
            if (CandidateId is Guid candidate) w.WriteString("candidateId", candidate);
            if (ScenarioId is not null) w.WriteString("scenarioId", ScenarioId);
            WriteEvents(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // Independent of the scenario label, so the same events submitted under two labels are recognizable.
    internal string EventsDigest()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            WriteEvents(w);
            w.WriteEndObject();
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    private void WriteEvents(Utf8JsonWriter w)
    {
        w.WriteStartArray("events");
        foreach (var e in Events)
        {
            w.WriteStartObject();
            w.WriteString("eventId", e.EventId);
            w.WriteString("workspaceId", e.WorkspaceId);
            w.WriteNumber("sequence", e.Sequence);
            w.WriteString("type", e.Type);
            w.WriteString("subjectId", e.SubjectId);
            if (e.ActorId is Guid actor) w.WriteString("actorId", actor);
            if (e.OccurredAt is DateTimeOffset at) w.WriteString("occurredAt", at);
            WriteFields(w, "fields", e.Fields);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    internal static void WriteFields(Utf8JsonWriter w, string property, IReadOnlyDictionary<string, EvidenceValue> fields)
    {
        w.WriteStartObject(property);
        foreach (var name in fields.Keys.Order(StringComparer.Ordinal))
        {
            w.WriteStartObject(name);
            switch (fields[name])
            {
                case EvidenceValue.Integer v: w.WriteNumber("integer", v.Value); break;
                case EvidenceValue.Money v:
                    w.WriteNumber("minorUnits", v.MinorUnits);
                    w.WriteString("currency", v.Currency);
                    break;
                case EvidenceValue.Symbol v: w.WriteString("symbol", v.Name); break;
                case EvidenceValue.Flag v: w.WriteBoolean("flag", v.Value); break;
                case EvidenceValue.Reference v: w.WriteString("reference", v.Id); break;
                default: w.WriteBoolean("unknown", true); break;
            }
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }
}
