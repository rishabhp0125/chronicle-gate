using ChronicleGate.Identity;
using ChronicleGate.Lineage;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

namespace ChronicleGate.Gateway;

// Explicitly enabled human operator metadata inspection in the registered fictional workspace.
// Neither an opaque node ID nor customer-read or policy-management grants authorize this read.
public sealed class GatewayLineageRead
{
    public const string Permission = "demo:lineage:read";
    private readonly string? connectionString;
    private readonly Guid workspace;
    private GatewayLineageRead(string? connectionString, Guid workspace) =>
        (this.connectionString, this.workspace) = (connectionString, workspace);
    public bool Enabled => connectionString is not null;

    public static GatewayLineageRead FromConfiguration(IConfiguration config)
    {
        if (!GatewaySyntheticCustomer.FromConfiguration(config).Enabled ||
            !bool.TryParse(config["ChronicleGate:Demo:EnableCustomerLineage"], out var capture) || !capture ||
            !bool.TryParse(config["ChronicleGate:Demo:EnableLineageRead"], out var enabled) || !enabled ||
            !Guid.TryParse(config["ChronicleGate:Demo:WorkspaceId"], out var workspace) || workspace == Guid.Empty)
            return new(null, default);
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(config["ChronicleGate:Auth:Postgres"]!)
            { Timeout = 5, CommandTimeout = 5, MaxPoolSize = 10, IncludeErrorDetail = false };
            return new(settings.ConnectionString, workspace);
        }
        catch (ArgumentException) { return new(null, default); }
    }

    internal async Task<IResult> HandleAsync(Guid requested, Guid node, HttpContext context,
        GatewayAuthenticator authenticator, TimeProvider clock, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Enabled || !authenticator.Enabled) return Results.StatusCode(503);
        var auth = context.Request.Headers.Authorization;
        if (auth.Count != 1 || string.IsNullOrEmpty(auth[0])) return Results.StatusCode(401);
        if (requested != workspace || auth[0]!.Length > 8200 ||
            !auth[0]!.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(403);
        if (node == Guid.Empty) return Results.StatusCode(400);
        int limit = LineageGraph.MaxNeighbors;
        LineageDirection? direction = null;
        int depth = 1;
        var query = context.Request.Query;
        if (query.Keys.Any(k => !string.Equals(k, "limit", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(k, "direction", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(k, "depth", StringComparison.OrdinalIgnoreCase)))
            return Results.StatusCode(400);
        if (query.TryGetValue("limit", out var values) &&
            (values.Count != 1 || !int.TryParse(values[0], out limit) || limit < 1 || limit > LineageGraph.MaxNeighbors))
            return Results.StatusCode(400);
        if (query.ContainsKey("direction") || query.ContainsKey("depth"))
        {
            if (!query.TryGetValue("direction", out var directions) || directions.Count != 1 ||
                !query.TryGetValue("depth", out var depths) || depths.Count != 1 ||
                !int.TryParse(depths[0], out depth) || depth < 1 || depth > LineageGraph.MaxDepth)
                return Results.StatusCode(400);
            direction = directions[0] switch
            {
                "upstream" => LineageDirection.Upstream,
                "downstream" => LineageDirection.Downstream,
                _ => null
            };
            if (direction is null) return Results.StatusCode(400);
        }
        try
        {
            var now = clock.GetUtcNow();
            var actor = await authenticator.AuthenticateAsync(workspace, auth[0]!, Permission, now, ct);
            if (actor is null || actor.Identity.Kind != IdentityKind.Human) return Results.StatusCode(403);
            await using var db = new NpgsqlConnection(connectionString);
            await db.OpenAsync(ct);
            await using var tx = await db.BeginTransactionAsync(ct);
            NpgsqlCommand Command(string sql)
            {
                var cmd = new NpgsqlCommand(sql, db, tx);
                cmd.Parameters.AddWithValue("w", workspace);
                cmd.Parameters.AddWithValue("i", actor.Identity.IdentityId);
                return cmd;
            }

            // Recheck and lock the exact current grants, identity and session in the read transaction.
            // A concurrently revoked credential or removed grant cannot authorize a later data read.
            await using (var identity = Command("""
                SELECT 1 FROM chronicle_gate.identities
                WHERE workspace_id=@w AND identity_id=@i AND identity_kind='human' AND is_active FOR SHARE
                """))
                if (await identity.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
            await using (var grant = Command("""
                SELECT 1 FROM chronicle_gate.identity_roles ir
                JOIN chronicle_gate.role_permissions rp USING (workspace_id,role_id)
                WHERE ir.workspace_id=@w AND ir.identity_id=@i AND rp.permission=@permission
                LIMIT 1 FOR SHARE OF ir,rp
                """))
            {
                grant.Parameters.AddWithValue("permission", Permission);
                if (await grant.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
            }
            if (actor.HumanSessionId is Guid sessionId)
            {
                await using var session = Command("""
                    SELECT 1 FROM chronicle_gate.human_sessions
                    WHERE workspace_id=@w AND identity_id=@i AND session_id=@session
                      AND NOT is_revoked AND issued_at<=@now AND expires_at>@now FOR SHARE
                    """);
                session.Parameters.AddWithValue("session", sessionId);
                session.Parameters.AddWithValue("now", clock.GetUtcNow().ToUniversalTime());
                if (await session.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var repository = new LineageGraph(workspace);
            var graph = direction is { } traversal
                ? await repository.ReadDirectionalAsync(tx, node, traversal, depth, limit, deadline.Token)
                : await repository.ReadNeighborhoodAsync(tx, node, limit, deadline.Token);
            await tx.CommitAsync(deadline.Token);
            if (graph is null) return Results.StatusCode(404);
            var root = new { nodeId = graph.Root.NodeId, kind = graph.Root.Kind.ToString() };
            var neighbors = graph.Neighbors.Select(n => new
            {
                edgeId = n.Edge.EdgeId, sourceId = n.Source.NodeId, sourceKind = n.Source.Kind.ToString(),
                targetId = n.Target.NodeId, targetKind = n.Target.Kind.ToString(),
                relation = n.Edge.Relation.ToString(), confidence = n.Edge.Confidence.ToString(),
                evidenceEventId = n.Edge.EvidenceEventId
            }).ToArray();
            return direction is null
                ? Results.Ok(new { root, neighbors, truncated = graph.Truncated })
                : Results.Ok(new { root, neighbors, truncated = graph.Truncated,
                    direction = direction == LineageDirection.Upstream ? "upstream" : "downstream", depth });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Results.StatusCode(503); }
    }
}

public static class GatewayLineageReadEndpoints
{
    public static IServiceCollection AddGatewayLineageRead(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(GatewayLineageRead.FromConfiguration(config));
        return services;
    }

    public static IEndpointRouteBuilder MapGatewayLineageRead(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/workspaces/{workspaceId:guid}/demo/lineage/{nodeId:guid}",
            (Guid workspaceId, Guid nodeId, HttpContext context, GatewayAuthenticator authenticator,
                GatewayLineageRead lineage, TimeProvider clock, CancellationToken ct) =>
                lineage.HandleAsync(workspaceId, nodeId, context, authenticator, clock, ct))
            .RequireRateLimiting("gateway-access-probe");
        return endpoints;
    }
}
