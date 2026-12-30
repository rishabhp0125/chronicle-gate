using ChronicleGate.DemoSessions;
using ChronicleGate.Demo.PolicyScenarios;
using ChronicleGate.Replay;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChronicleGate.Gateway;

// Separate from operator JWTs and workspace-based endpoints. Never grants a domain identity.
public sealed class GatewayAnonymousDemo : IDisposable
{
    internal const string Limiter = "anonymous-demo-session";
    private static readonly JsonSerializerOptions FixtureJson = new(JsonSerializerDefaults.Web);
    private readonly NpgsqlDataSource? database;
    private readonly AnonymousDemoSessions? sessions;
    private readonly SemaphoreSlim readinessGate = new(1, 1);
    private long lastProbe;
    private bool probed, ready;
    private GatewayAnonymousDemo(NpgsqlDataSource? source)
    {
        database = source;
        sessions = source is null ? null : new AnonymousDemoSessions(source);
    }

    internal static GatewayAnonymousDemo FromConfiguration(IConfiguration config)
    {
        if (!bool.TryParse(config["ChronicleGate:Demo:EnableAnonymousSessions"], out var enabled) || !enabled)
            return new(null);
        var connection = config["ChronicleGate:Demo:AnonymousPostgres"];
        if (string.IsNullOrWhiteSpace(connection)) return new(null);
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connection)
            {
                Timeout = 5, CommandTimeout = 5, MaxPoolSize = 4, IncludeErrorDetail = false
            };
            return new(NpgsqlDataSource.Create(settings.ConnectionString));
        }
        catch (ArgumentException) { return new(null); }
    }

    internal bool RetentionAvailable => sessions is not null;

    // Trusted host-only maintenance. Never reachable from an HTTP route.
    internal Task<DemoRetentionResult> RetireExpiredAsync(CancellationToken ct) =>
        sessions is null ? throw new InvalidOperationException("Anonymous retention is unavailable.") :
            sessions.CleanupExpiredManagedWorkspacesAsync(ct);

    // Bounded single-flight read-only probe through the existing pool.
    internal async Task<bool> ReadyAsync(CancellationToken ct)
    {
        if (database is null || !readinessGate.Wait(0)) return false;
        try
        {
            if (probed && Stopwatch.GetElapsedTime(lastProbe) < TimeSpan.FromSeconds(5))
                return ready;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await using var connection = await database.OpenConnectionAsync(deadline.Token);
                await using var command = new NpgsqlCommand("""
                    SELECT w.workspace_id, d.session_id, d.retention_managed, r.run_id, r.payload
                    FROM chronicle_gate.workspaces w
                    CROSS JOIN chronicle_gate.anonymous_demo_sessions d
                    CROSS JOIN chronicle_gate.anonymous_scenario_runs r LIMIT 0
                    """, connection);
                await using var reader = await command.ExecuteReaderAsync(deadline.Token);
                ready = true;
            }
            catch (Exception) { ready = false; } // No database details.
            lastProbe = Stopwatch.GetTimestamp();
            probed = true;
            return ready;
        }
        finally { readinessGate.Release(); }
    }

    public void Dispose()
    {
        database?.Dispose();
        readinessGate.Dispose();
    }

    internal async Task<IResult> HandleAsync(HttpContext context, string operation, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (sessions is null) return Results.StatusCode(503);
        if (!context.Request.IsHttps) return Results.StatusCode(403);
        if (context.Request.QueryString.HasValue || context.Request.Headers.ContainsKey("Cookie") ||
            string.Equals(context.Request.Headers["Sec-Fetch-Site"].ToString(), "cross-site", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(400);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var request = context.Request;
            if (request.ContentLength is > 0 ||
                await request.Body.ReadAsync(new byte[1].AsMemory(), deadline.Token) != 0)
                return Results.StatusCode(400);
            var auth = request.Headers.Authorization;
            if (operation == "create")
            {
                if (auth.Count != 0) return Results.StatusCode(400);
                var result = await sessions.TryCreateAsync(deadline.Token);
                if (result.Status != DemoAdmission.Issued || result.Session is not { } issued)
                    return Results.StatusCode(429);
                return Results.Json(new { sessionId = issued.Scope.SessionId, workspaceId = issued.Scope.WorkspaceId,
                    expiresAt = issued.Scope.ExpiresAt, secret = issued.Secret }, statusCode: 201);
            }
            const string scheme = "ChronicleGateAnonymous ";
            if (auth.Count != 1 || auth[0] is not { } proof ||
                proof.Length != scheme.Length + 36 + 1 + 64 ||
                !proof.StartsWith(scheme, StringComparison.Ordinal) || proof[scheme.Length + 36] != '.' ||
                !Guid.TryParseExact(proof.Substring(scheme.Length,36), "D", out var id) || id == Guid.Empty)
                return Results.StatusCode(401);
            var secret = proof[(scheme.Length+37)..];
            if (!secret.All(Uri.IsHexDigit)) return Results.StatusCode(401);
            if (operation == "revoke")
                return await sessions.RevokeAsync(id, secret, deadline.Token) ? Results.NoContent() : Results.StatusCode(403);
            if (operation.StartsWith("run:", StringComparison.Ordinal))
            {
                if (!Guid.TryParseExact(operation["run:".Length..],"D",out var runId) || runId==Guid.Empty)
                    return Results.NotFound();
                var saved = await sessions.ReadRunAsync(id,secret,runId,deadline.Token);
                return !saved.Authorized ? Results.StatusCode(403) :
                    saved.Payload is null ? Results.NotFound() : Results.Content(saved.Payload,"application/json");
            }
            if (operation.StartsWith("scenario:", StringComparison.Ordinal))
            {
                var slug = operation["scenario:".Length..];
                PolicyScenario? scenario = slug switch
                {
                    "agent-over-permission" => PolicyScenario.AgentOverPermission,
                    "sensitive-field-exposure" => PolicyScenario.SensitiveFieldExposure,
                    "cross-tenant-attempt" => PolicyScenario.CrossTenantAttempt,
                    "policy-regression" => PolicyScenario.PolicyRegression,
                    _ => null
                };
                var orderScenario = slug is RegisteredAnonymousOrderScenarios.DuplicateOrder or RegisteredAnonymousOrderScenarios.PaymentOutage;
                if (scenario is null && !orderScenario) return Results.NotFound();
                await using var connection = await database!.OpenConnectionAsync(deadline.Token);
                await using var transaction = await connection.BeginTransactionAsync(deadline.Token);
                var authorized = await sessions.ConsumeActionAsync(transaction, id, secret, deadline.Token);
                if (authorized is null) return Results.StatusCode(403);
                // Pure fixture evaluation under the same transaction as the reserved action.
                // No actual policies or customer records are read or changed.
                var runId = Guid.NewGuid();
                var (outcome,trace) = AnonymousExecutionTrace.Observe(
                    scenario is not null ? "policy-fixture" : "order-fixture",
                    () => scenario is { } policy
                        ? (object)new SyntheticPolicyScenarios(authorized.WorkspaceId).Run(runId, policy)
                        : RegisteredAnonymousOrderScenarios.Run(authorized.WorkspaceId, runId, slug));
                var result = JsonSerializer.SerializeToNode(outcome,outcome.GetType(),FixtureJson) as JsonObject
                    ?? throw new InvalidOperationException("Registered outcome must be an object.");
                result.Add("executionTrace",JsonSerializer.SerializeToNode(trace,FixtureJson));
                var json = result.ToJsonString(FixtureJson);
                await sessions.RecordRunAsync(transaction,authorized,runId,json,deadline.Token);
                await transaction.CommitAsync(deadline.Token);
                return Results.Content(json,"application/json");
            }
            var scope = await sessions.AuthenticateAsync(id, secret, deadline.Token);
            return scope is null ? Results.StatusCode(403) : Results.Ok(scope);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Results.StatusCode(503); } // Never expose connection/proof details.
    }
}

