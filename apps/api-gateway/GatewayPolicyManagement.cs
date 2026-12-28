using System.Text.Json;
using ChronicleGate.Identity;
using ChronicleGate.Policy;
using ChronicleGate.PolicyStore;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

namespace ChronicleGate.Gateway;

/// <summary>Explicitly enabled management of ONE registered fictional customer policy only.</summary>
public sealed class GatewayPolicyManagement
{
    public const string Permission = "demo:policy:manage";
    private const int MaxBody = 32768;
    private readonly string? connectionString;
    private readonly Guid workspaceId, policyId, ownerId;
    private GatewayPolicyManagement(string? connectionString, Guid workspaceId, Guid policyId, Guid ownerId) =>
        (this.connectionString, this.workspaceId, this.policyId, this.ownerId) =
            (connectionString, workspaceId, policyId, ownerId);

    public bool Enabled => connectionString is not null;

    public static GatewayPolicyManagement FromConfiguration(IConfiguration config)
    {
        if (!GatewaySyntheticCustomer.FromConfiguration(config).Enabled ||
            !bool.TryParse(config["ChronicleGate:Demo:EnablePolicyManagement"], out var enabled) || !enabled ||
            !Guid.TryParse(config["ChronicleGate:Demo:WorkspaceId"], out var workspace) ||
            !Guid.TryParse(config["ChronicleGate:Demo:CustomerPolicyId"], out var policy) ||
            !Guid.TryParse(config["ChronicleGate:Demo:CustomerOwnerId"], out var owner))
            return new(null, default, default, default);

        try
        {
            var settings = new NpgsqlConnectionStringBuilder(config["ChronicleGate:Auth:Postgres"]!)
            {
                Timeout = 5, CommandTimeout = 5, MaxPoolSize = 10, IncludeErrorDetail = false
            };
            return new(settings.ConnectionString, workspace, policy, owner);
        }
        catch (ArgumentException) { return new(null, default, default, default); }
    }

