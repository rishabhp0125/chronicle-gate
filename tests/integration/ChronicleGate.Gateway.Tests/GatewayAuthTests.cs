using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChronicleGate.Gateway;
using ChronicleGate.EventProcessor;
using ChronicleGate.DeveloperSdk;
using ChronicleGate.Identity;
using ChronicleGate.Persistence;
using ChronicleGate.Policy;
using ChronicleGate.PolicyStore;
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
    public async Task SyntheticResourceUsesServerPurposeAndActivePolicyOnlyAfterLiveAuthentication()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await using var tenantMigrations = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenantMigrations.Database.MigrateAsync();
        await using var policyMigrations = new PolicyMigrationContext(PolicyMigrationContext.CreateOptions(cs));
        await policyMigrations.Database.MigrateAsync();
        await using var auditMigrations = new AuditMigrationContext(AuditMigrationContext.CreateOptions(cs));
        await auditMigrations.Database.MigrateAsync();
        await using var lineageMigrations = new ChronicleGate.Lineage.LineageMigrationContext(ChronicleGate.Lineage.LineageMigrationContext.CreateOptions(cs));
        await lineageMigrations.Database.MigrateAsync();

        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var readerRole = Guid.NewGuid();
        var adminRole = Guid.NewGuid();
        var policyId = Guid.NewGuid();
        var resourceId = Guid.NewGuid();
        await using var db = new NpgsqlConnection(cs);
        await db.OpenAsync();
        async Task Sql(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, db);
            cmd.Parameters.AddWithValue("a", a);
            cmd.Parameters.AddWithValue("b", b);
            cmd.Parameters.AddWithValue("owner", owner);
            cmd.Parameters.AddWithValue("agent", agent);
            cmd.Parameters.AddWithValue("reader", readerRole);
            cmd.Parameters.AddWithValue("admin", adminRole);
            await cmd.ExecuteNonQueryAsync();
        }
        await Sql("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B');
            INSERT INTO chronicle_gate.identities (workspace_id,identity_id,identity_kind,display_name)
                VALUES (@a,@owner,'human','owner A'),(@a,@agent,'agent','agent A'),
                    (@b,@owner,'human','owner B'),(@b,@agent,'agent','agent B');
            INSERT INTO chronicle_gate.roles VALUES (@a,@reader,'reader'),(@b,@reader,'reader'),
                (@a,@admin,'policy-admin');
            INSERT INTO chronicle_gate.identity_roles VALUES (@a,@owner,@reader),(@a,@agent,@reader),
                (@b,@owner,@reader),(@b,@agent,@reader),(@a,@owner,@admin);
            INSERT INTO chronicle_gate.role_permissions VALUES (@a,@reader,'demo:customer:read'),(@b,@reader,'demo:customer:read');
            """);

        var machineIdentity = new IdentityRecord(a, agent, IdentityKind.Agent, true);
        var machine = ScopedCredential.Issue(machineIdentity, [GatewaySyntheticCustomer.Permission], Now, TimeSpan.FromHours(1));
        var wrongScope = ScopedCredential.Issue(machineIdentity, [GatewayAuthenticator.Permission], Now, TimeSpan.FromHours(1));
        var credentials = new TenantCredentialRepository(cs, a);
        Assert.True(await credentials.StoreAsync(machine.Credential));
        Assert.True(await credentials.StoreAsync(wrongScope.Credential));
        string Machine(IssuedCredential issued) => $"ChronicleGate {issued.Credential.CredentialId:D}.{issued.Secret}";

        var key = RandomNumberGenerator.GetBytes(32);
        await using var app = BuildApp(new Dictionary<string, string?>
        {
            ["ChronicleGate:Auth:Postgres"] = cs,
            ["ChronicleGate:Auth:JwtIssuer"] = "chronicle-tests",
            ["ChronicleGate:Auth:JwtAudience"] = "chronicle-gateway",
            ["ChronicleGate:Auth:JwtKeyBase64"] = Convert.ToBase64String(key),
            ["ChronicleGate:Demo:EnableSyntheticCustomer"] = "true",
            ["ChronicleGate:Demo:EnableCustomerLineage"] = "true",
            ["ChronicleGate:Demo:EnableLineageRead"] = "true",
            ["ChronicleGate:Demo:EnablePolicyManagement"] = "true",
            ["ChronicleGate:Demo:WorkspaceId"] = a.ToString("D"),
            ["ChronicleGate:Demo:CustomerPolicyId"] = policyId.ToString("D"),
            ["ChronicleGate:Demo:CustomerOwnerId"] = owner.ToString("D"),
            ["ChronicleGate:Demo:CustomerResourceId"] = resourceId.ToString("D")
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        var human = "Bearer " + Jwt(a, owner, key, Now);

        var injectedCorrelation = Guid.NewGuid();
        var injectedCausation = Guid.NewGuid();
        const string injectedTrace = "11111111111111111111111111111111";
        async Task<(HttpStatusCode Status, string Body, Guid? Correlation, Guid? Root)> Get(Guid workspace, string? auth, bool spoofPurpose = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"/api/workspaces/{workspace:D}/demo/customer" + (spoofPurpose ? "?purpose=admin" : ""));
            if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
            if (spoofPurpose) request.Headers.TryAddWithoutValidation("X-Purpose", "admin");
            // Even an authenticated client may not supply trusted trace topology.
            request.Headers.TryAddWithoutValidation("traceparent", $"00-{injectedTrace}-1111111111111111-01");
            request.Headers.TryAddWithoutValidation("cg-correlation-id", injectedCorrelation.ToString("D"));
            request.Headers.TryAddWithoutValidation("cg-causation-id", injectedCausation.ToString("D"));
            request.Headers.TryAddWithoutValidation("baggage", "private=ignored");
            using var response = await client.SendAsync(request);
            Assert.True(response.Headers.CacheControl?.NoStore == true);
            var body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode != HttpStatusCode.OK) Assert.Empty(body);
            Guid? correlation = response.Headers.TryGetValues(TraceEnvelope.CorrelationHeader, out var values)
                ? Guid.Parse(values.Single()) : null;
            if (response.StatusCode == HttpStatusCode.OK)
            {
                Assert.NotNull(correlation);
                Assert.NotEqual(injectedCorrelation, correlation.Value);
            }
            else Assert.Null(correlation);
            Guid? root = response.Headers.TryGetValues("cg-lineage-root-id", out var rootValues)
                ? Guid.Parse(rootValues.Single()) : null;
            if (response.StatusCode == HttpStatusCode.OK) Assert.NotNull(root);
            else Assert.Null(root);
            return (response.StatusCode, body, correlation, root);
        }

        await AssertDenied(a, human); // No version, default deny.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(a, null)).Status);
        await AssertDenied(b, human);
        await AssertDenied(b, "Bearer " + Jwt(b, owner, key, Now)); // Valid other-tenant identity still cannot use configured row.
        async Task AssertDenied(Guid workspace, string auth) =>
            Assert.Equal(HttpStatusCode.Forbidden, (await Get(workspace, auth)).Status);

        var repository = new PolicyRepository(cs, a, owner);
        var simulation = new PolicySimulationCase(
            new TrustedPolicyContext(a, owner, true, "customer", "read", "support", ["reader"]),
            new TrustedPolicyRow(a, owner, "customer", new Dictionary<string, string?> { ["name"] = "synthetic", ["email"] = "synthetic@example.invalid" }));
        PolicyRule Allow(string purpose, RowScope scope) =>
            new(Guid.NewGuid(), RuleEffect.Allow, "customer", "read", "reader", purpose, scope, ["name", "email"], ["email"]);

        async Task Activate(PolicyVersion version)
        {
            await repository.SaveDraftAsync(version);
            var review = await repository.ReviewAsync(policyId, version.VersionId, [simulation]);
            Assert.True(await repository.ActivateAsync(policyId, review.ReviewId));
        }

        var ownerOnly = new PolicyVersion(a, policyId, Guid.NewGuid(), [Allow("support", RowScope.ActorOwned)]);
        await repository.SaveDraftAsync(ownerOnly);
        await AssertDenied(a, human); // Draft is never used.
        var firstReview = await repository.ReviewAsync(policyId, ownerOnly.VersionId, [simulation]);
        Assert.True(await repository.ActivateAsync(policyId, firstReview.ReviewId));
        var allowed = await Get(a, human);
        Assert.Equal(HttpStatusCode.OK, allowed.Status);
        using var projection = JsonDocument.Parse(allowed.Body);
        Assert.Equal(ownerOnly.VersionId, projection.RootElement.GetProperty("policyVersionId").GetGuid());
        var fields = projection.RootElement.GetProperty("fields");
        Assert.Equal(2, fields.EnumerateObject().Count());
        Assert.Equal("Synthetic Customer", fields.GetProperty("name").GetString());
        Assert.Equal(PolicyEvaluator.Mask, fields.GetProperty("email").GetString());
        Assert.DoesNotContain("SYNTHETIC-ONLY", allowed.Body);
        Assert.DoesNotContain("synthetic@example.invalid", allowed.Body);
        await using (var lineageTx = await db.BeginTransactionAsync())
        {
            var graph = new ChronicleGate.Lineage.LineageGraph(a);
            var neighborhood = await graph.ReadNeighborhoodAsync(lineageTx, allowed.Root!.Value);
            Assert.NotNull(neighborhood);
            Assert.Equal(ChronicleGate.Lineage.LineageNodeKind.DerivedOutput, neighborhood.Root.Kind);
            Assert.Equal(2, neighborhood.Neighbors.Count);
            var evidence = neighborhood.Neighbors.Select(x => x.Edge.EvidenceEventId).Distinct().Single();
            Assert.NotNull(evidence);
            foreach (var link in neighborhood.Neighbors)
            {
                Assert.Equal(ChronicleGate.Lineage.LineageConfidence.Observed, link.Edge.Confidence);
                Assert.Equal(ChronicleGate.Lineage.LineageRelation.Derives, link.Edge.Relation);
                Assert.Equal(ChronicleGate.Lineage.LineageNodeKind.Transformation, link.Source.Kind);
                var transform = await graph.ReadNeighborhoodAsync(lineageTx, link.Source.NodeId);
                Assert.NotNull(transform);
                var input = Assert.Single(transform.Neighbors.Where(x => x.Edge.Relation == ChronicleGate.Lineage.LineageRelation.Reads));
                Assert.Equal(ChronicleGate.Lineage.LineageNodeKind.Field, input.Source.Kind);
                Assert.Equal(evidence, input.Edge.EvidenceEventId);
            }
            Assert.Null(await new ChronicleGate.Lineage.LineageGraph(b).ReadNeighborhoodAsync(lineageTx, allowed.Root.Value));
            await lineageTx.CommitAsync();
        }
        async Task<(HttpStatusCode Status, string Body)> ReadGraph(Guid workspace, Guid node, string? token, string query = "")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"/api/workspaces/{workspace:D}/demo/lineage/{node:D}" + query);
            if (token is not null) request.Headers.TryAddWithoutValidation("Authorization", token);
            using var response = await client.SendAsync(request);
            Assert.True(response.Headers.CacheControl?.NoStore == true);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        var rootId = allowed.Root!.Value;
        Assert.Equal(HttpStatusCode.Unauthorized, (await ReadGraph(a, rootId, null)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReadGraph(a, rootId, human)).Status);
        await Sql("INSERT INTO chronicle_gate.role_permissions VALUES (@a,@admin,'demo:lineage:read'),(@b,@reader,'demo:lineage:read')");
        Assert.Equal(HttpStatusCode.Forbidden, (await ReadGraph(b, rootId, "Bearer " + Jwt(b, owner, key, Now))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReadGraph(a, rootId, "Bearer " + Jwt(b, owner, key, Now))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReadGraph(a, rootId, Machine(machine))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await ReadGraph(a, Guid.NewGuid(), human)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReadGraph(a, rootId, human, "?limit=129")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReadGraph(a, rootId, human, "?limit=1&limit=2")).Status);
        var result = await ReadGraph(a, rootId, human, "?limit=1");
        Assert.Equal(HttpStatusCode.OK, result.Status);
        using (var graphJson = JsonDocument.Parse(result.Body))
        {
            Assert.Equal(rootId, graphJson.RootElement.GetProperty("root").GetProperty("nodeId").GetGuid());
            Assert.Equal("DerivedOutput", graphJson.RootElement.GetProperty("root").GetProperty("kind").GetString());
            Assert.True(graphJson.RootElement.GetProperty("truncated").GetBoolean());
            var edge = graphJson.RootElement.GetProperty("neighbors")[0];
            Assert.Equal("Observed", edge.GetProperty("confidence").GetString());
            Assert.Equal("Derives", edge.GetProperty("relation").GetString());
            Assert.NotEqual(Guid.Empty, edge.GetProperty("evidenceEventId").GetGuid());
        }
        Assert.DoesNotContain("Synthetic Customer", result.Body);
        Assert.DoesNotContain("synthetic@example.invalid", result.Body);
        Assert.DoesNotContain("SYNTHETIC-ONLY", result.Body);
        const string upstream = "?direction=upstream&depth=2";
        foreach (var invalid in new[] { "?direction=upstream", "?depth=2", "?direction=both&depth=2",
                    "?direction=downstream&depth=5", "?direction=upstream&depth=0",
                    "?direction=upstream&direction=downstream&depth=2", "?direction=upstream&depth=2&unknown=1" })
            Assert.Equal(HttpStatusCode.BadRequest, (await ReadGraph(a, rootId, human, invalid)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ReadGraph(a, rootId, null, upstream)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReadGraph(a, rootId, Machine(machine), upstream)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReadGraph(b, rootId, "Bearer " + Jwt(b, owner, key, Now), upstream)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await ReadGraph(a, Guid.NewGuid(), human, upstream)).Status);
        var upstreamResult = await ReadGraph(a, rootId, human, upstream);
        Assert.Equal(HttpStatusCode.OK, upstreamResult.Status);
        using (var json = JsonDocument.Parse(upstreamResult.Body))
        {
            Assert.Equal("upstream", json.RootElement.GetProperty("direction").GetString());
            Assert.Equal(2, json.RootElement.GetProperty("depth").GetInt32());
            Assert.False(json.RootElement.GetProperty("truncated").GetBoolean());
            var edges = json.RootElement.GetProperty("neighbors").EnumerateArray().ToArray();
            Assert.Equal(4, edges.Length);
            Assert.Equal(2, edges.Count(e => e.GetProperty("targetId").GetGuid() == rootId));
            Assert.Equal(2, edges.Count(e => e.GetProperty("relation").GetString() == "Reads"));
            Assert.All(edges, e => Assert.Equal("Observed", e.GetProperty("confidence").GetString()));
        }
        Assert.DoesNotContain("synthetic@example.invalid", upstreamResult.Body);
        Assert.DoesNotContain("Synthetic Customer", upstreamResult.Body);
        var downstream = await ReadGraph(a, rootId, human, "?direction=downstream&depth=2");
        Assert.Equal(HttpStatusCode.OK, downstream.Status);
        using (var json = JsonDocument.Parse(downstream.Body))
            Assert.Equal(0, json.RootElement.GetProperty("neighbors").GetArrayLength());
        var capped = await ReadGraph(a, rootId, human, upstream + "&limit=1");
        Assert.Equal(HttpStatusCode.OK, capped.Status);
        using (var json = JsonDocument.Parse(capped.Body))
            Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
        await Sql("DELETE FROM chronicle_gate.role_permissions WHERE workspace_id=@a AND role_id=@admin AND permission='demo:lineage:read'");
        Assert.Equal(HttpStatusCode.Forbidden, (await ReadGraph(a, rootId, human)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReadGraph(a, rootId, human, upstream)).Status);
        await AssertDenied(a, Machine(machine)); // The agent does not own this row.

        var scopedAllow = new PolicyVersion(a, policyId, Guid.NewGuid(), [
            Allow("support", RowScope.Workspace),
            new PolicyRule(Guid.NewGuid(), RuleEffect.Deny, "customer", "read", "reader", "support", RowScope.ActorOwned, [], [])
        ]);
        await Activate(scopedAllow);
        await AssertDenied(a, human); // Explicit deny beats workspace allow.
        Assert.Equal(HttpStatusCode.OK, (await Get(a, Machine(machine))).Status);
        await AssertDenied(a, Machine(wrongScope));
        Assert.True(await credentials.RevokeAsync(machine.Credential.CredentialId));
        await AssertDenied(a, Machine(machine));

        var wrongPurpose = new PolicyVersion(a, policyId, Guid.NewGuid(), [Allow("admin", RowScope.Workspace)]);
        await Activate(wrongPurpose);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(a, human, spoofPurpose: true)).Status);
        var rollback = await repository.ReviewAsync(policyId, ownerOnly.VersionId, [simulation]);
        Assert.True(await repository.ActivateAsync(policyId, rollback.ReviewId));
        Assert.Equal(HttpStatusCode.OK, (await Get(a, human)).Status);

        // A committed access journal must precede any allowed field response.
        // Simulate an unavailable audit schema only inside this disposable fixture.
        await Sql("ALTER TABLE chronicle_gate.audit_records RENAME TO audit_records_unavailable");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Get(a, human)).Status);
        await Sql("ALTER TABLE chronicle_gate.audit_records_unavailable RENAME TO audit_records");
        // Lineage failure also rolls back the otherwise allowed audit decision.
        await Sql("ALTER TABLE chronicle_gate.lineage_edges RENAME TO lineage_edges_unavailable");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Get(a, human)).Status);
        await Sql("ALTER TABLE chronicle_gate.lineage_edges_unavailable RENAME TO lineage_edges");
        await using (var counts = new NpgsqlCommand("""
            SELECT count(*) FROM chronicle_gate.lineage_edges e
            JOIN chronicle_gate.audit_records a ON a.workspace_id=e.workspace_id AND a.event_id=e.evidence_event_id
            WHERE a.outcome=1
            """, db))
        {
            Assert.Equal(12L, (long)(await counts.ExecuteScalarAsync())!);
        }

        // Every actual post-authentication decision is journaled; pre-auth/mismatched-tenant
        // denials cannot create foreign records or smuggle client-supplied identifiers.
        await using (var query = new NpgsqlCommand("""
            SELECT workspace_id,actor_id,resource_id,policy_version_id,kind,outcome,
                correlation_id,causation_id,trace_id,span_id,sequence
            FROM chronicle_gate.audit_records ORDER BY sequence
            """, db))
        {
            await using var audit = await query.ExecuteReaderAsync();
            int count = 0, allows = 0;
            var correlationIds = new HashSet<Guid>();
            while (await audit.ReadAsync())
            {
                count++;
                Assert.Equal(a, audit.GetGuid(0));
                Assert.Contains(audit.GetGuid(1), new[] { owner, agent });
                Assert.Equal(resourceId, audit.GetGuid(2));
                if (count <= 2) Assert.True(audit.IsDBNull(3));
                else Assert.False(audit.IsDBNull(3));
                Assert.Equal((int)AuditKind.AccessDecision, audit.GetInt32(4));
                if (audit.GetInt32(5) == (int)AuditOutcome.Allowed) allows++;
                else Assert.Equal((int)AuditOutcome.Denied, audit.GetInt32(5));
                var loggedCorrelation = audit.GetGuid(6);
                Assert.True(correlationIds.Add(loggedCorrelation));
                Assert.NotEqual(injectedCorrelation, loggedCorrelation);
                Assert.True(audit.IsDBNull(7));
                Assert.NotEqual(injectedTrace, audit.GetString(8));
                Assert.Matches("^[0-9a-f]{32}$", audit.GetString(8));
                Assert.Matches("^[0-9a-f]{16}$", audit.GetString(9));
                Assert.Equal((long)count, audit.GetInt64(10));
                if (loggedCorrelation == allowed.Correlation)
                {
                    Assert.Equal(ownerOnly.VersionId, audit.GetGuid(3));
                    Assert.Equal((int)AuditOutcome.Allowed, audit.GetInt32(5));
                }
            }
            Assert.Equal(8, count);
            Assert.Equal(3, allows);
            Assert.Contains(allowed.Correlation!.Value, correlationIds);
        }

        await using (var verification = await db.BeginTransactionAsync())
        {
            var integrity = await new AuditJournal(a).VerifyAsync(verification);
            Assert.Equal(AuditIntegrity.Verified, integrity.Integrity);
            Assert.Equal(8L, integrity.CheckedRecords);
            await verification.CommitAsync();
        }
        await Sql("DELETE FROM chronicle_gate.role_permissions WHERE workspace_id=@a AND role_id=@reader AND permission='demo:customer:read'");
        await AssertDenied(a, human);

        // Registered management route: exact grant AND a live human policy-admin assignment.
        async Task<(HttpStatusCode Status, string Body)> Post(string action, string payload, string? auth = null, Guid? workspace = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"/api/workspaces/{(workspace ?? a):D}/demo/policy/{action}");
            if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            Assert.True(response.Headers.CacheControl?.NoStore == true);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        const string draft = """
            {"rules":[{"effect":"allow","role":"reader","scope":"workspace","fields":["name","email"],"maskedFields":["email"]}]}
            """;
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("drafts", draft)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("drafts", draft, human)).Status);
        await Sql("INSERT INTO chronicle_gate.role_permissions VALUES (@a,@admin,'demo:policy:manage'),(@a,@reader,'demo:policy:manage')");
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("drafts", draft, "Bearer " + Jwt(b, owner, key, Now), b)).Status);
        await Sql("INSERT INTO chronicle_gate.identity_roles VALUES (@a,@agent,@admin)");
        var managementMachine = ScopedCredential.Issue(machineIdentity, [GatewayPolicyManagement.Permission], Now, TimeSpan.FromHours(1));
        Assert.True(await credentials.StoreAsync(managementMachine.Credential));
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("drafts", draft, Machine(managementMachine))).Status);
        await Sql("DELETE FROM chronicle_gate.identity_roles WHERE workspace_id=@a AND identity_id=@owner AND role_id=@admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("drafts", draft, human)).Status);
        await Sql("INSERT INTO chronicle_gate.identity_roles VALUES (@a,@owner,@admin)");

        Assert.Equal(HttpStatusCode.BadRequest, (await Post("drafts", """{"rules":[],"workspaceId":"forged"}""", human)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("drafts", draft.Replace("reader", "unknown-role"), human)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("drafts", draft.Replace("name", "internal-note"), human)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("drafts", """{"rules":[],"rules":[]}""", human)).Status);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post("drafts", new string(' ', 32769), human)).Status);
        var created = await Post("drafts", draft, human);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        using var createdJson = JsonDocument.Parse(created.Body);
        var candidate = createdJson.RootElement.GetProperty("versionId").GetGuid();
        Assert.Equal(ownerOnly.VersionId, (await repository.GetActiveAsync(policyId))!.VersionId);
        var simulate = JsonSerializer.Serialize(new { versionId = candidate });
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("simulate", """{"versionId":"00000000-0000-0000-0000-000000000001","cases":[]}""", human)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await Post("simulate", JsonSerializer.Serialize(new { versionId = Guid.NewGuid() }), human)).Status);
        var simulated = await Post("simulate", simulate, human);
        Assert.Equal(HttpStatusCode.OK, simulated.Status);
        using var reviewed = JsonDocument.Parse(simulated.Body);
        Assert.Equal(candidate, reviewed.RootElement.GetProperty("versionId").GetGuid());
        Assert.Equal(18, reviewed.RootElement.GetProperty("cases").GetInt32());
        Assert.Equal(2, reviewed.RootElement.GetProperty("baselineAllowed").GetInt32());
        Assert.Equal(4, reviewed.RootElement.GetProperty("candidateAllowed").GetInt32());
        Assert.DoesNotContain("synthetic@example.invalid", simulated.Body);
        var reviewId = reviewed.RootElement.GetProperty("reviewId").GetGuid();
        var activate = JsonSerializer.Serialize(new { reviewId });
        Assert.Equal(ownerOnly.VersionId, (await repository.GetActiveAsync(policyId))!.VersionId);

        // The permission is checked again by the transactional repository even if an initial
        // authenticated request saw the grant before revocation.
        await Sql("DELETE FROM chronicle_gate.role_permissions WHERE workspace_id=@a AND permission='demo:policy:manage'");
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("activate", activate, human)).Status);
        var fencedStore = new PolicyRepository(cs, a, owner, GatewayPolicyManagement.Permission);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fencedStore.ActivateAsync(policyId, reviewId));
        Assert.Equal(ownerOnly.VersionId, (await repository.GetActiveAsync(policyId))!.VersionId);
        await Sql("INSERT INTO chronicle_gate.role_permissions VALUES (@a,@admin,'demo:policy:manage')");
        Assert.Equal(HttpStatusCode.NoContent, (await Post("activate", activate, human)).Status);
        Assert.Equal(candidate, (await repository.GetActiveAsync(policyId))!.VersionId);
        Assert.Equal(HttpStatusCode.Conflict, (await Post("activate", activate, human)).Status);
    }

    [Fact]
    public async Task OperatorSessionIssuanceIsBoundedScopedRevocableAndRequiresLiveDatabase()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await container.StartAsync(ct);
        var cs = container.GetConnectionString();
        await using var tenant = new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var policyMigration = new PolicyMigrationContext(PolicyMigrationContext.CreateOptions(cs));
        await policyMigration.Database.MigrateAsync(ct);
        await using var auditMigration = new AuditMigrationContext(AuditMigrationContext.CreateOptions(cs));
        await auditMigration.Database.MigrateAsync(ct);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var policy = Guid.NewGuid();
        await using var db = new NpgsqlConnection(cs);
        await db.OpenAsync(ct);
        async Task Sql(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, db);
            cmd.Parameters.AddWithValue("a", a);
            cmd.Parameters.AddWithValue("b", b);
            cmd.Parameters.AddWithValue("actor", actor);
            cmd.Parameters.AddWithValue("admin", admin);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await Sql("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B');
            INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name)
            VALUES (@a,@actor,'human','Operator A'),(@b,@actor,'human','Operator B');
            INSERT INTO chronicle_gate.roles VALUES (@a,@admin,'policy-admin'),(@b,@admin,'policy-admin');
            INSERT INTO chronicle_gate.identity_roles VALUES (@a,@actor,@admin),(@b,@actor,@admin);
            INSERT INTO chronicle_gate.role_permissions VALUES
                (@a,@admin,'gateway:probe'),(@b,@admin,'gateway:probe'),
                (@a,@admin,'demo:customer:read'),(@a,@admin,'demo:policy:manage');
            """);
        var store = new PolicyRepository(cs, a, actor);
        var version = new PolicyVersion(a, policy, Guid.NewGuid(), [
            new PolicyRule(Guid.NewGuid(), RuleEffect.Allow, "customer", "read", "policy-admin",
                "support", RowScope.Workspace, ["name"], [])
        ]);
        await store.SaveDraftAsync(version, ct);
        var review = await store.ReviewAsync(policy, version.VersionId, [
            new PolicySimulationCase(new TrustedPolicyContext(a, actor, true, "customer", "read", "support", ["policy-admin"]),
                new TrustedPolicyRow(a, actor, "customer", new Dictionary<string,string?> { ["name"]="fictional" }))
        ], ct);
        Assert.True(await store.ActivateAsync(policy, review.ReviewId, ct));

        var key = RandomNumberGenerator.GetBytes(32);
        var bootstrap = RandomNumberGenerator.GetBytes(32);
        var proof = "ChronicleGateDemo " + Convert.ToHexString(bootstrap);
        var config = new Dictionary<string, string?>
        {
            ["ChronicleGate:Auth:Postgres"] = cs,
            ["ChronicleGate:Auth:JwtIssuer"] = "chronicle-tests",
            ["ChronicleGate:Auth:JwtAudience"] = "chronicle-gateway",
            ["ChronicleGate:Auth:JwtKeyBase64"] = Convert.ToBase64String(key),
            ["ChronicleGate:Demo:EnableSyntheticCustomer"] = "true",
            ["ChronicleGate:Demo:EnablePolicyManagement"] = "true",
            ["ChronicleGate:Demo:EnableHumanSessions"] = "true",
            ["ChronicleGate:Demo:WorkspaceId"] = a.ToString("D"),
            ["ChronicleGate:Demo:CustomerPolicyId"] = policy.ToString("D"),
            ["ChronicleGate:Demo:CustomerOwnerId"] = actor.ToString("D"),
            ["ChronicleGate:Demo:CustomerResourceId"] = Guid.NewGuid().ToString("D"),
            ["ChronicleGate:Demo:SessionActorId"] = actor.ToString("D"),
            ["ChronicleGate:Demo:BootstrapSha256Hex"] = Convert.ToHexString(SHA256.HashData(bootstrap))
        };
        await using var app = BuildApp(config);
        await app.StartAsync(ct);
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://localhost");
        async Task<(HttpStatusCode Status, string Body)> Request(string tail, string? auth, Guid? workspace = null,
            string? json = null, bool https = true, bool get = false)
        {
            using var request = new HttpRequestMessage(get ? HttpMethod.Get : HttpMethod.Post,
                new Uri($"{(https ? "https" : "http")}://localhost/api/workspaces/{(workspace ?? a):D}/{tail}"));
            if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
            if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, ct);
            Assert.True(response.Headers.CacheControl?.NoStore == true);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        }
        const string sessionPath = "demo/session";
        const string revokePath = "demo/session/revoke";
        Assert.Equal(HttpStatusCode.Unauthorized, (await Request(sessionPath,null)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request(sessionPath,"ChronicleGateDemo " + new string('0',64))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request(sessionPath,proof,b)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request(sessionPath,proof,https:false)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Request(sessionPath,proof,json:"""{"identityId":"forged"}""")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request("access-check","Bearer " + Jwt(a,actor,key,Now),get:true)).Status);
        // Existing separately trusted JWTs outside the configured demo are unchanged.
        Assert.Equal(HttpStatusCode.NoContent, (await Request("access-check","Bearer " + Jwt(b,actor,key,Now),b,get:true)).Status);

        var first = await Request(sessionPath,proof);
        Assert.Equal(HttpStatusCode.Created, first.Status);
        using var json = JsonDocument.Parse(first.Body);
        var token = json.RootElement.GetProperty("accessToken").GetString()!;
        Assert.Equal(Now.AddMinutes(10), json.RootElement.GetProperty("expiresAt").GetDateTimeOffset());
        var subject = new HumanJwtValidator("chronicle-tests","chronicle-gateway",key).Validate(token,Now)!;
        Assert.Equal(a, subject.WorkspaceId);
        Assert.Equal(actor, subject.IdentityId);
        Assert.NotNull(subject.SessionId);
        var bearer = "Bearer " + token;
        Assert.Equal(HttpStatusCode.NoContent, (await Request("access-check",bearer,get:true)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request("access-check",bearer,b,get:true)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Request("demo/customer",bearer,get:true)).Status);
        Assert.Equal(HttpStatusCode.Created, (await Request("demo/policy/drafts",bearer,json:"""{"rules":[]}""")).Status);
        var authenticator = app.Services.GetRequiredService<GatewayAuthenticator>();
        Assert.Null(await authenticator.AuthenticateAsync(a,bearer,GatewayAuthenticator.Permission,Now.AddMinutes(10),ct));
        // Persisted session scope and expiry are live; even a signed token fails if row unavailable.
        await Sql("ALTER TABLE chronicle_gate.human_sessions RENAME TO human_sessions_unavailable");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Request("access-check",bearer,get:true)).Status);
        await Sql("ALTER TABLE chronicle_gate.human_sessions_unavailable RENAME TO human_sessions");

        var issuance = await Task.WhenAll(Enumerable.Range(0, 9).Select(_ => Request(sessionPath,proof)));
        Assert.Equal(7, issuance.Count(x => x.Status == HttpStatusCode.Created));
        Assert.Equal(2, issuance.Count(x => x.Status == HttpStatusCode.TooManyRequests));
        await using (var count = new NpgsqlCommand("SELECT count(*) FROM chronicle_gate.human_sessions",db))
            Assert.Equal(8L, (long)(await count.ExecuteScalarAsync(ct))!);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request(revokePath,bearer,b)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Request(revokePath,bearer)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Request(revokePath,bearer)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request("demo/customer",bearer,get:true)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request("demo/policy/drafts",bearer,json:"""{"rules":[]}""")).Status);
        var fenced = new PolicyRepository(cs,a,actor,GatewayPolicyManagement.Permission,subject.SessionId,Now);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fenced.SaveDraftAsync(
            new PolicyVersion(a,policy,Guid.NewGuid(),[]),ct));
        // Bootstrap may refill a pruned slot, but deactivating the actor blocks further minting.
        var refill = await Request(sessionPath,proof);
        Assert.Equal(HttpStatusCode.Created, refill.Status);
        using var refillJson = JsonDocument.Parse(refill.Body);
        var activeBearer = "Bearer " + refillJson.RootElement.GetProperty("accessToken").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await Request("access-check",activeBearer,get:true)).Status);
        // Turning the module off cannot make a still-active minted token valid as a legacy JWT.
        config["ChronicleGate:Demo:EnableHumanSessions"] = "false";
        var disabled = GatewayAuthenticator.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(config).Build());
        Assert.Null(await disabled.AuthenticateAsync(a,activeBearer,GatewayAuthenticator.Permission,Now,ct));
        await Sql("UPDATE chronicle_gate.identities SET is_active=false WHERE workspace_id=@a AND identity_id=@actor");
        Assert.Equal(HttpStatusCode.Forbidden, (await Request(sessionPath,proof)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request("access-check",activeBearer,get:true)).Status);
        // Partial opt-in must fail closed, not restore legacy access.
        config["ChronicleGate:Demo:EnableHumanSessions"] = "true";
        config["ChronicleGate:Demo:BootstrapSha256Hex"] = null;
        Assert.False(GatewayAuthenticator.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(config).Build()).Enabled);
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
        using var demo = await client.GetAsync($"/api/workspaces/{Guid.NewGuid():D}/demo/customer");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, demo.StatusCode);
        using var session = await client.PostAsync($"/api/workspaces/{Guid.NewGuid():D}/demo/session", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, session.StatusCode);
        using var management = await client.PostAsync($"/api/workspaces/{Guid.NewGuid():D}/demo/policy/drafts", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, management.StatusCode);
    }

    private static WebApplication BuildApp(Dictionary<string, string?> data)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(data);
        builder.Services.AddGatewayAccessProbe(builder.Configuration);
        builder.Services.AddSyntheticCustomerAccess(builder.Configuration);
        builder.Services.AddGatewayPolicyManagement(builder.Configuration);
        builder.Services.AddGatewayLineageRead(builder.Configuration);
        builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(new FixedClock()));
        var app = builder.Build();
        app.UseRateLimiter();
        app.MapGatewayAccessProbe();
        app.MapSyntheticCustomerAccess();
        app.MapGatewayPolicyManagement();
        app.MapGatewayLineageRead();
        app.MapGatewayDemoSessions();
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

