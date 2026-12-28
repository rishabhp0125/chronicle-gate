using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ChronicleGate.Outbox;

[DbContext(typeof(OutboxMigrationContext))]
[Migration("20261228000100_OutboxEventCounts")]
public sealed class OutboxProjectionMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.outbox_event_counts (
            workspace_id uuid NOT NULL REFERENCES chronicle_gate.workspaces(workspace_id),
            event_kind varchar(32) NOT NULL CHECK (event_kind IN ('StateChanged','AccessDecisionRecorded','ScenarioCompleted')),
            event_count bigint NOT NULL CHECK (event_count > 0),
            PRIMARY KEY (workspace_id,event_kind)
        );
        REVOKE ALL ON chronicle_gate.outbox_event_counts FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE chronicle_gate.outbox_event_counts;");
}
