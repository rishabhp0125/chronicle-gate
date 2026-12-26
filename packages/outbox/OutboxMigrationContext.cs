using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace ChronicleGate.Outbox;

// Explicit migration only; migrate TenantMigrationContext first. Do not use EnsureCreated.
public sealed class OutboxMigrationContext(DbContextOptions<OutboxMigrationContext> options) : DbContext(options)
{
    public static DbContextOptions<OutboxMigrationContext> CreateOptions(string connectionString) =>
        new DbContextOptionsBuilder<OutboxMigrationContext>()
            .UseNpgsql(connectionString, x => x.MigrationsHistoryTable("__CGOutboxMigrations", "public")).Options;
}

[DbContext(typeof(OutboxMigrationContext))]
[Migration("20261226000100_InitialOutbox")]
public sealed class InitialOutbox : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.outbox (
            workspace_id uuid NOT NULL REFERENCES chronicle_gate.workspaces(workspace_id),
            event_id uuid NOT NULL,
            event_kind varchar(32) NOT NULL CHECK (event_kind IN ('StateChanged','AccessDecisionRecorded','ScenarioCompleted')),
            resource_id uuid NOT NULL,
            correlation_id uuid NOT NULL,
            causation_id uuid,
            occurred_at timestamptz NOT NULL,
            PRIMARY KEY (workspace_id,event_id)
        );
        CREATE INDEX ix_outbox_workspace_order ON chronicle_gate.outbox(workspace_id,occurred_at,event_id);
        REVOKE ALL ON chronicle_gate.outbox FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE chronicle_gate.outbox;");
}

[DbContext(typeof(OutboxMigrationContext))]
public sealed class OutboxSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.0").HasAnnotation("Relational:MaxIdentifierLength", 63);
        modelBuilder.HasAnnotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);
    }
}
