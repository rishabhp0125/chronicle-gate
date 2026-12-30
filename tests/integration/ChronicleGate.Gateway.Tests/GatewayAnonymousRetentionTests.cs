using System.Text.Json;
using ChronicleGate.DemoSessions;
using ChronicleGate.Gateway;
using ChronicleGate.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class GatewayAnonymousRetentionTests
{
    [Fact]
    public async Task StartupRetiresOnlyEligibleManagedDataAfterExplicitOptIn()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync(ct);
        var connectionString = container.GetConnectionString();
        await using var tenant = new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>()
            .UseNpgsql(connectionString).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var demo = new DemoSessionMigrationContext(DemoSessionMigrationContext.CreateOptions(connectionString));
        await demo.Database.MigrateAsync(ct);

        await using var database = NpgsqlDataSource.Create(connectionString);
        var store = new AnonymousDemoSessions(database);
        var expired = await SeedRunAsync();
        var active = await SeedRunAsync();
        var unmanaged = await SeedRunAsync();
        var protectedLease = await SeedRunAsync();
        var operatorWorkspace = Guid.NewGuid();
        var operatorIdentity = Guid.NewGuid();
        var protectedIdentity = Guid.NewGuid();
        await using var connection = await database.OpenConnectionAsync(ct);
        await using (var seed = new NpgsqlCommand("""
            UPDATE chronicle_gate.anonymous_demo_sessions
            SET issued_at=statement_timestamp()-interval '16 minutes',
                expires_at=statement_timestamp()-interval '2 minutes',
                retention_managed=(session_id<>@unmanaged)
            WHERE session_id IN (@expired,@unmanaged,@protected);
            INSERT INTO chronicle_gate.workspaces(workspace_id,display_name)
                VALUES (@operator_workspace,'Anonymous synthetic demo');
            INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name)
                VALUES (@operator_workspace,@operator_identity,'human','Operator identity'),
                    (@protected_workspace,@protected_identity,'human','Protected identity');
            """, connection))
        {
            seed.Parameters.AddWithValue("expired", expired.Scope.SessionId);
            seed.Parameters.AddWithValue("unmanaged", unmanaged.Scope.SessionId);
            seed.Parameters.AddWithValue("protected", protectedLease.Scope.SessionId);
            seed.Parameters.AddWithValue("protected_workspace", protectedLease.Scope.WorkspaceId);
            seed.Parameters.AddWithValue("protected_identity", protectedIdentity);
            seed.Parameters.AddWithValue("operator_workspace", operatorWorkspace);
            seed.Parameters.AddWithValue("operator_identity", operatorIdentity);
            await seed.ExecuteNonQueryAsync(ct);
        }

        await using (var disabled = Build(connectionString, "true", null, expectedWorkers: 0))
        {
            await disabled.StartAsync(ct);
            Assert.Equal((true, true, true), await ReadRowsAsync(expired, ct));
            await disabled.StopAsync(ct);
        }

        await using var enabled = Build(connectionString, "true", "true", expectedWorkers: 1);
        await enabled.StartAsync(ct);
        using (var sweepDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            sweepDeadline.CancelAfter(TimeSpan.FromSeconds(15));
            var sweepToken = sweepDeadline.Token;
            try
            {
                while (await ReadRowsAsync(expired, sweepToken) != (false, false, false))
                    await Task.Delay(TimeSpan.FromMilliseconds(100), sweepToken);
            }
            catch (OperationCanceledException) when (sweepToken.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                Assert.Fail("Startup retention did not retire the expired managed workspace, session and run.");
            }
        }

        Assert.Equal((true, true, true), await ReadRowsAsync(active, ct));
        Assert.Equal((true, true, true), await ReadRowsAsync(unmanaged, ct));
        Assert.Equal((true, true, true), await ReadRowsAsync(protectedLease, ct));
        await using var survivingIdentities = new NpgsqlCommand("""
            SELECT count(*) FROM chronicle_gate.identities
            WHERE (workspace_id=@operator_workspace AND identity_id=@operator_identity)
                OR (workspace_id=@protected_workspace AND identity_id=@protected_identity)
            """, connection);
        survivingIdentities.Parameters.AddWithValue("operator_workspace", operatorWorkspace);
        survivingIdentities.Parameters.AddWithValue("operator_identity", operatorIdentity);
        survivingIdentities.Parameters.AddWithValue("protected_workspace", protectedLease.Scope.WorkspaceId);
        survivingIdentities.Parameters.AddWithValue("protected_identity", protectedIdentity);
        Assert.Equal(2L, (long)(await survivingIdentities.ExecuteScalarAsync(ct))!);
        await enabled.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

        async Task<(DemoSessionScope Scope, Guid RunId)> SeedRunAsync()
        {
            var admission = await store.TryCreateAsync(ct);
            Assert.Equal(DemoAdmission.Issued, admission.Status);
            var lease = Assert.IsType<IssuedDemoSession>(admission.Session);
            await using var seedConnection = await database.OpenConnectionAsync(ct);
            await using var transaction = await seedConnection.BeginTransactionAsync(ct);
            var scope = await store.ConsumeActionAsync(transaction, lease.Scope.SessionId, lease.Secret, ct);
            Assert.NotNull(scope);
            var runId = Guid.NewGuid();
            await store.RecordRunAsync(transaction, scope, runId, JsonSerializer.Serialize(new { runId }), ct);
            await transaction.CommitAsync(ct);
            return (scope, runId);
        }

        async Task<(bool Workspace, bool Session, bool Run)> ReadRowsAsync(
            (DemoSessionScope Scope, Guid RunId) fixture, CancellationToken token)
        {
            await using var query = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM chronicle_gate.workspaces WHERE workspace_id=@workspace),
                    EXISTS (SELECT 1 FROM chronicle_gate.anonymous_demo_sessions WHERE session_id=@session),
                    EXISTS (SELECT 1 FROM chronicle_gate.anonymous_scenario_runs WHERE run_id=@run)
                """, connection);
            query.Parameters.AddWithValue("workspace", fixture.Scope.WorkspaceId);
            query.Parameters.AddWithValue("session", fixture.Scope.SessionId);
            query.Parameters.AddWithValue("run", fixture.RunId);
            await using var reader = await query.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            return (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2));
        }
    }

    [Theory]
    [InlineData("true", "yes")]
    [InlineData("false", "true")]
    [InlineData("yes", "true")]
    public async Task StartupRetentionRequiresBothFlags(string sessions, string retention)
    {
        const string connectionString = "Host=localhost;Database=chronicle_gate";
        await using var app = Build(connectionString, sessions, retention, expectedWorkers: 0);
    }

    private static WebApplication Build(string connectionString, string sessions, string? retention, int expectedWorkers)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ChronicleGate:Demo:EnableAnonymousSessions"] = sessions,
            ["ChronicleGate:Demo:EnableAnonymousRetention"] = retention,
            ["ChronicleGate:Demo:AnonymousPostgres"] = connectionString
        });
        var existingWorkers = builder.Services.Count(service => service.ServiceType == typeof(IHostedService));
        builder.Services.AddGatewayAnonymousDemo(builder.Configuration);
        Assert.Equal(existingWorkers + expectedWorkers,
            builder.Services.Count(service => service.ServiceType == typeof(IHostedService)));
        var app = builder.Build();
        app.UseRateLimiter();
        app.MapGatewayAnonymousDemo();
        return app;
    }
}
