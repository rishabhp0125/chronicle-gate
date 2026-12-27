using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace ChronicleGate.EventProcessor;

// Run TenantMigrationContext first. This module has independent migration history.
public sealed class AuditMigrationContext(DbContextOptions<AuditMigrationContext> options) : DbContext(options)
{
    public static DbContextOptions<AuditMigrationContext> CreateOptions(string connectionString) =>
        new DbContextOptionsBuilder<AuditMigrationContext>().UseNpgsql(connectionString,
            x => x.MigrationsHistoryTable("__CGAuditMigrations", "public")).Options;
}

[DbContext(typeof(AuditMigrationContext))]
[Migration("20261227000300_InitialAudit")]
public sealed class InitialAudit : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.audit_heads (
            workspace_id uuid PRIMARY KEY REFERENCES chronicle_gate.workspaces(workspace_id),
            last_sequence bigint NOT NULL DEFAULT 0 CHECK (last_sequence >= 0),
            last_hash bytea NOT NULL DEFAULT decode(repeat('00',32),'hex') CHECK (octet_length(last_hash)=32)
        );
        CREATE TABLE chronicle_gate.audit_records (
            workspace_id uuid NOT NULL REFERENCES chronicle_gate.audit_heads(workspace_id),
            sequence bigint NOT NULL CHECK (sequence > 0),
            event_id uuid NOT NULL,
            kind integer NOT NULL CHECK (kind BETWEEN 1 AND 3),
            outcome integer NOT NULL CHECK (outcome BETWEEN 1 AND 3),
            actor_id uuid,
            resource_id uuid NOT NULL,
            policy_version_id uuid,
            correlation_id uuid NOT NULL,
            causation_id uuid,
            trace_id varchar(32),
            span_id varchar(16),
            occurred_at timestamptz NOT NULL,
            previous_hash bytea NOT NULL CHECK (octet_length(previous_hash)=32),
            record_hash bytea NOT NULL CHECK (octet_length(record_hash)=32),
            PRIMARY KEY (workspace_id,sequence),
            UNIQUE (workspace_id,event_id),
            FOREIGN KEY (workspace_id,actor_id) REFERENCES chronicle_gate.identities(workspace_id,identity_id),
            CHECK ((trace_id IS NULL AND span_id IS NULL) OR
              (trace_id IS NOT NULL AND span_id IS NOT NULL AND trace_id ~ '^[0-9a-f]{32}$' AND span_id ~ '^[0-9a-f]{16}$'
              AND trace_id <> repeat('0',32) AND span_id <> repeat('0',16)))
        );
        CREATE FUNCTION chronicle_gate.prevent_audit_mutation() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN RAISE EXCEPTION 'audit records are append-only'; END; $$;
        CREATE TRIGGER audit_records_append_only BEFORE UPDATE OR DELETE ON chronicle_gate.audit_records
            FOR EACH ROW EXECUTE FUNCTION chronicle_gate.prevent_audit_mutation();
        REVOKE ALL ON chronicle_gate.audit_heads,chronicle_gate.audit_records FROM PUBLIC;
        REVOKE ALL ON FUNCTION chronicle_gate.prevent_audit_mutation() FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE chronicle_gate.audit_records;
        DROP FUNCTION chronicle_gate.prevent_audit_mutation();
        DROP TABLE chronicle_gate.audit_heads;
        """);
}

[DbContext(typeof(AuditMigrationContext))]
public sealed class AuditMigrationSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) => modelBuilder
        .HasAnnotation("ProductVersion", "10.0.0").HasAnnotation("Relational:MaxIdentifierLength", 63)
        .HasAnnotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);
}
