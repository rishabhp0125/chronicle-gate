using System.Data;
using ChronicleGate.DeveloperSdk;
using ChronicleGate.EventProcessor;
using ChronicleGate.Policy;
using ChronicleGate.PolicyStore;
using Npgsql;
using Microsoft.AspNetCore.RateLimiting;

namespace ChronicleGate.Gateway;

/// <summary>Opt-in single-tenant synthetic read workflow. Never fetches or accepts customer data.</summary>
public sealed class GatewaySyntheticCustomer
{
    public const string Permission = "demo:customer:read";
    private const string Resource = "customer";
    private const string Purpose = "support";
    private readonly string? connectionString;
    private readonly bool captureLineage;
    private readonly Guid workspaceId, policyId, ownerId, resourceId;
    public bool Enabled => connectionString is not null;

    private GatewaySyntheticCustomer(string? connectionString, Guid workspaceId, Guid policyId, Guid ownerId, Guid resourceId, bool captureLineage = false) =>
        (this.connectionString, this.workspaceId, this.policyId, this.ownerId, this.resourceId, this.captureLineage) =
            (connectionString, workspaceId, policyId, ownerId, resourceId, captureLineage);

    public static GatewaySyntheticCustomer FromConfiguration(IConfiguration config)
    {
        var connection = config["ChronicleGate:Auth:Postgres"];
        // Policy selection, synthetic record ownership and purpose are exclusively server-controlled.
        if (string.IsNullOrWhiteSpace(connection) ||
            !bool.TryParse(config["ChronicleGate:Demo:EnableSyntheticCustomer"], out bool enabled) || !enabled ||
            !Guid.TryParse(config["ChronicleGate:Demo:WorkspaceId"], out var workspace) || workspace == Guid.Empty ||
            !Guid.TryParse(config["ChronicleGate:Demo:CustomerPolicyId"], out var policy) || policy == Guid.Empty ||
            !Guid.TryParse(config["ChronicleGate:Demo:CustomerOwnerId"], out var owner) || owner == Guid.Empty ||
            !Guid.TryParse(config["ChronicleGate:Demo:CustomerResourceId"], out var resource) || resource == Guid.Empty)
            return new(null, default, default, default, default);

        var lineageSetting = config["ChronicleGate:Demo:EnableCustomerLineage"];
        if (lineageSetting is not null && !bool.TryParse(lineageSetting, out _))
            return new(null, default, default, default, default);
        var lineageEnabled = bool.TryParse(lineageSetting, out var capture) && capture;
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connection)
            {
                Timeout = 5, CommandTimeout = 5, MaxPoolSize = 10, IncludeErrorDetail = false
            };
            return new(settings.ConnectionString, workspace, policy, owner, resource, lineageEnabled);
        }
        catch (ArgumentException) { return new(null, default, default, default, default); }
    }

    public bool SupportsWorkspace(Guid candidate) => Enabled && candidate == workspaceId;

    public async Task<AuditedCustomerDecision?> ReadAsync(AuthenticatedGatewayIdentity authorization,
        DateTimeOffset now, CancellationToken ct)
    {
        // The caller can issue only a request-bound identity after credential and scope checks.
        var identity = authorization.Identity;
        if (connectionString is null || identity.WorkspaceId != workspaceId ||
            !identity.IsActive || authorization.Permission != Permission)
            return null;

        // Policy versions are immutable through the store. Read the candidate, then lock and
        // compare its active pointer inside the same transaction as the live grants and audit.
        var policy = await new PolicyRepository(connectionString, workspaceId, identity.IdentityId)
            .GetActiveAsync(policyId, ct);
        await using var db = new NpgsqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);

        await using var actor = new NpgsqlCommand("""
            SELECT is_active FROM chronicle_gate.identities
            WHERE workspace_id=@w AND identity_id=@i AND identity_kind=@kind FOR SHARE
            """, db, tx);
        actor.Parameters.AddWithValue("w", workspaceId);
        actor.Parameters.AddWithValue("i", identity.IdentityId);
        actor.Parameters.AddWithValue("kind", identity.Kind.ToString().ToLowerInvariant());
        var active = await actor.ExecuteScalarAsync(ct);
        if (active is not bool currentActive) return null;

        var roles = new List<string>();
        await using (var assigned = Command("""
            SELECT r.role_key FROM chronicle_gate.identity_roles ir
            JOIN chronicle_gate.roles r USING (workspace_id,role_id)
            WHERE ir.workspace_id=@w AND ir.identity_id=@i
            ORDER BY r.role_key LIMIT 65 FOR SHARE OF ir,r
            """))
        {
            await using var rows = await assigned.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct)) roles.Add(rows.GetString(0));
        }

        bool granted;
        await using (var grant = Command("""
            SELECT 1 FROM chronicle_gate.identity_roles ir
            JOIN chronicle_gate.role_permissions rp USING (workspace_id,role_id)
            WHERE ir.workspace_id=@w AND ir.identity_id=@i AND rp.permission=@permission
            LIMIT 1 FOR SHARE OF ir,rp
            """))
        {
            grant.Parameters.AddWithValue("permission", Permission);
            granted = await grant.ExecuteScalarAsync(ct) is not null;
        }

        // Machine proof-of-possession was validated before reaching this path. Also fence current
        // expiry, revocation, identity and scope through the audit commit; never read/store the secret.
        if (authorization.MachineCredentialId is Guid credentialId)
        {
            await using var credential = Command("""
                SELECT 1 FROM chronicle_gate.machine_credentials
                WHERE workspace_id=@w AND identity_id=@i AND credential_id=@credential
                  AND NOT is_revoked AND issued_at<=@now AND expires_at>@now
                  AND @permission=ANY(scopes) FOR SHARE
                """);
            credential.Parameters.AddWithValue("credential", credentialId);
            credential.Parameters.AddWithValue("now", now.ToUniversalTime());
            credential.Parameters.AddWithValue("permission", Permission);
            granted &= await credential.ExecuteScalarAsync(ct) is not null;
        }

        // A session-bound human must still be live in the same transaction that commits audit.
        if (authorization.HumanSessionId is Guid sessionId)
        {
            await using var session = Command("""
                SELECT 1 FROM chronicle_gate.human_sessions
                WHERE workspace_id=@w AND identity_id=@i AND session_id=@session
                  AND NOT is_revoked AND issued_at<=@now AND expires_at>@now FOR SHARE
                """);
            session.Parameters.AddWithValue("session", sessionId);
            session.Parameters.AddWithValue("now", now.ToUniversalTime());
            granted &= await session.ExecuteScalarAsync(ct) is not null;
        }

        await using var pointer = new NpgsqlCommand("""
            SELECT active_version_id FROM chronicle_gate.policies
            WHERE workspace_id=@w AND policy_id=@p FOR SHARE
            """, db, tx);
        pointer.Parameters.AddWithValue("w", workspaceId);
        pointer.Parameters.AddWithValue("p", policyId);
        var currentVersion = await pointer.ExecuteScalarAsync(ct) as Guid?;
        if (currentVersion != policy?.VersionId)
            throw new InvalidOperationException("Policy changed during authorization.");

        var context = new TrustedPolicyContext(workspaceId, identity.IdentityId, currentActive && granted,
            Resource, "read", Purpose, roles);
        var row = new TrustedPolicyRow(workspaceId, ownerId, Resource,
            new Dictionary<string, string?>
            {
                ["name"] = "Synthetic Customer",
                ["email"] = "synthetic@example.invalid",
                ["internal-note"] = "SYNTHETIC-ONLY"
            });
        var decision = PolicyEvaluator.Evaluate(policy, context, row);

        // This public entrypoint starts its OWN trace, regardless of client trace/baggage/causation
        // headers. An authenticated human/machine is not automatically a registered trace sender.
        var trace = TraceEnvelope.Start(recorded: true);
        var evt = new AuditEvent(Guid.NewGuid(), AuditKind.AccessDecision,
            decision.Allowed ? AuditOutcome.Allowed : AuditOutcome.Denied, identity.IdentityId,
            resourceId, decision.PolicyVersionId, trace.CorrelationId, trace.CausationId,
            trace.TraceId.ToHexString(), trace.SpanId.ToHexString(), now);
        if (!await new AuditJournal(workspaceId).AppendAsync(tx, evt, ct))
            throw new InvalidOperationException("Audit event was not appended.");
        Guid? lineageRoot = captureLineage && decision.Allowed
            ? await GatewayProjectionLineage.RecordAsync(tx, workspaceId, resourceId, evt.EventId, decision, ct)
            : null;
        await tx.CommitAsync(ct);
        return new(decision, trace.CorrelationId, lineageRoot);

        NpgsqlCommand Command(string sql)
        {
            var cmd = new NpgsqlCommand(sql, db, tx);
            cmd.Parameters.AddWithValue("w", workspaceId);
            cmd.Parameters.AddWithValue("i", identity.IdentityId);
            return cmd;
        }
    }
}

