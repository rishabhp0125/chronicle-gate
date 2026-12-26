using ChronicleGate.Identity;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;
using MachineIdentity = ChronicleGate.Identity.IdentitySnapshot;

namespace ChronicleGate.Tests;

public sealed class TenantCredentialRepositoryTests
{
    [Fact]
    public async Task RoundTripRevocationExpiryAndTenantIsolationOnPostgres()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        var connectionString = container.GetConnectionString();
        await using var migration = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(connectionString).Options);
        await migration.Database.MigrateAsync();
        Assert.Contains("20261226000100_MachineCredentials", await migration.Database.GetAppliedMigrationsAsync());
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var sameIdentity = Guid.NewGuid();
        var foreignIdentity = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        var agentA = new MachineIdentity(a, sameIdentity, IdentityKind.Agent, true);
        var agentB = new MachineIdentity(b, sameIdentity, IdentityKind.Agent, true);
        var issuedA = ScopedCredential.Issue(agentA, ["orders:read"], now, TimeSpan.FromHours(1));
        var issuedB = ScopedCredential.Issue(agentB, ["orders:write"], now, TimeSpan.FromHours(2));
        var storeA = new TenantCredentialRepository(connectionString, a);
        var storeB = new TenantCredentialRepository(connectionString, b);
        Assert.Throws<ArgumentException>(() => new TenantCredentialRepository(connectionString, Guid.Empty));

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        async Task Execute(string sql, params (string, object)[] args)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync();
        }

        await Execute("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B');
            INSERT INTO chronicle_gate.identities (workspace_id,identity_id,identity_kind,display_name)
            VALUES (@a,@id,'agent','A agent'),(@b,@id,'agent','B agent'),(@b,@foreign,'service','B only');
            """, ("a",a), ("b",b), ("id",sameIdentity), ("foreign",foreignIdentity));

        Assert.False(await storeA.StoreAsync(issuedB.Credential));
        var missing = ScopedCredential.Issue(new MachineIdentity(a, foreignIdentity, IdentityKind.Service, true),
            ["orders:read"], now, TimeSpan.FromHours(1));
        Assert.False(await storeA.StoreAsync(missing.Credential));
        Assert.True(await storeA.StoreAsync(issuedA.Credential));
        Assert.True(await storeB.StoreAsync(issuedB.Credential));

        // Same credential ID can exist in two tenants without confusing lookup or revocation.
        var collision = ScopedCredential.Restore(issuedA.Credential.CredentialId, b, sameIdentity,
            now, now.AddHours(2), false, ["orders:write"], issuedA.Credential.DigestHex);
        Assert.True(await storeB.StoreAsync(collision));
        Assert.Null(await storeA.GetAsync(issuedB.Credential.CredentialId));
        Assert.False(await storeA.RevokeAsync(issuedB.Credential.CredentialId));

        var recovered = Assert.IsType<ScopedCredential>(await storeA.GetAsync(issuedA.Credential.CredentialId));
        Assert.Equal(issuedA.Credential.DigestHex, recovered.DigestHex);
        Assert.Equal(issuedA.Credential.IdentityId, recovered.IdentityId);
        Assert.NotEqual(issuedA.Secret, recovered.DigestHex);
        Assert.True(recovered.Allows(issuedA.Secret, agentA, a, "orders:read", now));
        Assert.False(recovered.Allows(issuedB.Secret, agentA, a, "orders:read", now));
        Assert.False(recovered.Allows(issuedA.Secret, agentA, a, "orders:read", now.AddHours(1)));
        Assert.False(recovered.Allows(issuedA.Secret, agentA, a, "orders:write", now));
        Assert.False(recovered.Allows(issuedA.Secret, agentB, b, "orders:read", now));
        Assert.True(await storeA.RevokeAsync(recovered.CredentialId));
        Assert.False(await storeA.RevokeAsync(recovered.CredentialId));
        var afterRevoke = Assert.IsType<ScopedCredential>(await new TenantCredentialRepository(connectionString, a).GetAsync(recovered.CredentialId));
        Assert.True(afterRevoke.IsRevoked);
        Assert.False(afterRevoke.Allows(issuedA.Secret, agentA, a, "orders:read", now));
        var bCollision = Assert.IsType<ScopedCredential>(await storeB.GetAsync(recovered.CredentialId));
        Assert.Equal(b, bCollision.WorkspaceId);
        Assert.False(bCollision.IsRevoked);

        // Re-inserting a pre-revocation object cannot undo durable revocation.
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => storeA.StoreAsync(recovered));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        await Execute("UPDATE chronicle_gate.identities SET is_active=false WHERE workspace_id=@b AND identity_id=@id",
            ("b",b), ("id",sameIdentity));
        Assert.Null(await storeB.GetAsync(issuedB.Credential.CredentialId));
        var another = ScopedCredential.Issue(agentB, ["orders:write"], now, TimeSpan.FromHours(1));
        Assert.False(await storeB.StoreAsync(another.Credential));

        // Database itself rejects foreign identity even on bypass of the repository.
        var fk = await Assert.ThrowsAsync<PostgresException>(() => Execute("""
            INSERT INTO chronicle_gate.machine_credentials
              (workspace_id,credential_id,identity_id,issued_at,expires_at,scopes,digest_hex)
            VALUES (@a,@id,@foreign,@now,@expires,ARRAY['read'],@digest)
            """, ("a",a), ("id",Guid.NewGuid()), ("foreign",foreignIdentity), ("now",now),
            ("expires",now.AddHours(1)), ("digest",another.Credential.DigestHex)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, fk.SqlState);

        // Exercise just this migration's rollback on disposable database, retaining tenant schema.
        await migration.GetService<IMigrator>().MigrateAsync("20261224000100_InitialTenantSchema");
        await using var probe = new NpgsqlCommand("""
            SELECT to_regclass('chronicle_gate.machine_credentials') IS NULL
                AND to_regclass('chronicle_gate.identities') IS NOT NULL
            """, connection);
        Assert.Equal(true, await probe.ExecuteScalarAsync());
        await migration.Database.MigrateAsync();
        Assert.Null(await storeA.GetAsync(issuedA.Credential.CredentialId));
    }
}
