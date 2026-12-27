using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChronicleGate.Gateway;
using ChronicleGate.Identity;
using ChronicleGate.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;
using IdentityRecord = ChronicleGate.Identity.IdentitySnapshot;

namespace ChronicleGate.Tests;

public sealed class GatewayAuthTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RealPostgresAndHttpTrustOnlyCurrentTenantIdentityCredentialAndExplicitRole()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await using var migrations = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await migrations.Database.MigrateAsync();

        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var human = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var otherRole = Guid.NewGuid();
        var probeRole = Guid.NewGuid();
        await using var db = new NpgsqlConnection(cs);
        await db.OpenAsync();
        async Task Sql(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, db);
            cmd.Parameters.AddWithValue("a", a);
            cmd.Parameters.AddWithValue("b", b);
            cmd.Parameters.AddWithValue("human", human);
            cmd.Parameters.AddWithValue("agent", agent);
            cmd.Parameters.AddWithValue("other", otherRole);
            cmd.Parameters.AddWithValue("probe", probeRole);
            await cmd.ExecuteNonQueryAsync();
        }
        await Sql("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B');
            INSERT INTO chronicle_gate.identities (workspace_id,identity_id,identity_kind,display_name)
            VALUES (@a,@human,'human','human A'),(@a,@agent,'agent','agent A'),
                   (@b,@human,'human','human B'),(@b,@agent,'agent','agent B');
            INSERT INTO chronicle_gate.roles VALUES (@a,@probe,'gateway-probe'),(@b,@probe,'gateway-probe'),
                (@a,@other,'operator'),(@b,@other,'operator');
            INSERT INTO chronicle_gate.identity_roles VALUES (@a,@human,@probe),(@a,@agent,@probe),
                (@b,@human,@other),(@b,@agent,@other);
            INSERT INTO chronicle_gate.role_permissions VALUES (@a,@probe,'gateway:probe'),(@b,@probe,'gateway:probe'),
                (@a,@probe,'other:read');
            """);

        var aAgent = new IdentityRecord(a, agent, IdentityKind.Agent, true);
        var bAgent = new IdentityRecord(b, agent, IdentityKind.Agent, true);
        var scoped = ScopedCredential.Issue(aAgent, [GatewayAuthenticator.Permission], Now, TimeSpan.FromHours(1));
        var wrongScope = ScopedCredential.Issue(aAgent, ["other:read"], Now, TimeSpan.FromHours(1));
        var expired = ScopedCredential.Issue(aAgent, [GatewayAuthenticator.Permission], Now.AddHours(-2), TimeSpan.FromHours(1));
        var bScoped = ScopedCredential.Issue(bAgent, [GatewayAuthenticator.Permission], Now, TimeSpan.FromHours(1));
        var storeA = new TenantCredentialRepository(cs, a);
        Assert.True(await storeA.StoreAsync(scoped.Credential));
        Assert.True(await storeA.StoreAsync(wrongScope.Credential));
        Assert.True(await storeA.StoreAsync(expired.Credential));
        Assert.True(await new TenantCredentialRepository(cs, b).StoreAsync(bScoped.Credential));

        var signingKey = RandomNumberGenerator.GetBytes(32);
        await using var app = BuildApp(new Dictionary<string, string?>
        {
            ["ChronicleGate:Auth:Postgres"] = cs,
            ["ChronicleGate:Auth:JwtIssuer"] = "chronicle-tests",
            ["ChronicleGate:Auth:JwtAudience"] = "chronicle-gateway",
            ["ChronicleGate:Auth:JwtKeyBase64"] = Convert.ToBase64String(signingKey)
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        string Machine(IssuedCredential issued) => $"ChronicleGate {issued.Credential.CredentialId:D}.{issued.Secret}";
        async Task<HttpStatusCode> Get(Guid workspace, string? auth)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/workspaces/{workspace:D}/access-check");
            if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
            using var result = await client.SendAsync(request);
            if (result.StatusCode == HttpStatusCode.NoContent)
                Assert.Equal("", await result.Content.ReadAsStringAsync());
            return result.StatusCode;
        }
        var validHuman = "Bearer " + Jwt(a, human, signingKey, Now);
        Assert.Equal(HttpStatusCode.NoContent, await Get(a, validHuman));
        var authenticator = app.Services.GetRequiredService<GatewayAuthenticator>();
        var trusted = await authenticator.AuthenticateAsync(a, validHuman, "other:read", Now, default);
        Assert.NotNull(trusted);
        Assert.Equal(a, trusted.Identity.WorkspaceId);
        Assert.Equal(human, trusted.Identity.IdentityId);
        Assert.Equal("other:read", trusted.Permission);
        Assert.Null(await authenticator.AuthenticateAsync(b, validHuman, "other:read", Now, default));
        Assert.Null(await authenticator.AuthenticateAsync(a, Machine(scoped), "other:read", Now, default));
        Assert.NotNull(await authenticator.AuthenticateAsync(a, Machine(wrongScope), "other:read", Now, default));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(b, validHuman));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(b, "Bearer " + Jwt(b, human, signingKey, Now)));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(a, "Bearer " + Jwt(a, human, RandomNumberGenerator.GetBytes(32), Now)));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(a, "Bearer " + Jwt(a, human, signingKey, Now.AddHours(-1))));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(a, "Bearer " + Jwt(a, agent, signingKey, Now)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(a, null));
        Assert.Equal(HttpStatusCode.NoContent, await Get(a, Machine(scoped)));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(b, Machine(scoped)));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(b, Machine(bScoped)));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(a, Machine(wrongScope)));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(a, Machine(expired)));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(a, $"ChronicleGate {scoped.Credential.CredentialId:D}.{wrongScope.Secret}"));
        // Removing only the local permission revokes access immediately while role names,
        // assignments, the other workspace's exact grant and the credential are unchanged.
        await Sql("DELETE FROM chronicle_gate.role_permissions WHERE workspace_id=@a AND role_id=@probe AND permission='gateway:probe'");
        Assert.Equal(HttpStatusCode.Forbidden, await Get(a, validHuman));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(a, Machine(scoped)));
        Assert.NotNull(await authenticator.AuthenticateAsync(a, validHuman, "other:read", Now, default));
        await Sql("INSERT INTO chronicle_gate.role_permissions VALUES (@a,@probe,'gateway:probe')");
        Assert.Equal(HttpStatusCode.NoContent, await Get(a, validHuman));
        Assert.True(await storeA.RevokeAsync(scoped.Credential.CredentialId));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(a, Machine(scoped)));
        await Sql("UPDATE chronicle_gate.identities SET is_active=false WHERE workspace_id=@a AND identity_id=@human");
        Assert.Equal(HttpStatusCode.Forbidden, await Get(a, validHuman));
        await Sql("""
            UPDATE chronicle_gate.identities SET is_active=true WHERE workspace_id=@a AND identity_id=@human;
            DELETE FROM chronicle_gate.identity_roles WHERE workspace_id=@a AND identity_id=@human;
            """);
        Assert.Equal(HttpStatusCode.Forbidden, await Get(a, validHuman));
    }

    [Fact]
    public async Task NoDatabaseConfigurationDisablesProbe()
    {
        await using var app = BuildApp(new Dictionary<string, string?>
        {
            ["ChronicleGate:Auth:Postgres"] = null,
            ["ChronicleGate:Auth:JwtIssuer"] = null,
            ["ChronicleGate:Auth:JwtAudience"] = null,
            ["ChronicleGate:Auth:JwtKeyBase64"] = null
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var result = await client.GetAsync($"/api/workspaces/{Guid.NewGuid():D}/access-check");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
    }

    private static WebApplication BuildApp(Dictionary<string, string?> data)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(data);
        builder.Services.AddGatewayAccessProbe(builder.Configuration);
        builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(new FixedClock()));
        var app = builder.Build();
        app.UseRateLimiter();
        app.MapGatewayAccessProbe();
        return app;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static string Jwt(Guid workspace, Guid identity, byte[] key, DateTimeOffset issuedAt)
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = Encode(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"at+jwt\"}"));
        var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = "chronicle-tests", aud = "chronicle-gateway", sub = identity.ToString("D"),
            workspace_id = workspace.ToString("D"), iat = issuedAt.ToUnixTimeSeconds(),
            nbf = issuedAt.ToUnixTimeSeconds(), exp = issuedAt.AddMinutes(10).ToUnixTimeSeconds(),
            role = "gateway-probe", scope = "gateway:probe"
        }));
        var input = $"{header}.{payload}";
        return $"{input}.{Encode(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(input)))}";
    }
}
