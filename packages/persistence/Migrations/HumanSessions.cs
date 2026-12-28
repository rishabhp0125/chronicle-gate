using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ChronicleGate.Persistence.Migrations;

[DbContext(typeof(TenantMigrationContext))]
[Migration("20261228000100_HumanSessions")]
public sealed class HumanSessions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.human_sessions (
            workspace_id uuid NOT NULL,
            identity_id uuid NOT NULL,
            session_id uuid NOT NULL,
            issued_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            is_revoked boolean NOT NULL DEFAULT false,
            PRIMARY KEY (workspace_id, identity_id, session_id),
            FOREIGN KEY (workspace_id, identity_id)
                REFERENCES chronicle_gate.identities(workspace_id, identity_id),
            CHECK (expires_at > issued_at AND expires_at <= issued_at + interval '15 minutes')
        );
        REVOKE ALL ON chronicle_gate.human_sessions FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE chronicle_gate.human_sessions;");
}
