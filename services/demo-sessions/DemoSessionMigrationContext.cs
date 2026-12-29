using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace ChronicleGate.DemoSessions;

// Explicitly apply tenant migrations first. No startup or hosted migrations.
public sealed class DemoSessionMigrationContext(DbContextOptions<DemoSessionMigrationContext> options) : DbContext(options)
{
    public static DbContextOptions<DemoSessionMigrationContext> CreateOptions(string cs) =>
        new DbContextOptionsBuilder<DemoSessionMigrationContext>().UseNpgsql(cs,
            x => x.MigrationsHistoryTable("__CGDemoSessionMigrations","public")).Options;
}

[DbContext(typeof(DemoSessionMigrationContext))]
[Migration("20261228000200_AnonymousDemoSessions")]
public sealed class InitialDemoSessions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.anonymous_demo_sessions (
            slot smallint PRIMARY KEY CHECK (slot BETWEEN 1 AND 64),
            session_id uuid NOT NULL UNIQUE CHECK (session_id <> '00000000-0000-0000-0000-000000000000'),
            workspace_id uuid NOT NULL UNIQUE REFERENCES chronicle_gate.workspaces(workspace_id),
            proof_digest bytea NOT NULL CHECK (octet_length(proof_digest)=32),
            issued_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            revoked boolean NOT NULL DEFAULT false,
            used_actions integer NOT NULL DEFAULT 0 CHECK (used_actions BETWEEN 0 AND 32),
            CHECK (expires_at > issued_at AND expires_at <= issued_at + interval '15 minutes')
        );
        REVOKE ALL ON chronicle_gate.anonymous_demo_sessions FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE chronicle_gate.anonymous_demo_sessions;");
}

// Existing rows gain no retention entitlement. Only a subsequent successful allocation marks one.
[DbContext(typeof(DemoSessionMigrationContext))]
[Migration("20261228000300_RetentionManagedDemoSessions")]
public sealed class RetentionManagedDemoSessions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE chronicle_gate.anonymous_demo_sessions
            ADD COLUMN retention_managed boolean NOT NULL DEFAULT false;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE chronicle_gate.anonymous_demo_sessions DROP COLUMN retention_managed;
        """);
}

// Only service-produced fixture outcome data, bounded by the existing action reservation.
[DbContext(typeof(DemoSessionMigrationContext))]
[Migration("20261229000100_AnonymousScenarioRuns")]
public sealed class AnonymousScenarioRuns : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.anonymous_scenario_runs (
            session_id uuid NOT NULL REFERENCES chronicle_gate.anonymous_demo_sessions(session_id),
            action_number integer NOT NULL CHECK (action_number BETWEEN 1 AND 32),
            run_id uuid NOT NULL UNIQUE CHECK (run_id <> '00000000-0000-0000-0000-000000000000'),
            payload text NOT NULL CHECK (octet_length(payload) BETWEEN 2 AND 8192
                AND jsonb_typeof(payload::jsonb)='object'
                AND (payload::jsonb->>'runId')::uuid IS NOT DISTINCT FROM run_id),
            recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(session_id,action_number)
        );
        REVOKE ALL ON chronicle_gate.anonymous_scenario_runs FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE chronicle_gate.anonymous_scenario_runs;");
}

[DbContext(typeof(DemoSessionMigrationContext))]
public sealed class DemoSessionMigrationSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) => modelBuilder
        .HasAnnotation("ProductVersion","10.0.0").HasAnnotation("Relational:MaxIdentifierLength",63)
        .HasAnnotation("Npgsql:ValueGenerationStrategy",NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);
}
