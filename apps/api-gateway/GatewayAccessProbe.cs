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
        services.AddSingleton(GatewayAuthenticator.FromConfiguration(config));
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
    // Explicit server-side projection: an exact role grants ONLY this probe permission.
    // This is not a general user-configurable role or resource-policy administration API.
    public const string Permission = "gateway:probe";
    public const string ProbeRole = "gateway-probe";
    private readonly string? connectionString;
    private readonly HumanJwtValidator? jwt;
    public bool Enabled => connectionString is not null;

    private GatewayAuthenticator(string? connectionString, HumanJwtValidator? jwt) =>
        (this.connectionString, this.jwt) = (connectionString, jwt);

    public static GatewayAuthenticator FromConfiguration(IConfiguration config)
    {
        var connection = config["ChronicleGate:Auth:Postgres"];
        var issuer = config["ChronicleGate:Auth:JwtIssuer"];
        var audience = config["ChronicleGate:Auth:JwtAudience"];
        var key = config["ChronicleGate:Auth:JwtKeyBase64"];
        if (string.IsNullOrWhiteSpace(connection))
            return new(null, null);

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
                return new(settings.ConnectionString, null); // machine credentials only
            if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience) || string.IsNullOrWhiteSpace(key))
                return new(null, null); // reject incomplete configuration
            var material = Convert.FromBase64String(key);
            try { return new(settings.ConnectionString, new HumanJwtValidator(issuer, audience, material)); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(material); }
        }
        catch (ArgumentException) { return new(null, null); }
        catch (FormatException) { return new(null, null); }
    }

    public async Task<bool> CheckAsync(Guid requestedWorkspace, string authorization,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (connectionString is null || requestedWorkspace == Guid.Empty ||
            string.IsNullOrEmpty(authorization) || authorization.Length > 8200) return false;

        Guid identityId;
        ScopedCredential? credential = null;
        string? secret = null;
        bool human;
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            human = true;
            // A signed, verified claim is the source for the workspace; route is merely a comparison.
            var subject = jwt?.Validate(authorization[7..], now);
            if (subject is null || subject.WorkspaceId != requestedWorkspace) return false;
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
                return false;
            secret = body[37..];
            if (!secret.All(Uri.IsHexDigit)) return false;
            credential = await new TenantCredentialRepository(connectionString, requestedWorkspace)
                .GetAsync(id, cancellationToken);
            if (credential is null) return false;
            identityId = credential.IdentityId;
        }
        else return false;

        await using var repo = new TenantReadRepository(connectionString, requestedWorkspace);
        var snapshot = await repo.GetIdentityAsync(identityId, cancellationToken);
        if (snapshot is null || snapshot.WorkspaceId != requestedWorkspace || snapshot.IdentityId != identityId ||
            !snapshot.IsActive) return false;
        var kind = snapshot.IdentityKind switch
        {
            "human" => IdentityKind.Human,
            "service" => IdentityKind.Service,
            "application" => IdentityKind.Application,
            "agent" => IdentityKind.Agent,
            _ => (IdentityKind?)null
        };
        if (kind is null) return false;
        var identity = new IdentityRecord(snapshot.WorkspaceId, snapshot.IdentityId, kind.Value, snapshot.IsActive);
        if (human)
        {
            if (identity.Kind != IdentityKind.Human) return false;
        }
        else if (credential is null || !credential.Allows(secret, identity, requestedWorkspace, Permission, now))
            return false;

        var roles = await repo.GetAssignedRolesAsync(identityId, cancellationToken);
        return RoleAuthorization.Allows(identity, requestedWorkspace, Permission,
            roles.Where(role => role.WorkspaceId == requestedWorkspace &&
                string.Equals(role.RoleKey, ProbeRole, StringComparison.Ordinal))
            .Select(role => new RoleGrant(role.WorkspaceId, identityId, Permission)));
    }
}