public sealed record AuditedCustomerDecision(PolicyDecision Decision, Guid CorrelationId, Guid? LineageRoot = null);

public static class GatewaySyntheticCustomerEndpoints
{
    public static IServiceCollection AddSyntheticCustomerAccess(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(GatewaySyntheticCustomer.FromConfiguration(config));
        return services;
    }

    public static IEndpointRouteBuilder MapSyntheticCustomerAccess(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/workspaces/{workspaceId:guid}/demo/customer",
            async (Guid workspaceId, HttpContext context, GatewayAuthenticator authenticator,
                GatewaySyntheticCustomer customer, TimeProvider clock, CancellationToken ct) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (!authenticator.Enabled || !customer.Enabled)
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                var headers = context.Request.Headers.Authorization;
                if (headers.Count != 1 || string.IsNullOrEmpty(headers[0]))
                    return Results.StatusCode(StatusCodes.Status401Unauthorized);
                if (headers[0]!.Length > 8200 || !customer.SupportsWorkspace(workspaceId))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                try
                {
                    var now = clock.GetUtcNow();
                    var authorization = await authenticator.AuthenticateAsync(workspaceId, headers[0]!,
                        GatewaySyntheticCustomer.Permission, now, ct);
                    if (authorization is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
                    var audited = await customer.ReadAsync(authorization, now, ct);
                    if (audited is not { Decision.Allowed: true })
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    // Never serialize the unfiltered row. Missing policy, deny and empty projections
                    // fail closed; a successful response exposes only its version and filtered fields.
                    context.Response.Headers[TraceEnvelope.CorrelationHeader] = audited.CorrelationId.ToString("D");
                    if (audited.LineageRoot is Guid root)
                        context.Response.Headers["cg-lineage-root-id"] = root.ToString("D");
                    return Results.Ok(new { policyVersionId = audited.Decision.PolicyVersionId, fields = audited.Decision.Fields });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception)
                {
                    // Do not log request credentials, row data, SQL errors or connection configuration.
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                }
            }).RequireRateLimiting("gateway-access-probe");
        return endpoints;
    }
}

