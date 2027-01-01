using System.Security.Cryptography;
using System.Text.Json;

namespace ChronicleGate.Invariants;

/// <summary>Derives one candidate ID from a policy version and every workflow setting that affects behavior,
/// so evidence produced under different settings can never be credited to the same candidate. The producer
/// must supply all such settings; an omitted one cannot be detected here.</summary>
public static class CandidateIdentity
{
    public static Guid Derive(Guid policyVersionId, IReadOnlyDictionary<string, EvidenceValue> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (policyVersionId == Guid.Empty || settings.Count > EvidenceEvent.MaxFields ||
            settings.Any(x => !InvariantNames.Valid(x.Key) || x.Value is null or EvidenceValue.Unknown))
            throw new ArgumentException("A policy version and bounded, known settings are required.");
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("candidateSchema", 1);
            w.WriteString("policyVersionId", policyVersionId);
            EvidenceTrace.WriteFields(w, "settings", settings);
            w.WriteEndObject();
        }
        return new(SHA256.HashData(stream.ToArray()).AsSpan(0, 16));
    }
}
