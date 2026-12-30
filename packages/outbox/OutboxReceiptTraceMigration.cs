using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ChronicleGate.Outbox;

// Additive metadata only: old receipts remain unknown rather than fabricating a span.
[DbContext(typeof(OutboxMigrationContext))]
[Migration("20261230000200_OutboxReceiptTrace")]
public sealed class OutboxReceiptTraceMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE chronicle_gate.outbox_receipts
            ADD COLUMN consumer_trace_parent varchar(55),
            ADD CONSTRAINT ck_outbox_receipt_trace_parent CHECK (consumer_trace_parent IS NULL OR (
                length(consumer_trace_parent) = 55 AND
                consumer_trace_parent ~ '^00-[0-9a-f]{32}-[0-9a-f]{16}-0[01]$' AND
                substring(consumer_trace_parent from 4 for 32) <> repeat('0',32) AND
                substring(consumer_trace_parent from 37 for 16) <> repeat('0',16)));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE chronicle_gate.outbox_receipts DROP COLUMN consumer_trace_parent;");
}
