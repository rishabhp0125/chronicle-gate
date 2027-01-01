using System.Data;
using System.Globalization;
using ChronicleGate.Demo.Commerce;
using ChronicleGate.Identity;
using ChronicleGate.Replay;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

namespace ChronicleGate.Gateway;

// Private operator only. This is a read-only comparison of registered fictional
// order receipts, not a live command or a public anonymous demo route.
public sealed class GatewayOrderReplay
{
    public const string Permission = "demo:order:replay";
    private readonly string? connectionString;
    private readonly Guid workspace;
    private GatewayOrderReplay(string? connectionString, Guid workspace) =>
        (this.connectionString, this.workspace) = (connectionString, workspace);

    public static GatewayOrderReplay FromConfiguration(IConfiguration config)
    {
        if (!bool.TryParse(config["ChronicleGate:Demo:EnableOrderReplay"], out var enabled) || !enabled ||
            !bool.TryParse(config["ChronicleGate:Demo:EnableHumanSessions"], out var sessions) || !sessions ||
            bool.TryParse(config["ChronicleGate:Hosted:Enabled"], out var hosted) && hosted ||
            !Guid.TryParse(config["ChronicleGate:Demo:WorkspaceId"], out var workspace) || workspace == Guid.Empty ||
            string.IsNullOrWhiteSpace(config["ChronicleGate:Auth:Postgres"]))
            return new(null, default);
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(config["ChronicleGate:Auth:Postgres"])
            {
                Timeout = 5, CommandTimeout = 5, MaxPoolSize = 10, IncludeErrorDetail = false,
                PersistSecurityInfo = false
            };
            return new(settings.ConnectionString, workspace);
        }
        catch (ArgumentException) { return new(null, default); }
    }

    private sealed record ComparisonStep(int Attempt, Guid ObservedEventId, string ObservedState,
        int ObservedConsumedUnits, string SimulatedState, int SimulatedConsumedUnits,
        int SimulatedStockAfter, bool SkippedAfterTerminal, bool DuplicateIgnored);

    private sealed record Plan(int Stock, int? Anchor = null, int? Through = null,
        OrderFaultInjection? Fault = null);

    private static Plan? Parse(HttpRequest request, bool fault)
    {
        // Closed contract, explicit stock assumption; no request body or arbitrary replay target.
        if (request.QueryString.Value is { Length: > 200 } || request.ContentLength is > 0 ||
            request.Headers.ContainsKey("Transfer-Encoding")) return null;
        var query = request.Query;
        bool Number(string key, int min, int max, out int result)
        {
            result = 0;
            return query.TryGetValue(key, out var values) && values.Count == 1 &&
                int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out result) &&
                result >= min && result <= max;
        }
        if (!Number("stock", 0, SyntheticCommerce.MaxInitialStock, out var stock)) return null;
        if (fault)
        {
            if (query.Count != 3 || !Number("attempt", 1, SyntheticCommerce.MaxAttempts, out var attempt) ||
                !query.TryGetValue("kind", out var kinds) || kinds.Count != 1) return null;
            var kind = kinds[0] switch
            {
                "PaymentOutage" => SyntheticOrderFaultKind.PaymentOutage,
                "PaymentRecovery" => SyntheticOrderFaultKind.PaymentRecovery,
                "DuplicateEvent" => SyntheticOrderFaultKind.DuplicateEvent,
                _ => (SyntheticOrderFaultKind?)null
            };
            return kind is { } registered ? new(stock, Fault: new(attempt, registered)) : null;
        }
        if (query.Count == 1) return new(stock);
        if (query.Count != 3 ||
            !Number("anchor", 1, SyntheticCommerce.MaxAttempts - 1, out var anchor) ||
            !Number("through", anchor + 1, SyntheticCommerce.MaxAttempts, out var through))
            return null;
        return new(stock, anchor, through);
    }

    internal async Task<IResult> HandleAsync(Guid requested, Guid orderId, bool fault,
        HttpContext context, GatewayAuthenticator authenticator, GatewayDemoSessions sessions,
        TimeProvider clock, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (connectionString is null || !authenticator.Enabled || !sessions.Enabled)
            return Results.StatusCode(503);
        if (!context.Request.IsHttps) return Results.StatusCode(403);
        var auth = context.Request.Headers.Authorization;
        if (auth.Count != 1 || string.IsNullOrEmpty(auth[0])) return Results.StatusCode(401);
        if (requested != workspace || !sessions.Supports(requested) || auth[0]!.Length > 8200 ||
            !auth[0]!.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(403);
        if (orderId == Guid.Empty) return Results.StatusCode(400);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        try
        {
            var actor = await authenticator.AuthenticateAsync(workspace, auth[0]!, Permission,
                clock.GetUtcNow(), token);
            if (actor is null || actor.Identity.Kind != IdentityKind.Human ||
                actor.HumanSessionId is not Guid sessionId)
                return Results.StatusCode(403);
            var plan = Parse(context.Request, fault);
            if (plan is null) return Results.StatusCode(400);

            await using var db = new NpgsqlConnection(connectionString);
            await db.OpenAsync(token);
            await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            NpgsqlCommand Command(string sql)
            {
                var cmd = new NpgsqlCommand(sql, db, tx);
                cmd.Parameters.AddWithValue("w", workspace);
                cmd.Parameters.AddWithValue("i", actor.Identity.IdentityId);
                return cmd;
            }

            // Lock current identity, exact role grant and session before reading any
            // order evidence, in the same snapshot and established lock order.
            await using (var identity = Command("""
                SELECT 1 FROM chronicle_gate.identities
                WHERE workspace_id=@w AND identity_id=@i AND identity_kind='human' AND is_active FOR SHARE
                """))
                if (await identity.ExecuteScalarAsync(token) is null) return Results.StatusCode(403);
            await using (var grant = Command("""
                SELECT 1 FROM chronicle_gate.identity_roles ir
                JOIN chronicle_gate.role_permissions rp USING (workspace_id,role_id)
                WHERE ir.workspace_id=@w AND ir.identity_id=@i AND rp.permission=@permission
                LIMIT 1 FOR SHARE OF ir,rp
                """))
            {
                grant.Parameters.AddWithValue("permission", Permission);
                if (await grant.ExecuteScalarAsync(token) is null) return Results.StatusCode(403);
            }
            await using (var session = Command("""
                SELECT 1 FROM chronicle_gate.human_sessions
                WHERE workspace_id=@w AND identity_id=@i AND session_id=@session
                  AND NOT is_revoked AND issued_at<=@now AND expires_at>@now FOR SHARE
                """))
            {
                session.Parameters.AddWithValue("session", sessionId);
                session.Parameters.AddWithValue("now", clock.GetUtcNow().ToUniversalTime());
                if (await session.ExecuteScalarAsync(token) is null) return Results.StatusCode(403);
            }

            // No writes; this transaction is not SET READ ONLY because PostgreSQL row locks
            // are required for live authorization. The shared observer only performs SELECTs.
            var history = await OrderHistoryRepository.ReadInTransactionAsync(workspace, orderId, tx, token);
            if (history is null) return Results.StatusCode(404);
            ComparisonStep[] steps;
            string mode;
            if (plan.Fault is { } injection)
            {
                if (injection.Attempt > history.Attempts.Count) return Results.StatusCode(400);
                var result = SyntheticOrderFaultSimulator.Run(history, plan.Stock, [injection]);
                mode = "Fault";
                steps = result.Steps.Select(s => new ComparisonStep(s.Attempt, s.ObservedEventId,
                    s.ObservedState.ToString(), s.ObservedConsumedUnits, s.SimulatedState.ToString(),
                    s.SimulatedConsumedUnits, s.SimulatedStockAfter, s.SkippedAfterTerminal, s.DuplicateIgnored)).ToArray();
            }
            else
            {
                SandboxOrderReplay result;
                if (plan.Anchor is int anchor && plan.Through is int through)
                {
                    if (through > history.Snapshots.Count || history.AtAttempt(anchor).State != SyntheticOrderState.Pending)
                        return Results.StatusCode(400);
                    result = SyntheticOrderSandboxReplay.Selective(history, anchor, through, plan.Stock);
                }
                else result = SyntheticOrderSandboxReplay.Full(history, plan.Stock);
                mode = result.Mode.ToString();
                steps = result.Steps.Select(s => new ComparisonStep(s.Attempt, s.ObservedEventId,
                    s.ObservedState.ToString(), s.ObservedConsumedUnits, s.SimulatedState.ToString(),
                    s.SimulatedConsumedUnits, s.SimulatedStockAfter, false, false)).ToArray();
            }
            // Keep session expiry strict even if the bounded read consumed its final seconds.
            await using (var current = Command("""
                SELECT 1 FROM chronicle_gate.human_sessions
                WHERE workspace_id=@w AND identity_id=@i AND session_id=@session
                  AND NOT is_revoked AND issued_at<=@now AND expires_at>@now
                """))
            {
                current.Parameters.AddWithValue("session", sessionId);
                current.Parameters.AddWithValue("now", clock.GetUtcNow().ToUniversalTime());
                if (await current.ExecuteScalarAsync(token) is null) return Results.StatusCode(403);
            }
            await tx.CommitAsync(token);
            return Results.Ok(new { orderId, mode, assumedStock = plan.Stock, steps });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Results.StatusCode(503); }
    }
}

