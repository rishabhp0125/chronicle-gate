using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class TenantMigrationTests
{
    [Fact]
    public async Task MigrationAndTenantCompositeConstraintsWorkOnRealPostgres()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        var options = new DbContextOptionsBuilder<TenantMigrationContext>()
            .UseNpgsql(container.GetConnectionString()).Options;
        await using var context = new TenantMigrationContext(options);
        await context.Database.MigrateAsync();
        Assert.Contains("20261224000100_InitialTenantSchema", await context.Database.GetAppliedMigrationsAsync());

        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var identity = Guid.NewGuid();
        var roleA = Guid.NewGuid();
        var roleB = Guid.NewGuid();
        async Task Execute(string sql, params (string, object)[] args)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync();
        }
        await Execute("INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B')", ("a",a), ("b",b));
        await Execute("INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name) VALUES (@a,@id,'agent','synthetic')", ("a",a), ("id",identity));
        await Execute("INSERT INTO chronicle_gate.roles VALUES (@a,@ra,'operator'),(@b,@rb,'operator')", ("a",a), ("b",b), ("ra",roleA), ("rb",roleB));
        await Execute("INSERT INTO chronicle_gate.identity_roles VALUES (@a,@id,@role)", ("a",a), ("id",identity), ("role",roleA));

        var crossTenant = await Assert.ThrowsAsync<PostgresException>(() =>
            Execute("INSERT INTO chronicle_gate.identity_roles VALUES (@a,@id,@role)", ("a",a), ("id",identity), ("role",roleB)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, crossTenant.SqlState);
        var invalidKind = await Assert.ThrowsAsync<PostgresException>(() =>
            Execute("INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name) VALUES (@a,@id,'invalid','synthetic')", ("a",a), ("id",Guid.NewGuid())));
        Assert.Equal(PostgresErrorCodes.CheckViolation, invalidKind.SqlState);
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() =>
            Execute("INSERT INTO chronicle_gate.roles VALUES (@a,@role,'operator')", ("a",a), ("role",Guid.NewGuid())));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

        // A down migration may run only against this disposable test database.
        await context.GetService<IMigrator>().MigrateAsync("0");
        await using var probe = new NpgsqlCommand("SELECT to_regnamespace('chronicle_gate') IS NULL", connection);
        Assert.Equal(true, await probe.ExecuteScalarAsync());
        await context.Database.MigrateAsync();
        Assert.Contains("20261224000100_InitialTenantSchema", await context.Database.GetAppliedMigrationsAsync());
    }
}
