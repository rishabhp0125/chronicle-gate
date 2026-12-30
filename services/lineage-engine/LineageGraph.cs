using Npgsql;
using NpgsqlTypes;

namespace ChronicleGate.Lineage;

public enum LineageNodeKind { Source=1, Dataset=2, LogicalRecord=3, Field=4, Transformation=5, Destination=6, DerivedOutput=7 }
public enum LineageRelation { Contains=1, Reads=2, Transforms=3, Writes=4, Derives=5 }
public enum LineageConfidence { Observed=1, Inferred=2 }
public enum LineageDirection { Upstream=1, Downstream=2 }
public sealed record LineageNode(Guid NodeId, LineageNodeKind Kind);
public sealed record LineageEdge(Guid EdgeId, Guid SourceId, Guid TargetId, LineageRelation Relation,
    LineageConfidence Confidence, Guid? EvidenceEventId);
public sealed record LineageNeighbor(LineageEdge Edge, LineageNode Source, LineageNode Target);
public sealed record LineageNeighborhood(LineageNode Root, IReadOnlyList<LineageNeighbor> Neighbors, bool Truncated);

/// <summary>Server-only metadata persistence. Workspace must be supplied by a trusted authorized
/// context. Observed edges must be emitted by instrumentation with direct evidence; a reference
/// to an audit event alone does not prove causality. Never expose this constructor to requests.</summary>
public sealed class LineageGraph(Guid authorizedWorkspaceId)
{
    private readonly Guid workspaceId=authorizedWorkspaceId!=Guid.Empty ? authorizedWorkspaceId :
        throw new ArgumentException("Authorized workspace required.",nameof(authorizedWorkspaceId));
    public const int MaxNeighbors=128;
    public const int MaxDepth=4;

