using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ChronicleGate.Outbox;

[DbContext(typeof(OutboxMigrationContext))]
[Migration("20261230000100_OutboxTrace")]
public sealed class OutboxTraceMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE chronicle_gate.outbox
            ADD COLUMN trace_parent varchar(55),
            ADD CONSTRAINT ck_outbox_trace_parent CHECK (trace_parent IS NULL OR (
                length(trace_parent) = 55 AND
                trace_parent ~ '^00-[0-9a-f]{32}-[0-9a-f]{16}-0[01]$' AND
                substring(trace_parent from 4 for 32) <> repeat('0',32) AND
                substring(trace_parent from 37 for 16) <> repeat('0',16)));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE chronicle_gate.outbox DROP COLUMN trace_parent;");
}
