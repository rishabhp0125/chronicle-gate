using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace ChronicleGate.Lineage;

// Run tenant and audit migrations first. This module has independent migration history.
public sealed class LineageMigrationContext(DbContextOptions<LineageMigrationContext> options) : DbContext(options)
{
    public static DbContextOptions<LineageMigrationContext> CreateOptions(string cs) =>
        new DbContextOptionsBuilder<LineageMigrationContext>().UseNpgsql(cs,
            x=>x.MigrationsHistoryTable("__CGLineageMigrations","public")).Options;
}

[DbContext(typeof(LineageMigrationContext))]
[Migration("20261228000100_InitialLineage")]
public sealed class InitialLineage : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.lineage_nodes (
            workspace_id uuid NOT NULL REFERENCES chronicle_gate.workspaces(workspace_id),
            node_id uuid NOT NULL CHECK (node_id <> '00000000-0000-0000-0000-000000000000'),
            kind integer NOT NULL CHECK (kind BETWEEN 1 AND 7),
            PRIMARY KEY (workspace_id,node_id)
        );
        CREATE TABLE chronicle_gate.lineage_edges (
            workspace_id uuid NOT NULL,
            edge_id uuid NOT NULL CHECK (edge_id <> '00000000-0000-0000-0000-000000000000'),
            source_id uuid NOT NULL,
            target_id uuid NOT NULL,
            relation integer NOT NULL CHECK (relation BETWEEN 1 AND 5),
            confidence integer NOT NULL CHECK (confidence BETWEEN 1 AND 2),
            evidence_event_id uuid,
            PRIMARY KEY (workspace_id,edge_id),
            FOREIGN KEY (workspace_id,source_id) REFERENCES chronicle_gate.lineage_nodes(workspace_id,node_id),
            FOREIGN KEY (workspace_id,target_id) REFERENCES chronicle_gate.lineage_nodes(workspace_id,node_id),
            FOREIGN KEY (workspace_id,evidence_event_id) REFERENCES chronicle_gate.audit_records(workspace_id,event_id),
            CHECK (source_id <> target_id),
            CHECK ((confidence=1 AND evidence_event_id IS NOT NULL) OR
                   (confidence=2 AND evidence_event_id IS NULL))
        );
        CREATE INDEX lineage_edges_source ON chronicle_gate.lineage_edges(workspace_id,source_id,edge_id);
        CREATE INDEX lineage_edges_target ON chronicle_gate.lineage_edges(workspace_id,target_id,edge_id);
        CREATE FUNCTION chronicle_gate.prevent_lineage_mutation() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN RAISE EXCEPTION 'lineage metadata is append-only'; END; $$;
        CREATE TRIGGER lineage_nodes_append_only BEFORE UPDATE OR DELETE ON chronicle_gate.lineage_nodes
            FOR EACH ROW EXECUTE FUNCTION chronicle_gate.prevent_lineage_mutation();
        CREATE TRIGGER lineage_edges_append_only BEFORE UPDATE OR DELETE ON chronicle_gate.lineage_edges
            FOR EACH ROW EXECUTE FUNCTION chronicle_gate.prevent_lineage_mutation();
        REVOKE ALL ON chronicle_gate.lineage_nodes,chronicle_gate.lineage_edges FROM PUBLIC;
        REVOKE ALL ON FUNCTION chronicle_gate.prevent_lineage_mutation() FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE chronicle_gate.lineage_edges;
        DROP TABLE chronicle_gate.lineage_nodes;
        DROP FUNCTION chronicle_gate.prevent_lineage_mutation();
        """);
}

[DbContext(typeof(LineageMigrationContext))]
public sealed class LineageMigrationSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) => modelBuilder
        .HasAnnotation("ProductVersion","10.0.0").HasAnnotation("Relational:MaxIdentifierLength",63)
        .HasAnnotation("Npgsql:ValueGenerationStrategy",NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);
}
