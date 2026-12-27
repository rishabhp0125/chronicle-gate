using ChronicleGate.Persistence;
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
    private readonly Guid workspaceId, policyId, ownerId;
    public bool Enabled => connectionString is not null;

    private GatewaySyntheticCustomer(string? connectionString, Guid workspaceId, Guid policyId, Guid ownerId) =>
        (this.connectionString, this.workspaceId, this.policyId, this.ownerId) =
            (connectionString, workspaceId, policyId, ownerId);

    public static GatewaySyntheticCustomer FromConfiguration(IConfiguration config)
    {
        var connection = config["ChronicleGate:Auth:Postgres"];
        // Policy selection, synthetic record ownership and purpose are exclusively server-controlled.
        if (string.IsNullOrWhiteSpace(connection) ||
            !bool.TryParse(config["ChronicleGate:Demo:EnableSyntheticCustomer"], out bool enabled) || !enabled ||
            !Guid.TryParse(config["ChronicleGate:Demo:WorkspaceId"], out var workspace) || workspace == Guid.Empty ||
            !Guid.TryParse(config["ChronicleGate:Demo:CustomerPolicyId"], out var policy) || policy == Guid.Empty ||
            !Guid.TryParse(config["ChronicleGate:Demo:CustomerOwnerId"], out var owner) || owner == Guid.Empty)
            return new(null, default, default, default);

        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connection)
            {
                Timeout = 5, CommandTimeout = 5, MaxPoolSize = 10, IncludeErrorDetail = false
            };
            return new(settings.ConnectionString, workspace, policy, owner);
        }
        catch (ArgumentException) { return new(null, default, default, default); }
    }

    public bool SupportsWorkspace(Guid candidate) => Enabled && candidate == workspaceId;

    public async Task<PolicyDecision?> ReadAsync(AuthenticatedGatewayIdentity authorization, CancellationToken ct)
    {
        // An identity authorized for any other route cannot be reused here.
        var identity = authorization.Identity;
        if (connectionString is null || identity.WorkspaceId != workspaceId ||
            !identity.IsActive || authorization.Permission != Permission)
            return null;
        await using var tenant = new TenantReadRepository(connectionString, workspaceId);
        var current = await tenant.GetIdentityAsync(identity.IdentityId, ct);
        if (current is null || !current.IsActive) return null;
        var roles = await tenant.GetAssignedRolesAsync(identity.IdentityId, ct);
        var grants = await tenant.GetAssignedPermissionsAsync(identity.IdentityId, ct);
        if (!grants.Any(x => x.WorkspaceId == workspaceId && x.IdentityId == identity.IdentityId &&
            x.Permission == Permission)) return null;

        var policy = await new PolicyRepository(connectionString, workspaceId, identity.IdentityId)
            .GetActiveAsync(policyId, ct);
        var context = new TrustedPolicyContext(workspaceId, identity.IdentityId, current.IsActive,
            Resource, "read", Purpose, roles.Select(x => x.RoleKey).ToArray());
        var row = new TrustedPolicyRow(workspaceId, ownerId, Resource,
            new Dictionary<string, string?>
            {
                ["name"] = "Synthetic Customer",
                ["email"] = "synthetic@example.invalid",
                ["internal-note"] = "SYNTHETIC-ONLY"
            });
        return PolicyEvaluator.Evaluate(policy, context, row);
    }
}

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
                    var authorization = await authenticator.AuthenticateAsync(workspaceId, headers[0]!,
                        GatewaySyntheticCustomer.Permission, clock.GetUtcNow(), ct);
                    if (authorization is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
                    var decision = await customer.ReadAsync(authorization, ct);
                    if (decision is not { Allowed: true })
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    // Never serialize the unfiltered row. Missing policy, deny and empty projections
                    // fail closed; a successful response exposes only its version and filtered fields.
                    return Results.Ok(new { policyVersionId = decision.PolicyVersionId, fields = decision.Fields });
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
