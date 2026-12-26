using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ChronicleGate.Persistence.Migrations;

[DbContext(typeof(TenantMigrationContext))]
[Migration("20261226000100_MachineCredentials")]
public sealed class MachineCredentials : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.machine_credentials (
            workspace_id uuid NOT NULL,
            credential_id uuid NOT NULL,
            identity_id uuid NOT NULL,
            issued_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            is_revoked boolean NOT NULL DEFAULT false,
            scopes text[] NOT NULL,
            digest_hex varchar(64) NOT NULL,
            PRIMARY KEY (workspace_id, credential_id),
            FOREIGN KEY (workspace_id, identity_id) REFERENCES chronicle_gate.identities(workspace_id, identity_id),
            UNIQUE (workspace_id, digest_hex),
            CHECK (credential_id <> '00000000-0000-0000-0000-000000000000'::uuid),
            CHECK (expires_at > issued_at AND expires_at <= issued_at + interval '720 hours'),
            CHECK (digest_hex ~ '^[0-9A-F]{64}$'),
            CHECK (array_ndims(scopes) = 1 AND cardinality(scopes) BETWEEN 1 AND 64
                   AND array_position(scopes, NULL) IS NULL
                   AND array_to_string(scopes, ',') ~ '^[a-z0-9:_-]{1,64}(,[a-z0-9:_-]{1,64})*$')
        );
        REVOKE ALL ON chronicle_gate.machine_credentials FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE chronicle_gate.machine_credentials;");
}