    // True = inserted; false = exact retry; divergent metadata for an existing ID fails.
    public async Task<bool> RegisterAsync(NpgsqlTransaction tx,LineageNode node,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.NodeId==Guid.Empty || !Enum.IsDefined(node.Kind))
            throw new ArgumentException("Invalid lineage node.",nameof(node));
        await using (var insert=Command(tx,"""
            INSERT INTO chronicle_gate.lineage_nodes(workspace_id,node_id,kind)
            VALUES (@w,@id,@kind) ON CONFLICT (workspace_id,node_id) DO NOTHING
            """))
        {
            insert.Parameters.AddWithValue("id",node.NodeId);
            insert.Parameters.AddWithValue("kind",(int)node.Kind);
            if (await insert.ExecuteNonQueryAsync(ct)==1) return true;
        }
        var existing=await ReadNodeAsync(tx,node.NodeId,ct);
        if (existing!=node) throw new InvalidOperationException("Conflicting lineage node ID.");
        return false;
    }

    public async Task<bool> AppendAsync(NpgsqlTransaction tx,LineageEdge edge,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(edge);
        if (edge.EdgeId==Guid.Empty || edge.SourceId==Guid.Empty || edge.TargetId==Guid.Empty ||
            edge.SourceId==edge.TargetId || !Enum.IsDefined(edge.Relation) || !Enum.IsDefined(edge.Confidence) ||
            (edge.Confidence==LineageConfidence.Observed && (edge.EvidenceEventId is null || edge.EvidenceEventId==Guid.Empty)) ||
            (edge.Confidence==LineageConfidence.Inferred && edge.EvidenceEventId is not null))
            throw new ArgumentException("Invalid lineage edge metadata or evidence.",nameof(edge));
        await using (var insert=Command(tx,"""
            INSERT INTO chronicle_gate.lineage_edges(workspace_id,edge_id,source_id,target_id,relation,confidence,evidence_event_id)
            VALUES (@w,@id,@source,@target,@relation,@confidence,@evidence)
            ON CONFLICT (workspace_id,edge_id) DO NOTHING
            """))
        {
            var p=insert.Parameters;
            p.AddWithValue("id",edge.EdgeId); p.AddWithValue("source",edge.SourceId); p.AddWithValue("target",edge.TargetId);
            p.AddWithValue("relation",(int)edge.Relation); p.AddWithValue("confidence",(int)edge.Confidence);
            p.AddWithValue("evidence",NpgsqlDbType.Uuid,(object?)edge.EvidenceEventId ?? DBNull.Value);
            if (await insert.ExecuteNonQueryAsync(ct)==1) return true;
        }
        await using var query=Command(tx,"""
            SELECT edge_id,source_id,target_id,relation,confidence,evidence_event_id
            FROM chronicle_gate.lineage_edges WHERE workspace_id=@w AND edge_id=@id
            """);
        query.Parameters.AddWithValue("id",edge.EdgeId);
        await using var row=await query.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct) || ReadEdge(row)!=edge)
            throw new InvalidOperationException("Conflicting lineage edge ID.");
        return false;
    }

    // Bounded one-hop read in either direction. Both indexed scans fetch at most limit+1 edges;
    // no implicit transitive expansion or inference, and truncation must be surfaced to consumers.
    // Missing/foreign roots are indistinguishable (null).
    public async Task<LineageNeighborhood?> ReadNeighborhoodAsync(NpgsqlTransaction tx,Guid nodeId,
        int limit=MaxNeighbors,CancellationToken ct=default)
    {
        if (nodeId==Guid.Empty) throw new ArgumentException("Node required.",nameof(nodeId));
        if (limit is <1 or >MaxNeighbors) throw new ArgumentOutOfRangeException(nameof(limit));
        var root=await ReadNodeAsync(tx,nodeId,ct);
        if (root is null) return null;
        await using var command=Command(tx,"""
            WITH candidates AS (
                (SELECT * FROM chronicle_gate.lineage_edges
                 WHERE workspace_id=@w AND source_id=@id ORDER BY edge_id LIMIT @limit)
                UNION ALL
                (SELECT * FROM chronicle_gate.lineage_edges
                 WHERE workspace_id=@w AND target_id=@id ORDER BY edge_id LIMIT @limit)
            )
            SELECT e.edge_id,e.source_id,e.target_id,e.relation,e.confidence,e.evidence_event_id,s.kind,t.kind
            FROM candidates e
            JOIN chronicle_gate.lineage_nodes s ON s.workspace_id=e.workspace_id AND s.node_id=e.source_id
            JOIN chronicle_gate.lineage_nodes t ON t.workspace_id=e.workspace_id AND t.node_id=e.target_id
            ORDER BY e.edge_id LIMIT @limit
            """);
        command.Parameters.AddWithValue("id",nodeId);
        command.Parameters.AddWithValue("limit",limit+1);
        await using var row=await command.ExecuteReaderAsync(ct);
        var neighbors=new List<LineageNeighbor>();
        while (await row.ReadAsync(ct))
        {
            if (neighbors.Count==limit) return new(root,neighbors.AsReadOnly(),true);
            var edge=ReadEdge(row);
            neighbors.Add(new(edge,new(edge.SourceId,(LineageNodeKind)row.GetInt32(6)),
                new(edge.TargetId,(LineageNodeKind)row.GetInt32(7))));
        }
        return new(root,neighbors.AsReadOnly(),false);
    }

    // Directional breadth-first traversal. Each indexed scan explores a visited node once.
    // At most limit+1 nodes, limit+1 returned rows and limit+1 edge scans are needed.
    // At depth cutoff we do not inspect edges beyond the requested horizon.
    // The result is recorded relationships, not an inferred proof of consequence.
    public async Task<LineageNeighborhood?> ReadDirectionalAsync(NpgsqlTransaction tx,Guid nodeId,
        LineageDirection direction,int depth,int limit=MaxNeighbors,CancellationToken ct=default)
    {
        if (nodeId==Guid.Empty) throw new ArgumentException("Node required.",nameof(nodeId));
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (depth is <1 or >MaxDepth) throw new ArgumentOutOfRangeException(nameof(depth));
        if (limit is <1 or >MaxNeighbors) throw new ArgumentOutOfRangeException(nameof(limit));
        var root=await ReadNodeAsync(tx,nodeId,ct);
        if (root is null) return null;
        var queue=new Queue<(Guid Id,int Distance)>();
        var visited=new HashSet<Guid>{nodeId};
        var neighbors=new List<LineageNeighbor>();
        queue.Enqueue((nodeId,0));
        // Only a fixed enum selects the indexed column; no request text enters SQL.
        var predicate=direction==LineageDirection.Downstream?"source_id":"target_id";
        while (queue.TryDequeue(out var current))
        {
            ct.ThrowIfCancellationRequested();
            if (current.Distance>=depth) continue;
            await using var command=Command(tx,$"""
                WITH candidates AS (
                    SELECT * FROM chronicle_gate.lineage_edges
                    WHERE workspace_id=@w AND {predicate}=@id ORDER BY edge_id LIMIT @remaining
                )
                SELECT e.edge_id,e.source_id,e.target_id,e.relation,e.confidence,e.evidence_event_id,s.kind,t.kind
                FROM candidates e
                JOIN chronicle_gate.lineage_nodes s ON s.workspace_id=e.workspace_id AND s.node_id=e.source_id
                JOIN chronicle_gate.lineage_nodes t ON t.workspace_id=e.workspace_id AND t.node_id=e.target_id
                ORDER BY e.edge_id
                """);
            command.Parameters.AddWithValue("id",current.Id);
            command.Parameters.AddWithValue("remaining",limit-neighbors.Count+1);
            await using var rows=await command.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
            {
                if (neighbors.Count==limit) return new(root,neighbors.AsReadOnly(),true);
                var edge=ReadEdge(rows);
                neighbors.Add(new(edge,new(edge.SourceId,(LineageNodeKind)rows.GetInt32(6)),
                    new(edge.TargetId,(LineageNodeKind)rows.GetInt32(7))));
                var next=direction==LineageDirection.Downstream?edge.TargetId:edge.SourceId;
                if (visited.Add(next)) queue.Enqueue((next,current.Distance+1));
            }
        }
        return new(root,neighbors.AsReadOnly(),false);
    }

    private async Task<LineageNode?> ReadNodeAsync(NpgsqlTransaction tx,Guid id,CancellationToken ct)
    {
        await using var query=Command(tx,"SELECT kind FROM chronicle_gate.lineage_nodes WHERE workspace_id=@w AND node_id=@id");
        query.Parameters.AddWithValue("id",id);
        return await query.ExecuteScalarAsync(ct) is int kind ? new(id,(LineageNodeKind)kind) : null;
    }

    private NpgsqlCommand Command(NpgsqlTransaction tx,string sql)
    {
        ArgumentNullException.ThrowIfNull(tx);
        var connection=tx.Connection ?? throw new InvalidOperationException("Active transaction required.");
        var cmd=new NpgsqlCommand(sql,connection,tx);
        cmd.Parameters.AddWithValue("w",workspaceId);
        return cmd;
    }

    private static LineageEdge ReadEdge(NpgsqlDataReader row)=>new(row.GetGuid(0),row.GetGuid(1),row.GetGuid(2),
        (LineageRelation)row.GetInt32(3),(LineageConfidence)row.GetInt32(4),
        row.IsDBNull(5)?null:row.GetGuid(5));
}