public static class GatewayOrderReplayEndpoints
{
    public static IServiceCollection AddGatewayOrderReplay(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(GatewayOrderReplay.FromConfiguration(config));
        return services;
    }

    public static IEndpointRouteBuilder MapGatewayOrderReplay(this IEndpointRouteBuilder endpoints)
    {
        const string route = "/api/workspaces/{workspaceId:guid}/demo/orders/{orderId:guid}";
        endpoints.MapGet(route + "/replay",
            (Guid workspaceId, Guid orderId, HttpContext context, GatewayAuthenticator authenticator,
                GatewayDemoSessions sessions, GatewayOrderReplay replay, TimeProvider clock, CancellationToken ct) =>
                replay.HandleAsync(workspaceId, orderId, false, context, authenticator, sessions, clock, ct))
            .RequireRateLimiting("gateway-access-probe");
        endpoints.MapGet(route + "/fault",
            (Guid workspaceId, Guid orderId, HttpContext context, GatewayAuthenticator authenticator,
                GatewayDemoSessions sessions, GatewayOrderReplay replay, TimeProvider clock, CancellationToken ct) =>
                replay.HandleAsync(workspaceId, orderId, true, context, authenticator, sessions, clock, ct))
            .RequireRateLimiting("gateway-access-probe");
        return endpoints;
    }
}
