using ChronicleGate.Policy;
using ChronicleGate.PolicyStore;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class PolicyRepositoryTests
{
    [Fact]
    public async Task ImmutableDraftReviewActivationRollbackAndTenantDenial()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        string cs = container.GetConnectionString();
        await using var tenant = new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync();
        await using var migration = new PolicyMigrationContext(PolicyMigrationContext.CreateOptions(cs));
        await migration.Database.MigrateAsync();
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var manager = Guid.NewGuid(); var other = Guid.NewGuid();
        var role = Guid.NewGuid(); var policyId = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(cs); await conn.OpenAsync();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B');
            INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name)
            VALUES (@a,@m,'human','A manager'),(@a,@o,'human','A other'),(@b,@m,'human','B manager');
            INSERT INTO chronicle_gate.roles VALUES (@a,@r,'policy-admin'),(@b,@r,'policy-admin');
            INSERT INTO chronicle_gate.identity_roles VALUES (@a,@m,@r),(@b,@m,@r);
            """,conn))
        {
            seed.Parameters.AddWithValue("a",a);seed.Parameters.AddWithValue("b",b);
            seed.Parameters.AddWithValue("m",manager);seed.Parameters.AddWithValue("o",other);seed.Parameters.AddWithValue("r",role);
            await seed.ExecuteNonQueryAsync();
        }
        var repository = new PolicyRepository(cs,a,manager);
        var foreign = new PolicyRepository(cs,b,manager);
        var unauthorized = new PolicyRepository(cs,a,other);
        var allow = new PolicyVersion(a,policyId,Guid.NewGuid(),[
            new PolicyRule(Guid.NewGuid(),RuleEffect.Allow,"customer","read","operator","support",RowScope.Workspace,["name"],[])]);
        var deny = new PolicyVersion(a,policyId,Guid.NewGuid(),[
            new PolicyRule(Guid.NewGuid(),RuleEffect.Deny,"customer","read",null,null,RowScope.Workspace,[],[])]);
        var item = new PolicySimulationCase(new TrustedPolicyContext(a,other,true,"customer","read","support",["operator"]),
            new TrustedPolicyRow(a,other,"customer",new Dictionary<string,string?> { ["name"]="synthetic", ["private"]="never stored" }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>unauthorized.SaveDraftAsync(allow));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>foreign.SaveDraftAsync(allow));
        await repository.SaveDraftAsync(allow);
        await repository.SaveDraftAsync(deny);
        await Assert.ThrowsAsync<PostgresException>(()=>repository.SaveDraftAsync(allow));
        Assert.Null(await repository.GetActiveAsync(policyId));
        Assert.False(await repository.ActivateAsync(policyId,Guid.NewGuid()));
        var first = await repository.ReviewAsync(policyId,allow.VersionId,[item]);
        var stale = await repository.ReviewAsync(policyId,deny.VersionId,[item]);
        Assert.Equal(0,first.BaselineAllowed); Assert.Equal(1,first.CandidateAllowed);
        Assert.Equal(1,first.Changed);
        Assert.False(await foreign.ActivateAsync(policyId,first.ReviewId));
        Assert.Null(await foreign.GetActiveAsync(policyId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>unauthorized.ActivateAsync(policyId,first.ReviewId));
        Assert.True(await repository.ActivateAsync(policyId,first.ReviewId));
        Assert.False(await repository.ActivateAsync(policyId,stale.ReviewId));
        Assert.False(await repository.ActivateAsync(policyId,first.ReviewId));
        var active = Assert.IsType<PolicyVersion>(await repository.GetActiveAsync(policyId));
        Assert.Equal(allow.VersionId,active.VersionId);
        Assert.Equal("synthetic",PolicyEvaluator.Evaluate(active,item.Context,item.Row).Fields["name"]);
        var second = await repository.ReviewAsync(policyId,deny.VersionId,[item]);
        Assert.Equal(1,second.BaselineAllowed);Assert.Equal(0,second.CandidateAllowed);
        Assert.True(await repository.ActivateAsync(policyId,second.ReviewId));
        Assert.False(PolicyEvaluator.Evaluate(await repository.GetActiveAsync(policyId),item.Context,item.Row).Allowed);
        var rollback = await repository.ReviewAsync(policyId,allow.VersionId,[item]);
        Assert.True(await repository.ActivateAsync(policyId,rollback.ReviewId));
        Assert.Equal(allow.VersionId,(await repository.GetActiveAsync(policyId))!.VersionId);
        Assert.False(await repository.ActivateAsync(policyId,first.ReviewId)); // generation fencing
        await Assert.ThrowsAsync<ArgumentException>(()=>repository.ReviewAsync(policyId,allow.VersionId,
            [item with { Row=item.Row with { WorkspaceId=b } }]));
        await using (var disable = new NpgsqlCommand("UPDATE chronicle_gate.identities SET is_active=false WHERE workspace_id=@a AND identity_id=@m",conn))
        {
            disable.Parameters.AddWithValue("a",a);disable.Parameters.AddWithValue("m",manager);
            await disable.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>repository.ReviewAsync(policyId,deny.VersionId,[item]));
        await migration.GetService<IMigrator>().MigrateAsync("0");
        await migration.Database.MigrateAsync();
        Assert.Null(await repository.GetActiveAsync(policyId));
    }
}
