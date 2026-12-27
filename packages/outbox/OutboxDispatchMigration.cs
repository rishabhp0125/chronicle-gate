using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ChronicleGate.Outbox;

[DbContext(typeof(OutboxMigrationContext))]
[Migration("20261227000100_OutboxDispatch")]
public sealed class OutboxDispatchMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE chronicle_gate.outbox
            ADD COLUMN attempts integer NOT NULL DEFAULT 0 CHECK (attempts BETWEEN 0 AND 5),
            ADD COLUMN available_at timestamptz NOT NULL DEFAULT statement_timestamp(),
            ADD COLUMN lease_token uuid,
            ADD COLUMN lease_until timestamptz,
            ADD COLUMN delivered_at timestamptz,
            ADD COLUMN dead_at timestamptz,
            ADD CONSTRAINT ck_outbox_lease_pair CHECK ((lease_token IS NULL) = (lease_until IS NULL)),
            ADD CONSTRAINT ck_outbox_terminal CHECK (
                NOT (delivered_at IS NOT NULL AND dead_at IS NOT NULL)
                AND ((delivered_at IS NULL AND dead_at IS NULL) OR lease_token IS NULL));
        CREATE INDEX ix_outbox_dispatch ON chronicle_gate.outbox
            (workspace_id,available_at,occurred_at,event_id)
            WHERE delivered_at IS NULL AND dead_at IS NULL;
        CREATE TABLE chronicle_gate.outbox_receipts (
            workspace_id uuid NOT NULL,
            event_id uuid NOT NULL,
            consumer_key varchar(64) NOT NULL CHECK (consumer_key ~ '^[a-z0-9:_-]{1,64}$'),
            received_at timestamptz NOT NULL DEFAULT statement_timestamp(),
            PRIMARY KEY (workspace_id,event_id,consumer_key),
            FOREIGN KEY (workspace_id,event_id) REFERENCES chronicle_gate.outbox(workspace_id,event_id)
        );
        REVOKE ALL ON chronicle_gate.outbox_receipts FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE chronicle_gate.outbox_receipts;
        DROP INDEX chronicle_gate.ix_outbox_dispatch;
        ALTER TABLE chronicle_gate.outbox
            DROP CONSTRAINT ck_outbox_terminal,
            DROP CONSTRAINT ck_outbox_lease_pair,
            DROP COLUMN dead_at,
            DROP COLUMN delivered_at,
            DROP COLUMN lease_until,
            DROP COLUMN lease_token,
            DROP COLUMN available_at,
            DROP COLUMN attempts;
        """);
}
