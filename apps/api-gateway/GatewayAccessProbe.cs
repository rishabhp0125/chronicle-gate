using System.Threading.RateLimiting;
using ChronicleGate.Identity;
using ChronicleGate.Persistence;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;
using IdentityRecord = ChronicleGate.Identity.IdentitySnapshot;

namespace ChronicleGate.Gateway;

// Narrow gateway authentication/RBAC probe, not a policy-authorized resource endpoint.
public static class GatewayAccessProbe
{
    private const string Limiter = "gateway-access-probe";

    public static IServiceCollection AddGatewayAccessProbe(this IServiceCollection services, IConfiguration config)
    {
        var sessions = GatewayDemoSessions.FromConfiguration(config);
        services.AddSingleton(sessions);
        services.AddSingleton(GatewayAuthenticator.FromConfiguration(config, sessions));
        services.AddSingleton(TimeProvider.System);
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddFixedWindowLimiter(Limiter, limiter =>
            {
                limiter.PermitLimit = 120;
                limiter.Window = TimeSpan.FromMinutes(1);
                limiter.QueueLimit = 0;
            });
        });
        return services;
    }

    public static IEndpointRouteBuilder MapGatewayAccessProbe(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/workspaces/{workspaceId:guid}/access-check",
            async (Guid workspaceId, HttpContext context, GatewayAuthenticator authenticator,
                TimeProvider clock, CancellationToken cancellationToken) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (!authenticator.Enabled)
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                var headers = context.Request.Headers.Authorization;
                if (headers.Count != 1 || string.IsNullOrEmpty(headers[0]))
                    return Results.StatusCode(StatusCodes.Status401Unauthorized);
                if (headers[0]!.Length > 8200 || workspaceId == Guid.Empty)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                try
                {
                    var accepted = await authenticator.CheckAsync(workspaceId, headers[0]!,
                        clock.GetUtcNow(), cancellationToken);
                    return Results.StatusCode(accepted ? StatusCodes.Status204NoContent : StatusCodes.Status403Forbidden);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Fail closed. Do not log any token, exception detail, SQL data or connection string.
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                }
            }).RequireRateLimiting(Limiter);
        return endpoints;
    }
}

public sealed class GatewayAuthenticator
{
    // The probe requests this exact permission; grants are read from the tenant's persisted role assignments.
    public const string Permission = "gateway:probe";
    public const string ProbeRole = "gateway-probe";
    private readonly string? connectionString;
    private readonly HumanJwtValidator? jwt;
    private readonly GatewayDemoSessions sessions;
    public bool Enabled => connectionString is not null;

    private GatewayAuthenticator(string? connectionString, HumanJwtValidator? jwt, GatewayDemoSessions sessions) =>
        (this.connectionString, this.jwt, this.sessions) = (connectionString, jwt, sessions);

    public static GatewayAuthenticator FromConfiguration(IConfiguration config) =>
        FromConfiguration(config, GatewayDemoSessions.FromConfiguration(config));

