using System.Security.Cryptography;
using System.Text;
using ChronicleGate.Lineage;
using ChronicleGate.Policy;
using Npgsql;

namespace ChronicleGate.Gateway;

// Direct instrumentation of the fixed synthetic fixture, never arbitrary client input.
// Only opaque metadata is recorded; the caller commits it with the access journal.
internal static class GatewayProjectionLineage
{
    internal static async Task<Guid> RecordAsync(NpgsqlTransaction tx, Guid workspace, Guid resource,
        Guid auditEvent, PolicyDecision decision, CancellationToken ct)
    {
        if (!decision.Allowed || decision.Fields.Count == 0)
            throw new InvalidOperationException("An allowed projection is required.");
        var graph = new LineageGraph(workspace);
        var root = Id("output", auditEvent);
        await graph.RegisterAsync(tx, new(root, LineageNodeKind.DerivedOutput), ct);
        foreach (var field in decision.Fields.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (field.Key is not ("name" or "email" or "internal-note"))
                throw new InvalidOperationException("Unknown synthetic projection field.");
            // In this fixture none of the original values equals the mask sentinel.
            var source = Id("field:" + field.Key, resource);
            var transform = Id((field.Value == PolicyEvaluator.Mask ? "mask:" : "project:") + field.Key, auditEvent);
            await graph.RegisterAsync(tx, new(source, LineageNodeKind.Field), ct);
            await graph.RegisterAsync(tx, new(transform, LineageNodeKind.Transformation), ct);
            await graph.AppendAsync(tx, new(Id("reads:" + field.Key, auditEvent), source, transform,
                LineageRelation.Reads, LineageConfidence.Observed, auditEvent), ct);
            await graph.AppendAsync(tx, new(Id("derives:" + field.Key, auditEvent), transform, root,
                LineageRelation.Derives, LineageConfidence.Observed, auditEvent), ct);
        }
        return root;

        Guid Id(string label, Guid seed) => new(SHA256.HashData(
            Encoding.UTF8.GetBytes($"cg-customer-lineage-v1:{workspace:D}:{seed:D}:{label}")).AsSpan(0, 16));
    }
}