    internal async Task<IResult> HandleAsync(string operation, Guid requestedWorkspace, HttpContext context,
        GatewayAuthenticator authenticator, TimeProvider clock, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Enabled || !authenticator.Enabled)
            return Results.StatusCode(503);
        var auth = context.Request.Headers.Authorization;
        if (auth.Count != 1 || string.IsNullOrEmpty(auth[0]))
            return Results.StatusCode(401);
        if (requestedWorkspace != workspaceId || auth[0]!.Length > 8200 ||
            !auth[0]!.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(403);
        try
        {
            var authorization = await authenticator.AuthenticateAsync(workspaceId, auth[0]!, Permission,
                clock.GetUtcNow(), ct);
            if (authorization is null || authorization.Identity.Kind != IdentityKind.Human)
                return Results.StatusCode(403);
            if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
            if (context.Request.ContentLength is > MaxBody) return Results.StatusCode(413);
            var buffer = new byte[MaxBody + 1];
            int size = 0;
            while (size < buffer.Length)
            {
                var read = await context.Request.Body.ReadAsync(buffer.AsMemory(size), ct);
                if (read == 0) break;
                size += read;
            }
            if (size > MaxBody) return Results.StatusCode(413);
            using var payload = JsonDocument.Parse(buffer.AsMemory(0, size), new JsonDocumentOptions { MaxDepth = 8 });
            var input = payload.RootElement;
            var store = new PolicyRepository(connectionString!, workspaceId, authorization.Identity.IdentityId, Permission,
                authorization.HumanSessionId, authorization.HumanSessionId is not null ? clock.GetUtcNow() : null);
            switch (operation)
            {
                case "drafts":
                    RequireKeys(input, "rules");
                    var items = input.GetProperty("rules");
                    if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 32)
                        return Results.StatusCode(400);
                    var version = new PolicyVersion(workspaceId, policyId, Guid.NewGuid(), items.EnumerateArray().Select(ParseRule));
                    await store.SaveDraftAsync(version, ct);
                    return Results.Json(new { versionId = version.VersionId }, statusCode: 201);
                case "simulate":
                    RequireKeys(input, "versionId");
                    var candidate = GetId(input, "versionId");
                    var review = await store.ReviewAsync(policyId, candidate, Cases(), ct);
                    return Results.Ok(review);
                case "activate":
                    RequireKeys(input, "reviewId");
                    return Results.StatusCode(await store.ActivateAsync(policyId, GetId(input, "reviewId"), ct) ? 204 : 409);
                default:
                    return Results.StatusCode(404);
            }
        }
        catch (UnauthorizedAccessException) { return Results.StatusCode(403); }
        catch (JsonException) { return Results.StatusCode(400); }
        catch (ArgumentException) { return Results.StatusCode(400); }
        catch (InvalidOperationException e) when (e.Message is "Policy unavailable." or "Version unavailable.")
        { return Results.StatusCode(409); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Results.StatusCode(503); }
    }

    // No workspace, resource, action, purpose, row, active version, role claims or simulation
    // data are accepted from the client. Role strings here are limited rule selectors, not identity claims.
    private static PolicyRule ParseRule(JsonElement input)
    {
        RequireKeys(input, "effect", "role", "scope", "fields", "maskedFields");
        var effect = GetString(input, "effect") switch
        {
            "allow" => RuleEffect.Allow, "deny" => RuleEffect.Deny, _ => throw new ArgumentException()
        };
        var role = input.GetProperty("role") is { ValueKind: JsonValueKind.Null } ? null : GetString(input, "role");
        if (role is not (null or "reader" or "policy-admin")) throw new ArgumentException();
        var scope = GetString(input, "scope") switch
        {
            "workspace" => RowScope.Workspace, "actor-owned" => RowScope.ActorOwned, _ => throw new ArgumentException()
        };
        return new PolicyRule(Guid.NewGuid(), effect, "customer", "read", role, "support", scope,
            FieldNames(input, "fields"), FieldNames(input, "maskedFields"));
    }

    private static string[] FieldNames(JsonElement input, string name)
    {
        var value = input.GetProperty(name);
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 2) throw new ArgumentException();
        return value.EnumerateArray().Select(x =>
            x.ValueKind == JsonValueKind.String && x.GetString() is ("name" or "email")
                ? x.GetString()! : throw new ArgumentException()).ToArray();
    }

    private static string GetString(JsonElement input, string name)
    {
        var item = input.GetProperty(name);
        if (item.ValueKind != JsonValueKind.String) throw new ArgumentException();
        return item.GetString()!;
    }

    private static Guid GetId(JsonElement input, string name) =>
        Guid.TryParseExact(GetString(input, name), "D", out var id) && id != Guid.Empty
            ? id : throw new ArgumentException();

    private static void RequireKeys(JsonElement input, params string[] keys)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in input.EnumerateObject())
            if (!keys.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw new ArgumentException();
        if (seen.Count != keys.Length) throw new ArgumentException();
    }

    // All combinations of approved selectors, ownership and active status, plus wrong
    // purpose and resource sentinels. No live identities or customer records are read.
    private IEnumerable<PolicySimulationCase> Cases()
    {
        var other = Guid.NewGuid();
        var row = new TrustedPolicyRow(workspaceId, ownerId, "customer", new Dictionary<string, string?>
        {
            ["name"] = "Synthetic Customer", ["email"] = "synthetic@example.invalid", ["internal-note"] = "SYNTHETIC-ONLY"
        });
        string[][] roles = [[], ["reader"], ["policy-admin"], ["reader", "policy-admin"]];
        foreach (var roleSet in roles)
            foreach (var actor in new[] { ownerId, other })
                foreach (var active in new[] { true, false })
                    yield return new(new TrustedPolicyContext(workspaceId, actor, active, "customer", "read", "support", roleSet), row);
        yield return new(new TrustedPolicyContext(workspaceId, ownerId, true, "customer", "read", "other", ["reader", "policy-admin"]), row);
        yield return new(new TrustedPolicyContext(workspaceId, ownerId, true, "other", "read", "support", ["reader", "policy-admin"]), row);
    }
}

public static class GatewayPolicyManagementEndpoints
{
    public static IServiceCollection AddGatewayPolicyManagement(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(GatewayPolicyManagement.FromConfiguration(config));
        return services;
    }

    public static IEndpointRouteBuilder MapGatewayPolicyManagement(this IEndpointRouteBuilder endpoints)
    {
        foreach (var operation in new[] { "drafts", "simulate", "activate" })
            endpoints.MapPost("/api/workspaces/{workspaceId:guid}/demo/policy/" + operation,
                (Guid workspaceId, HttpContext context, GatewayAuthenticator auth,
                    GatewayPolicyManagement policy, TimeProvider clock, CancellationToken ct) =>
                    policy.HandleAsync(operation, workspaceId, context, auth, clock, ct))
                .RequireRateLimiting("gateway-access-probe");
        return endpoints;
    }
}