public static class GatewayAnonymousDemoEndpoints
{
    public static IServiceCollection AddGatewayAnonymousDemo(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(_ => GatewayAnonymousDemo.FromConfiguration(config));
        if (bool.TryParse(config["ChronicleGate:Demo:EnableAnonymousSessions"], out var demoEnabled) && demoEnabled &&
            bool.TryParse(config["ChronicleGate:Demo:EnableAnonymousRetention"], out var retentionEnabled) && retentionEnabled)
            services.AddHostedService<AnonymousRetentionWorker>();
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;
            options.OnRejected = (context, _) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return ValueTask.CompletedTask;
            };
            options.AddFixedWindowLimiter(GatewayAnonymousDemo.Limiter, limiter =>
            {
                limiter.PermitLimit = 40;
                limiter.Window = TimeSpan.FromMinutes(1);
                limiter.QueueLimit = 0;
            });
        });
        return services;
    }

    public static IEndpointRouteBuilder MapGatewayAnonymousDemo(this IEndpointRouteBuilder endpoints)
    {
        const string path = "/api/demo/anonymous/session";
        endpoints.MapPost(path, (HttpContext context, GatewayAnonymousDemo sessions, CancellationToken ct) =>
            sessions.HandleAsync(context, "create", ct)).RequireRateLimiting(GatewayAnonymousDemo.Limiter);
        endpoints.MapGet(path, (HttpContext context, GatewayAnonymousDemo sessions, CancellationToken ct) =>
            sessions.HandleAsync(context, "read", ct)).RequireRateLimiting(GatewayAnonymousDemo.Limiter);
        endpoints.MapPost(path + "/revoke", (HttpContext context, GatewayAnonymousDemo sessions, CancellationToken ct) =>
            sessions.HandleAsync(context, "revoke", ct)).RequireRateLimiting(GatewayAnonymousDemo.Limiter);
        endpoints.MapPost("/api/demo/anonymous/scenarios/{scenario}", (string scenario, HttpContext context, GatewayAnonymousDemo sessions, CancellationToken ct) =>
            sessions.HandleAsync(context, "scenario:" + scenario, ct)).RequireRateLimiting(GatewayAnonymousDemo.Limiter);
        endpoints.MapGet("/api/demo/anonymous/runs/{runId}", (string runId, HttpContext context, GatewayAnonymousDemo sessions, CancellationToken ct) =>
            sessions.HandleAsync(context, "run:" + runId, ct)).RequireRateLimiting(GatewayAnonymousDemo.Limiter);
        return endpoints;
    }
}
