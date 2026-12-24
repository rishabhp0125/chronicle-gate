using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ChronicleGate.Persistence.Migrations;

[DbContext(typeof(TenantMigrationContext))]
[Migration("20261224000100_InitialTenantSchema")]
public sealed class InitialTenantSchema : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE SCHEMA chronicle_gate;
        REVOKE ALL ON SCHEMA chronicle_gate FROM PUBLIC;

        CREATE TABLE chronicle_gate.workspaces (
            workspace_id uuid PRIMARY KEY,
            display_name varchar(120) NOT NULL CHECK (length(trim(display_name)) > 0)
        );

        CREATE TABLE chronicle_gate.identities (
            workspace_id uuid NOT NULL REFERENCES chronicle_gate.workspaces(workspace_id),
            identity_id uuid NOT NULL,
            identity_kind varchar(16) NOT NULL CHECK (identity_kind IN ('human','service','application','agent')),
            display_name varchar(120) NOT NULL CHECK (length(trim(display_name)) > 0),
            is_active boolean NOT NULL DEFAULT true,
            PRIMARY KEY (workspace_id, identity_id)
        );

        CREATE TABLE chronicle_gate.roles (
            workspace_id uuid NOT NULL REFERENCES chronicle_gate.workspaces(workspace_id),
            role_id uuid NOT NULL,
            role_key varchar(64) NOT NULL CHECK (length(trim(role_key)) > 0),
            PRIMARY KEY (workspace_id, role_id),
            UNIQUE (workspace_id, role_key)
        );

        CREATE TABLE chronicle_gate.identity_roles (
            workspace_id uuid NOT NULL,
            identity_id uuid NOT NULL,
            role_id uuid NOT NULL,
            PRIMARY KEY (workspace_id, identity_id, role_id),
            FOREIGN KEY (workspace_id, identity_id) REFERENCES chronicle_gate.identities(workspace_id, identity_id),
            FOREIGN KEY (workspace_id, role_id) REFERENCES chronicle_gate.roles(workspace_id, role_id)
        );

        REVOKE ALL ON ALL TABLES IN SCHEMA chronicle_gate FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE chronicle_gate.identity_roles;
        DROP TABLE chronicle_gate.roles;
        DROP TABLE chronicle_gate.identities;
        DROP TABLE chronicle_gate.workspaces;
        DROP SCHEMA chronicle_gate;
        """);
}