    internal static GatewayAuthenticator FromConfiguration(IConfiguration config, GatewayDemoSessions sessions)
    {
        var connection = config["ChronicleGate:Auth:Postgres"];
        var issuer = config["ChronicleGate:Auth:JwtIssuer"];
        var audience = config["ChronicleGate:Auth:JwtAudience"];
        var key = config["ChronicleGate:Auth:JwtKeyBase64"];
        if (string.IsNullOrWhiteSpace(connection) || sessions.Required && !sessions.Enabled)
            return new(null, null, sessions);

        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connection)
            {
                Timeout = 5,
                CommandTimeout = 5,
                MaxPoolSize = 10,
                IncludeErrorDetail = false
            };
            if (string.IsNullOrWhiteSpace(issuer) && string.IsNullOrWhiteSpace(audience) && string.IsNullOrWhiteSpace(key))
                return new(settings.ConnectionString, null, sessions); // machine credentials only
            if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience) || string.IsNullOrWhiteSpace(key))
                return new(null, null, sessions); // reject incomplete configuration
            var material = Convert.FromBase64String(key);
            try { return new(settings.ConnectionString, new HumanJwtValidator(issuer, audience, material), sessions); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(material); }
        }
        catch (ArgumentException) { return new(null, null, sessions); }
        catch (FormatException) { return new(null, null, sessions); }
    }

    public async Task<bool> CheckAsync(Guid requestedWorkspace, string authorization,
        DateTimeOffset now, CancellationToken cancellationToken) =>
        await AuthenticateAsync(requestedWorkspace, authorization, Permission, now, cancellationToken) is not null;

    // Establish a request-bound trusted identity for one explicit permission. Do not reuse across
    // requests: active state, credential validity and persisted grants may change at any time.
    public async Task<AuthenticatedGatewayIdentity?> AuthenticateAsync(Guid requestedWorkspace, string authorization,
        string requiredPermission, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (connectionString is null || requestedWorkspace == Guid.Empty ||
            string.IsNullOrEmpty(authorization) || authorization.Length > 8200 ||
            string.IsNullOrWhiteSpace(requiredPermission) || requiredPermission.Length > 64) return null;

        Guid identityId;
        Guid? sessionId = null;
        ScopedCredential? credential = null;
        string? secret = null;
        bool human;
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            human = true;
            // A signed, verified claim is the source for the workspace; route is merely a comparison.
            var subject = jwt?.Validate(authorization[7..], now);
            if (subject is null || subject.WorkspaceId != requestedWorkspace ||
                !await sessions.AcceptsAsync(subject, now, cancellationToken)) return null;
            sessionId = subject.SessionId;
            identityId = subject.IdentityId;
        }
        else if (authorization.StartsWith("ChronicleGate ", StringComparison.OrdinalIgnoreCase))
        {
            human = false;
            // The route is an untrusted candidate ONLY for credential discovery. The query exposes
            // nothing and no resource data may be queried until proof of possession succeeds.
            var body = authorization[14..];
            if (body.Length != 101 || body[36] != '.' ||
                !Guid.TryParseExact(body[..36], "D", out var id) || id == Guid.Empty)
                return null;
            secret = body[37..];
            if (!secret.All(Uri.IsHexDigit)) return null;
            credential = await new TenantCredentialRepository(connectionString, requestedWorkspace)
                .GetAsync(id, cancellationToken);
            if (credential is null) return null;
            identityId = credential.IdentityId;
        }
        else return null;

        await using var repo = new TenantReadRepository(connectionString, requestedWorkspace);
        var snapshot = await repo.GetIdentityAsync(identityId, cancellationToken);
        if (snapshot is null || snapshot.WorkspaceId != requestedWorkspace || snapshot.IdentityId != identityId ||
            !snapshot.IsActive) return null;
        var kind = snapshot.IdentityKind switch
        {
            "human" => IdentityKind.Human,
            "service" => IdentityKind.Service,
            "application" => IdentityKind.Application,
            "agent" => IdentityKind.Agent,
            _ => (IdentityKind?)null
        };
        if (kind is null) return null;
        var identity = new IdentityRecord(snapshot.WorkspaceId, snapshot.IdentityId, kind.Value, snapshot.IsActive);
        if (human)
        {
            if (identity.Kind != IdentityKind.Human) return null;
        }
        else if (credential is null || !credential.Allows(secret, identity, requestedWorkspace, requiredPermission, now))
            return null;

        var grants = await repo.GetAssignedPermissionsAsync(identityId, cancellationToken);
        if (!RoleAuthorization.Allows(identity, requestedWorkspace, requiredPermission,
            grants.Select(grant => new RoleGrant(grant.WorkspaceId, grant.IdentityId, grant.Permission))))
            return null;
        return new AuthenticatedGatewayIdentity(identity, requiredPermission, credential?.CredentialId, sessionId);
    }
}

// Can be issued only by trusted server code after live credential and permission verification.
public sealed class AuthenticatedGatewayIdentity
{
    internal AuthenticatedGatewayIdentity(IdentityRecord identity, string permission, Guid? machineCredentialId, Guid? humanSessionId) =>
        (Identity, Permission, MachineCredentialId, HumanSessionId) = (identity, permission, machineCredentialId, humanSessionId);

    public IdentityRecord Identity { get; }
    public string Permission { get; }
    internal Guid? MachineCredentialId { get; }
    internal Guid? HumanSessionId { get; }
}

