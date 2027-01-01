using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChronicleGate.Demo.Commerce;
using ChronicleGate.Gateway;
using ChronicleGate.Identity;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using ChronicleGate.Replay;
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

public sealed class GatewayOrderReplayTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
    private const string Permission = "demo:order:replay";

    [Fact]
    public async Task RegisteredReplayAndFaultAreAuthorizedBoundedRedactedAndSideEffectFree()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync(ct);
        var cs = container.GetConnectionString();
        await using var tenant = new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var outbox = new OutboxMigrationContext(OutboxMigrationContext.CreateOptions(cs));
        await outbox.Database.MigrateAsync(ct);
        await using var commerceMigrations = new CommerceMigrationContext(CommerceMigrationContext.CreateOptions(cs));
        await commerceMigrations.Database.MigrateAsync(ct);
        await using var source = NpgsqlDataSource.Create(cs);
        await using var db = await source.OpenConnectionAsync(ct);
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var actor = Guid.NewGuid(); var agent = Guid.NewGuid();
        var role = Guid.NewGuid(); var product = Guid.NewGuid();
        var order = Guid.NewGuid(); var foreignOnly = Guid.NewGuid();
        async Task Sql(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, db);
            cmd.Parameters.AddWithValue("a", a);
            cmd.Parameters.AddWithValue("b", b);
            cmd.Parameters.AddWithValue("actor", actor);
            cmd.Parameters.AddWithValue("agent", agent);
            cmd.Parameters.AddWithValue("role", role);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await Sql("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B');
            INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name)
            VALUES (@a,@actor,'human','Operator A'),(@b,@actor,'human','Operator B'),
                   (@a,@agent,'agent','Agent A');
            INSERT INTO chronicle_gate.roles VALUES (@a,@role,'operator'),(@b,@role,'operator');
            INSERT INTO chronicle_gate.identity_roles VALUES (@a,@actor,@role),(@b,@actor,@role),(@a,@agent,@role);
            INSERT INTO chronicle_gate.role_permissions VALUES
                (@a,@role,'gateway:probe'),(@a,@role,'demo:customer:read'),(@a,@role,'demo:order:replay'),
                (@b,@role,'demo:order:replay');
            """);
        var commerceA = new SyntheticCommerce(a, source);
        var commerceB = new SyntheticCommerce(b, source);
        await commerceA.SeedInventoryAsync(product, 5, ct);
        await commerceB.SeedInventoryAsync(product, 0, ct);
        var first = new SyntheticOrderCommand(order,product,2,Guid.NewGuid(),Guid.NewGuid(),null,Now,FakePaymentMode.Outage);
        await commerceA.PlaceAsync(first,ct);
        var retry = first with { OperationId=Guid.NewGuid(), CausationId=first.OperationId, Payment=FakePaymentMode.Available };
        await commerceA.RetryAsync(retry,ct);
        var foreign = first with { OperationId=Guid.NewGuid(), Payment=FakePaymentMode.Available };
        await commerceB.PlaceAsync(foreign,ct);
        await commerceB.PlaceAsync(foreign with { OrderId=foreignOnly, OperationId=Guid.NewGuid() },ct);
        var observedA = Assert.IsType<OrderReplayHistory>(await new OrderHistoryRepository(a,source).ReadAsync(order,ct));
        var observedB = Assert.IsType<OrderReplayHistory>(await new OrderHistoryRepository(b,source).ReadAsync(order,ct));
        var observedForeign = Assert.IsType<OrderReplayHistory>(await new OrderHistoryRepository(b,source).ReadAsync(foreignOnly,ct));

        var machine = ScopedCredential.Issue(new IdentityRecord(a,agent,IdentityKind.Agent,true),[Permission],Now,TimeSpan.FromHours(1));
        Assert.True(await new TenantCredentialRepository(cs,a).StoreAsync(machine.Credential));
        var machineAuth = $"ChronicleGate {machine.Credential.CredentialId:D}.{machine.Secret}";
        var key = RandomNumberGenerator.GetBytes(32);
        var bootstrap = RandomNumberGenerator.GetBytes(32);
        var config = new Dictionary<string,string?>
        {
            ["ChronicleGate:Auth:Postgres"] = cs,
            ["ChronicleGate:Auth:JwtIssuer"] = "chronicle-tests",
            ["ChronicleGate:Auth:JwtAudience"] = "chronicle-gateway",
            ["ChronicleGate:Auth:JwtKeyBase64"] = Convert.ToBase64String(key),
            ["ChronicleGate:Demo:EnableSyntheticCustomer"] = "true",
            ["ChronicleGate:Demo:EnableHumanSessions"] = "true",
            ["ChronicleGate:Demo:EnableOrderReplay"] = "true",
            ["ChronicleGate:Demo:WorkspaceId"] = a.ToString("D"),
            ["ChronicleGate:Demo:CustomerPolicyId"] = Guid.NewGuid().ToString("D"),
            ["ChronicleGate:Demo:CustomerOwnerId"] = actor.ToString("D"),
            ["ChronicleGate:Demo:CustomerResourceId"] = Guid.NewGuid().ToString("D"),
            ["ChronicleGate:Demo:SessionActorId"] = actor.ToString("D"),
            ["ChronicleGate:Demo:BootstrapSha256Hex"] = Convert.ToHexString(SHA256.HashData(bootstrap))
        };
        var clock = new TestClock();
        await using var app = BuildApp(config,clock);
        await app.StartAsync(ct);
        using var client = app.GetTestClient();
        async Task<(HttpStatusCode Status,string Body)> Send(HttpMethod method, string path, string? authorization, Guid? workspace=null, bool https=true)
        {
            using var request = new HttpRequestMessage(method,
                $"{(https ? "https" : "http")}://localhost/api/workspaces/{(workspace??a):D}/{path}");
            if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization",authorization);
            using var response = await client.SendAsync(request,ct);
            Assert.True(response.Headers.CacheControl?.NoStore == true);
            return (response.StatusCode,await response.Content.ReadAsStringAsync(ct));
        }
        string ReplayPath(Guid id, string query="stock=3") => $"demo/orders/{id:D}/replay?{query}";
        string FaultPath(string query) => $"demo/orders/{order:D}/fault?{query}";
        var path = ReplayPath(order);
        var fault = FaultPath("stock=3&attempt=1&kind=PaymentRecovery");
        Assert.Equal(HttpStatusCode.Unauthorized,(await Send(HttpMethod.Get,path,null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized,(await Send(HttpMethod.Get,fault,null)).Status);
        Assert.Equal(HttpStatusCode.Forbidden,(await Send(HttpMethod.Get,path,"Bearer invalid")).Status);
        Assert.Equal(HttpStatusCode.Forbidden,(await Send(HttpMethod.Get,path,"Bearer "+LegacyJwt(a,actor,key))).Status);
        Assert.Equal(HttpStatusCode.Forbidden,(await Send(HttpMethod.Get,fault,machineAuth)).Status);

        var issue = await Send(HttpMethod.Post,"demo/session","ChronicleGateDemo "+Convert.ToHexString(bootstrap));
        Assert.Equal(HttpStatusCode.Created,issue.Status);
        using var session = JsonDocument.Parse(issue.Body);
        var bearer = "Bearer "+session.RootElement.GetProperty("accessToken").GetString()!;
        Assert.Equal(HttpStatusCode.Forbidden,(await Send(HttpMethod.Get,path,bearer,https:false)).Status);
        Assert.Equal(HttpStatusCode.Forbidden,(await Send(HttpMethod.Get,path,bearer,b)).Status);
        Assert.Equal(HttpStatusCode.Forbidden,(await Send(HttpMethod.Get,fault,bearer,b)).Status);
        var absent = await Send(HttpMethod.Get,ReplayPath(Guid.NewGuid()),bearer);
        var other = await Send(HttpMethod.Get,ReplayPath(foreignOnly),bearer);
        Assert.Equal(HttpStatusCode.NotFound,absent.Status);
        Assert.Equal(absent,other);

        var fullResponse = await Send(HttpMethod.Get,path,bearer);
        Assert.Equal(HttpStatusCode.OK,fullResponse.Status);
        using var full = JsonDocument.Parse(fullResponse.Body);
        var steps = CheckResponse(full.RootElement,order,"Full",3);
        Assert.Equal(2,steps.Length);
        CheckStep(steps[0],1,first.OperationId,"Pending",0,"Pending",0,3,false,false);
        CheckStep(steps[1],2,retry.OperationId,"Paid",2,"Paid",2,1,false,false);
        Assert.Equal(fullResponse,await Send(HttpMethod.Get,path,bearer));

        var selectiveResponse = await Send(HttpMethod.Get,ReplayPath(order,"stock=1&anchor=1&through=2"),bearer);
        Assert.Equal(HttpStatusCode.OK,selectiveResponse.Status);
        using var selective = JsonDocument.Parse(selectiveResponse.Body);
        CheckStep(Assert.Single(CheckResponse(selective.RootElement,order,"Selective",1)),
            2,retry.OperationId,"Paid",2,"SoldOut",0,1,false,false);

        var recoveryResponse = await Send(HttpMethod.Get,fault,bearer);
        Assert.Equal(HttpStatusCode.OK,recoveryResponse.Status);
        using var recovery = JsonDocument.Parse(recoveryResponse.Body);
        var recoverySteps = CheckResponse(recovery.RootElement,order,"Fault",3);
        Assert.Equal(2,recoverySteps.Length);
        CheckStep(recoverySteps[0],1,first.OperationId,"Pending",0,"Paid",2,1,false,false);
        CheckStep(recoverySteps[1],2,retry.OperationId,"Paid",2,"Paid",2,1,true,false);

        var duplicateResponse = await Send(HttpMethod.Get,FaultPath("stock=3&attempt=2&kind=DuplicateEvent"),bearer);
        Assert.Equal(HttpStatusCode.OK,duplicateResponse.Status);
        using var duplicate = JsonDocument.Parse(duplicateResponse.Body);
        var duplicateSteps = CheckResponse(duplicate.RootElement,order,"Fault",3);
        Assert.Equal(2,duplicateSteps.Length);
        CheckStep(duplicateSteps[1],2,retry.OperationId,"Paid",2,"Paid",2,1,false,true);

        foreach (var invalid in new[]{"stock=-1","stock=1001","stock=3&stock=4",
                     "stock=3&anchor=1","stock=3&anchor=2&through=1","stock=3&anchor=1&through=3",
                     "stock=3&workspaceId="+b.ToString("D")})
            Assert.Equal(HttpStatusCode.BadRequest,(await Send(HttpMethod.Get,ReplayPath(order,invalid),bearer)).Status);
        foreach (var invalid in new[]{"stock=3&attempt=0&kind=PaymentRecovery","stock=3&attempt=1&kind=Delay",
                     "stock=3&attempt=1&kind=0","stock=3&attempt=1&kind=PaymentRecovery&kind=DuplicateEvent"})
            Assert.Equal(HttpStatusCode.BadRequest,(await Send(HttpMethod.Get,FaultPath(invalid),bearer)).Status);

        await Sql("DELETE FROM chronicle_gate.role_permissions WHERE workspace_id=@a AND role_id=@role AND permission='demo:order:replay'");
        Assert.Equal(HttpStatusCode.Forbidden,(await Send(HttpMethod.Get,path,bearer)).Status);
        Assert.Equal(HttpStatusCode.Forbidden,(await Send(HttpMethod.Get,fault,bearer)).Status);
        await Sql("INSERT INTO chronicle_gate.role_permissions VALUES (@a,@role,'demo:order:replay')");
        Assert.Equal(HttpStatusCode.OK,(await Send(HttpMethod.Get,path,bearer)).Status);
        Assert.Equal(HttpStatusCode.NoContent,(await Send(HttpMethod.Post,"demo/session/revoke",bearer)).Status);
        Assert.Equal(HttpStatusCode.Forbidden,(await Send(HttpMethod.Get,path,bearer)).Status);
        var secondIssue = await Send(HttpMethod.Post,"demo/session","ChronicleGateDemo "+Convert.ToHexString(bootstrap));
        Assert.Equal(HttpStatusCode.Created,secondIssue.Status);
        using var secondSession = JsonDocument.Parse(secondIssue.Body);
        var secondBearer = "Bearer "+secondSession.RootElement.GetProperty("accessToken").GetString()!;
        await Sql("ALTER TABLE chronicle_gate.outbox RENAME TO replay_test_outbox_unavailable");
        try
        {
            var unavailable = await Send(HttpMethod.Get,path,secondBearer);
            Assert.Equal(HttpStatusCode.ServiceUnavailable,unavailable.Status);
            Assert.DoesNotContain("replay_test_outbox_unavailable",unavailable.Body);
        }
        finally
        {
            await Sql("ALTER TABLE chronicle_gate.replay_test_outbox_unavailable RENAME TO outbox");
        }
        clock.Current = Now.AddMinutes(10);
        Assert.Equal(HttpStatusCode.Forbidden,(await Send(HttpMethod.Get,fault,secondBearer)).Status);

        Assert.Equal(3,await commerceA.ReadStockAsync(product,ct));
        Assert.Equal(0,await commerceB.ReadStockAsync(product,ct));
        Assert.Equal(observedA.Snapshots.ToArray(),Assert.IsType<OrderReplayHistory>(
            await new OrderHistoryRepository(a,source).ReadAsync(order,ct)).Snapshots.ToArray());
        Assert.Equal(observedB.Snapshots.ToArray(),Assert.IsType<OrderReplayHistory>(
            await new OrderHistoryRepository(b,source).ReadAsync(order,ct)).Snapshots.ToArray());
        Assert.Equal(observedForeign.Snapshots.ToArray(),Assert.IsType<OrderReplayHistory>(
            await new OrderHistoryRepository(b,source).ReadAsync(foreignOnly,ct)).Snapshots.ToArray());
        await using var effects = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM chronicle_gate.demo_payment_attempts WHERE workspace_id=@a),
                   (SELECT count(*) FROM chronicle_gate.outbox WHERE workspace_id=@a),
                   (SELECT count(*) FROM chronicle_gate.demo_payment_attempts WHERE workspace_id=@b),
                   (SELECT count(*) FROM chronicle_gate.outbox WHERE workspace_id=@b)
            """,db);
        effects.Parameters.AddWithValue("a",a); effects.Parameters.AddWithValue("b",b);
        await using var rows = await effects.ExecuteReaderAsync(ct);
        Assert.True(await rows.ReadAsync(ct));
        for (var i=0;i<4;i++) Assert.Equal(2L,rows.GetInt64(i));
    }

    [Fact]
    public async Task UnconfiguredReplayAndFaultFailClosed()
    {
        await using var app = BuildApp(new Dictionary<string,string?>
        {
            ["ChronicleGate:Auth:Postgres"] = null,
            ["ChronicleGate:Demo:EnableOrderReplay"] = "true"
        },new TestClock());
        await app.StartAsync();
        using var client = app.GetTestClient();
        var path = $"https://localhost/api/workspaces/{Guid.NewGuid():D}/demo/orders/{Guid.NewGuid():D}";
        foreach(var tail in new[]{"/replay?stock=3","/fault?stock=3&attempt=1&kind=PaymentRecovery"})
        {
            using var result = await client.GetAsync(path+tail);
            Assert.Equal(HttpStatusCode.ServiceUnavailable,result.StatusCode);
            Assert.True(result.Headers.CacheControl?.NoStore == true);
        }
    }

    private static JsonElement[] CheckResponse(JsonElement result,Guid order,string mode,int stock)
    {
        Assert.Equal(new[]{"assumedStock","mode","orderId","steps"},
            result.EnumerateObject().Select(p=>p.Name).OrderBy(n=>n,StringComparer.Ordinal).ToArray());
        Assert.Equal(order,result.GetProperty("orderId").GetGuid());
        Assert.Equal(mode,result.GetProperty("mode").GetString());
        Assert.Equal(stock,result.GetProperty("assumedStock").GetInt32());
        return result.GetProperty("steps").EnumerateArray().ToArray();
    }

    private static void CheckStep(JsonElement step,int attempt,Guid evidence,string observed,int observedUnits,
        string simulated,int simulatedUnits,int stock,bool skipped,bool duplicate)
    {
        Assert.Equal(new[]{"attempt","duplicateIgnored","observedConsumedUnits","observedEventId","observedState",
                "simulatedConsumedUnits","simulatedState","simulatedStockAfter","skippedAfterTerminal"},
            step.EnumerateObject().Select(p=>p.Name).OrderBy(n=>n,StringComparer.Ordinal).ToArray());
        Assert.Equal(attempt,step.GetProperty("attempt").GetInt32());
        Assert.Equal(evidence,step.GetProperty("observedEventId").GetGuid());
        Assert.Equal(observed,step.GetProperty("observedState").GetString());
        Assert.Equal(observedUnits,step.GetProperty("observedConsumedUnits").GetInt32());
        Assert.Equal(simulated,step.GetProperty("simulatedState").GetString());
        Assert.Equal(simulatedUnits,step.GetProperty("simulatedConsumedUnits").GetInt32());
        Assert.Equal(stock,step.GetProperty("simulatedStockAfter").GetInt32());
        Assert.Equal(skipped,step.GetProperty("skippedAfterTerminal").GetBoolean());
        Assert.Equal(duplicate,step.GetProperty("duplicateIgnored").GetBoolean());
    }

    private static WebApplication BuildApp(Dictionary<string,string?> config,TestClock clock)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName="Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(config);
        builder.Services.AddGatewayAccessProbe(builder.Configuration);
        builder.Services.AddSyntheticCustomerAccess(builder.Configuration);
        builder.Services.AddGatewayOrderReplay(builder.Configuration);
        builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
        var app = builder.Build();
        app.UseRateLimiter();
        app.MapGatewayAccessProbe();
        app.MapGatewayDemoSessions();
        app.MapGatewayOrderReplay();
        return app;
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Current {get;set;} = Now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private static string LegacyJwt(Guid workspace,Guid actor,byte[] key)
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
        var header=Encode(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"at+jwt\"}"));
        var payload=Encode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss="chronicle-tests",aud="chronicle-gateway",sub=actor.ToString("D"),workspace_id=workspace.ToString("D"),
            iat=Now.ToUnixTimeSeconds(),nbf=Now.ToUnixTimeSeconds(),exp=Now.AddMinutes(10).ToUnixTimeSeconds()
        }));
        var input=$"{header}.{payload}";
        return $"{input}.{Encode(HMACSHA256.HashData(key,Encoding.ASCII.GetBytes(input)))}";
    }
}
