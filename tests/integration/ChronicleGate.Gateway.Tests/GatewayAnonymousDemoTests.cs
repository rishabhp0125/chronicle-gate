using System.Net;
using System.Text.Json;
using ChronicleGate.DemoSessions;
using ChronicleGate.Gateway;
using ChronicleGate.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class GatewayAnonymousDemoTests
{
    private const string Path = "/api/demo/anonymous/session";
    private static WebApplication Build(string? cs)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["ChronicleGate:Demo:EnableAnonymousSessions"] = cs is null ? "false" : "true",
            ["ChronicleGate:Demo:AnonymousPostgres"] = cs,
            ["ChronicleGate:Auth:Postgres"] = cs
        });
        builder.Services.AddGatewayAccessProbe(builder.Configuration);
        builder.Services.AddGatewayAnonymousDemo(builder.Configuration);
        var app = builder.Build();
        app.UseRateLimiter();
        app.MapGatewayAccessProbe();
        app.MapGatewayAnonymousDemo();
        return app;
    }

    [Fact]
    public async Task DisabledByDefault()
    {
        await using var app = Build(null);
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://localhost");
        using var response = await client.PostAsync(Path,null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task HttpsLifecycleCannotGrantOperatorAuthorityAndCapsAdmission()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await using var tenant = new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync();
        await using var demo = new DemoSessionMigrationContext(DemoSessionMigrationContext.CreateOptions(cs));
        await demo.Database.MigrateAsync();
        await using var app = Build(cs);
        await app.StartAsync();
        using var insecureClient = app.GetTestClient();
        insecureClient.BaseAddress = new Uri("http://localhost");
        using var denied = await insecureClient.PostAsync(Path,null);
        Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://localhost");
        using var body = await client.PostAsync(Path,new StringContent("{}"));
        Assert.Equal(HttpStatusCode.BadRequest,body.StatusCode);
        using var issue = await client.PostAsync(Path,null);
        Assert.Equal(HttpStatusCode.Created,issue.StatusCode);
        Assert.True(issue.Headers.CacheControl?.NoStore);
        using var payload = JsonDocument.Parse(await issue.Content.ReadAsStringAsync());
        var id = payload.RootElement.GetProperty("sessionId").GetGuid();
        var workspace = payload.RootElement.GetProperty("workspaceId").GetGuid();
        var secret = payload.RootElement.GetProperty("secret").GetString();
        Assert.Equal(64,secret!.Length);
        var auth = $"ChronicleGateAnonymous {id:D}.{secret}";
        async Task<HttpResponseMessage> Send(HttpMethod method,string path,string proof)
        {
            using var request = new HttpRequestMessage(method,path);
            request.Headers.TryAddWithoutValidation("Authorization",proof);
            return await client.SendAsync(request);
        }
        using var read = await Send(HttpMethod.Get,Path,auth);
        Assert.Equal(HttpStatusCode.OK,read.StatusCode);
        using var scope = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal(workspace,scope.RootElement.GetProperty("workspaceId").GetGuid());
        Assert.False(scope.RootElement.TryGetProperty("secret",out _));
        using var wrong = await Send(HttpMethod.Get,Path,$"ChronicleGateAnonymous {Guid.NewGuid():D}.{secret}");
        Assert.Equal(HttpStatusCode.Forbidden,wrong.StatusCode);
        using var malformed = await Send(HttpMethod.Get,Path,"ChronicleGateAnonymous invalid");
        Assert.Equal(HttpStatusCode.Unauthorized,malformed.StatusCode);
        using var op = await Send(HttpMethod.Get,$"/api/workspaces/{workspace:D}/access-check",auth);
        Assert.Equal(HttpStatusCode.Forbidden,op.StatusCode);
        using var revoke = await Send(HttpMethod.Post,Path+"/revoke",auth);
        Assert.Equal(HttpStatusCode.NoContent,revoke.StatusCode);
        using var revoked = await Send(HttpMethod.Get,Path,auth);
        Assert.Equal(HttpStatusCode.Forbidden,revoked.StatusCode);
        for (var i=0;i<3;i++)
        {
            using var admitted = await client.PostAsync(Path,null);
            Assert.Equal(HttpStatusCode.Created,admitted.StatusCode);
        }
        using var capped = await client.PostAsync(Path,null);
        Assert.Equal(HttpStatusCode.TooManyRequests,capped.StatusCode);
        await using var db = new NpgsqlConnection(cs);
        await db.OpenAsync();
        await using var count = new NpgsqlCommand("SELECT count(*) FROM chronicle_gate.identity_roles",db);
        Assert.Equal(0L,(long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task AllSixScenariosAreRegisteredAndConsumeOnlyVerifiedSessionActions()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await using var tenant = new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync();
        await using var demo = new DemoSessionMigrationContext(DemoSessionMigrationContext.CreateOptions(cs));
        await demo.Database.MigrateAsync();
        await using var app = Build(cs);
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://localhost");
        using var issue = await client.PostAsync(Path,null);
        Assert.Equal(HttpStatusCode.Created,issue.StatusCode);
        using var payload = JsonDocument.Parse(await issue.Content.ReadAsStringAsync());
        var id = payload.RootElement.GetProperty("sessionId").GetGuid();
        var secret = payload.RootElement.GetProperty("secret").GetString();
        var proof = $"ChronicleGateAnonymous {id:D}.{secret}";
        const string route = "/api/demo/anonymous/scenarios/";
        using var other = await client.PostAsync(Path,null);
        Assert.Equal(HttpStatusCode.Created,other.StatusCode);
        using var second = JsonDocument.Parse(await other.Content.ReadAsStringAsync());
        var otherId = second.RootElement.GetProperty("sessionId").GetGuid();
        Assert.NotEqual(payload.RootElement.GetProperty("workspaceId").GetGuid(),second.RootElement.GetProperty("workspaceId").GetGuid());
        async Task<HttpResponseMessage> Run(string slug, string auth, HttpContent? content = null, string? header = null, string? value = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,route+slug);
            request.Headers.TryAddWithoutValidation("Authorization",auth);
            request.Content=content;
            if (header is not null) request.Headers.TryAddWithoutValidation(header,value);
            return await client.SendAsync(request);
        }
        using var unknown = await Run("arbitrary",proof);
        Assert.Equal(HttpStatusCode.NotFound,unknown.StatusCode);
        using var wrong = await Run("duplicate-order",$"ChronicleGateAnonymous {Guid.NewGuid():D}.{secret}");
        Assert.Equal(HttpStatusCode.Forbidden,wrong.StatusCode);
        using var foreign = await Run("payment-outage",$"ChronicleGateAnonymous {otherId:D}.{secret}");
        Assert.Equal(HttpStatusCode.Forbidden,foreign.StatusCode);
        using var crossSite = await Run("duplicate-order",proof,header:"Sec-Fetch-Site",value:"cross-site");
        Assert.Equal(HttpStatusCode.BadRequest,crossSite.StatusCode);
        using var cookie = await Run("payment-outage",proof,header:"Cookie",value:"untrusted=1");
        Assert.Equal(HttpStatusCode.BadRequest,cookie.StatusCode);
        using var query = await Run("duplicate-order?workspace=untrusted",proof);
        Assert.Equal(HttpStatusCode.BadRequest,query.StatusCode);
        using var body = await Run("payment-outage",proof,new StringContent("{}"));
        Assert.Equal(HttpStatusCode.BadRequest,body.StatusCode);
        var savedIds = new List<Guid>();
        var traceIds = new HashSet<string>();
        var correlationIds = new HashSet<Guid>();
        const string spoofedTrace = "11111111111111111111111111111111";
        foreach (var slug in new[]{"agent-over-permission","sensitive-field-exposure","cross-tenant-attempt","policy-regression","duplicate-order","payment-outage"})
        {
            using var response = await Run(slug,proof,header:"traceparent",value:$"00-{spoofedTrace}-2222222222222222-01");
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var json = await response.Content.ReadAsStringAsync();
            using var outcome = JsonDocument.Parse(json);
            Assert.True(outcome.RootElement.GetProperty("passed").GetBoolean());
            Assert.True(outcome.RootElement.GetProperty("checks").GetArrayLength()>0);
            var runId = outcome.RootElement.GetProperty("runId").GetGuid();
            Assert.NotEqual(Guid.Empty,runId);
            savedIds.Add(runId);
            var trace=outcome.RootElement.GetProperty("executionTrace");
            Assert.Equal("observed-in-process",trace.GetProperty("evidence").GetString());
            var traceId=trace.GetProperty("traceId").GetString()!;
            Assert.Matches("^[0-9a-f]{32}$",traceId);
            Assert.NotEqual(spoofedTrace,traceId);
            Assert.True(traceIds.Add(traceId));
            Assert.True(correlationIds.Add(trace.GetProperty("correlationId").GetGuid()));
            var spans=trace.GetProperty("spans");
            Assert.Equal(2,spans.GetArrayLength());
            var root=spans[0];
            var fixture=spans[1];
            Assert.Equal("registered-scenario",root.GetProperty("name").GetString());
            Assert.Equal(slug is "duplicate-order" or "payment-outage" ? "order-fixture" : "policy-fixture",
                fixture.GetProperty("name").GetString());
            Assert.Equal(JsonValueKind.Null,root.GetProperty("parentSpanId").ValueKind);
            Assert.Equal(JsonValueKind.Null,root.GetProperty("causationId").ValueKind);
            var rootSpan=root.GetProperty("spanId").GetString()!;
            var childSpan=fixture.GetProperty("spanId").GetString()!;
            Assert.Matches("^[0-9a-f]{16}$",rootSpan);
            Assert.Matches("^[0-9a-f]{16}$",childSpan);
            Assert.NotEqual(rootSpan,childSpan);
            Assert.Equal(rootSpan,fixture.GetProperty("parentSpanId").GetString());
            Assert.Equal(root.GetProperty("eventId").GetGuid(),fixture.GetProperty("causationId").GetGuid());
            Assert.NotEqual(root.GetProperty("eventId").GetGuid(),fixture.GetProperty("eventId").GetGuid());
            Assert.InRange(fixture.GetProperty("elapsedMicroseconds").GetInt64(),0L,
                root.GetProperty("elapsedMicroseconds").GetInt64());
            using var saved = await ReadRun(runId,proof);
            Assert.Equal(HttpStatusCode.OK,saved.StatusCode);
            Assert.True(saved.Headers.CacheControl?.NoStore);
            Assert.Equal(json,await saved.Content.ReadAsStringAsync());
            if (slug is "duplicate-order" or "payment-outage")
            {
                Assert.Equal(slug,outcome.RootElement.GetProperty("scenario").GetString());
                Assert.Equal("synthetic-fixture",outcome.RootElement.GetProperty("evidence").GetString());
                Assert.True(outcome.RootElement.GetProperty("observations").GetArrayLength()>0);
            }
            Assert.DoesNotContain("fictional@example.invalid",json);
            Assert.DoesNotContain("FICTIONAL-RESTRICTED",json);
            Assert.DoesNotContain(secret!,json);
        }
        async Task<HttpResponseMessage> ReadRun(Guid runId,string auth)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,$"/api/demo/anonymous/runs/{runId:D}");
            request.Headers.TryAddWithoutValidation("Authorization",auth);
            return await client.SendAsync(request);
        }
        var otherProof = $"ChronicleGateAnonymous {otherId:D}.{second.RootElement.GetProperty("secret").GetString()}";
        using var foreignRead = await ReadRun(savedIds[0],otherProof);
        Assert.Equal(HttpStatusCode.NotFound,foreignRead.StatusCode);
        using var missing = await ReadRun(Guid.NewGuid(),otherProof);
        Assert.Equal(foreignRead.StatusCode,missing.StatusCode);
        using var badRead = await ReadRun(savedIds[0],$"ChronicleGateAnonymous {otherId:D}.{secret}");
        Assert.Equal(HttpStatusCode.Forbidden,badRead.StatusCode);
        await using var db = new NpgsqlConnection(cs);
        await db.OpenAsync();
        await using var stored = new NpgsqlCommand("SELECT count(*) FROM chronicle_gate.anonymous_scenario_runs WHERE session_id=@id",db);
        stored.Parameters.AddWithValue("id",id);
        Assert.Equal(6L,(long)(await stored.ExecuteScalarAsync())!);
        await using var count = new NpgsqlCommand("SELECT used_actions FROM chronicle_gate.anonymous_demo_sessions WHERE session_id=@id",db);
        count.Parameters.AddWithValue("id",id);
        Assert.Equal(6,(int)(await count.ExecuteScalarAsync())!);
        count.Parameters["id"].Value = otherId;
        Assert.Equal(0,(int)(await count.ExecuteScalarAsync())!);
        await using var cap = new NpgsqlCommand("UPDATE chronicle_gate.anonymous_demo_sessions SET used_actions=32 WHERE session_id=@id",db);
        cap.Parameters.AddWithValue("id",id);
        await cap.ExecuteNonQueryAsync();
        using var denied = await Run("payment-outage",proof);
        Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
        using var revocation = new HttpRequestMessage(HttpMethod.Post,Path+"/revoke");
        revocation.Headers.TryAddWithoutValidation("Authorization",proof);
        using var revoked = await client.SendAsync(revocation);
        Assert.Equal(HttpStatusCode.NoContent,revoked.StatusCode);
        using var after = await Run("duplicate-order",proof);
        Assert.Equal(HttpStatusCode.Forbidden,after.StatusCode);
        using var afterRead = await ReadRun(savedIds[0],proof);
        Assert.Equal(HttpStatusCode.Forbidden,afterRead.StatusCode);
    }
}
