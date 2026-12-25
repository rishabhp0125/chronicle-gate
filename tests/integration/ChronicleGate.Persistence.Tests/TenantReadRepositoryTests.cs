using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class TenantReadRepositoryTests
{
    [Fact]
    public async Task ScopedReadsDoNotLeakEvenWhenIdentityAndRoleIdsCollideAcrossTenants()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        var connectionString = container.GetConnectionString();
        await using (var migration = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(connectionString).Options))
        {
            await migration.Database.MigrateAsync();
        }

        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var sharedIdentity = Guid.NewGuid();
        var bOnlyIdentity = Guid.NewGuid();
        var sharedRole = Guid.NewGuid();
        var bOnlyRole = Guid.NewGuid();

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                INSERT INTO chronicle_gate.workspaces VALUES (@a,'Workspace A'),(@b,'Workspace B');
                INSERT INTO chronicle_gate.identities
                    (workspace_id,identity_id,identity_kind,display_name,is_active)
                    VALUES (@a,@id,'human','Alice',true),(@b,@id,'agent','Bob',false),
                           (@b,@bId,'service','B only',true);
                INSERT INTO chronicle_gate.roles VALUES (@a,@role,'reader'),(@b,@role,'admin'),(@b,@bRole,'operator');
                INSERT INTO chronicle_gate.identity_roles VALUES
                    (@a,@id,@role),(@b,@id,@role),(@b,@bId,@bRole);
                """, connection);
            command.Parameters.AddWithValue("a", a);
            command.Parameters.AddWithValue("b", b);
            command.Parameters.AddWithValue("id", sharedIdentity);
            command.Parameters.AddWithValue("bId", bOnlyIdentity);
            command.Parameters.AddWithValue("role", sharedRole);
            command.Parameters.AddWithValue("bRole", bOnlyRole);
            await command.ExecuteNonQueryAsync();
        }

        // Warm EF's model cache with tenant A, then use tenant B through the same model.
        // This detects an incorrectly captured global query filter as well as incomplete composite joins.
        await using var tenantA = new TenantReadRepository(connectionString, a);
        await using var tenantB = new TenantReadRepository(connectionString, b);
        await using var unknown = new TenantReadRepository(connectionString, Guid.NewGuid());
        Assert.Equal(new WorkspaceSnapshot(a, "Workspace A"), await tenantA.GetWorkspaceAsync());
        Assert.Equal(new IdentitySnapshot(a, sharedIdentity, "human", "Alice", true), await tenantA.GetIdentityAsync(sharedIdentity));
        Assert.Equal(new RoleSnapshot(a, sharedRole, "reader"), Assert.Single(await tenantA.GetAssignedRolesAsync(sharedIdentity)));
        Assert.Null(await tenantA.GetIdentityAsync(bOnlyIdentity));
        Assert.Empty(await tenantA.GetAssignedRolesAsync(bOnlyIdentity));

        Assert.Equal(new WorkspaceSnapshot(b, "Workspace B"), await tenantB.GetWorkspaceAsync());
        Assert.Equal(new IdentitySnapshot(b, sharedIdentity, "agent", "Bob", false), await tenantB.GetIdentityAsync(sharedIdentity));
        Assert.Equal(new RoleSnapshot(b, sharedRole, "admin"), Assert.Single(await tenantB.GetAssignedRolesAsync(sharedIdentity)));
        Assert.Equal(new RoleSnapshot(b, bOnlyRole, "operator"), Assert.Single(await tenantB.GetAssignedRolesAsync(bOnlyIdentity)));

        Assert.Null(await unknown.GetWorkspaceAsync());
        Assert.Null(await unknown.GetIdentityAsync(sharedIdentity));
        Assert.Empty(await unknown.GetAssignedRolesAsync(sharedIdentity));
        Assert.Throws<ArgumentException>(() => new TenantReadRepository(connectionString, Guid.Empty));
    }
}
