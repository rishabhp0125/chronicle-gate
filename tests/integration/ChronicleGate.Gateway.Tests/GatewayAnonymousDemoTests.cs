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
}
