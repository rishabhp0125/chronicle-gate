using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ChronicleGate.Persistence.Migrations;

[DbContext(typeof(TenantMigrationContext))]
[Migration("20261227000300_RolePermissions")]
public sealed class RolePermissions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.role_permissions (
            workspace_id uuid NOT NULL,
            role_id uuid NOT NULL,
            permission varchar(64) NOT NULL CHECK (length(trim(permission)) > 0),
            PRIMARY KEY (workspace_id, role_id, permission),
            FOREIGN KEY (workspace_id, role_id) REFERENCES chronicle_gate.roles(workspace_id, role_id)
        );
        REVOKE ALL ON chronicle_gate.role_permissions FROM PUBLIC;

        -- Preserve the previous exact gateway probe mapping for existing rows only.
        -- New role assignments/names do not independently confer any permission.
        INSERT INTO chronicle_gate.role_permissions (workspace_id, role_id, permission)
        SELECT workspace_id, role_id, 'gateway:probe'
        FROM chronicle_gate.roles WHERE role_key = 'gateway-probe';
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE chronicle_gate.role_permissions;");
}
