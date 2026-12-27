using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace ChronicleGate.PolicyStore;

// Migrate TenantMigrationContext first; this context has independent migration history.
public sealed class PolicyMigrationContext(DbContextOptions<PolicyMigrationContext> options) : DbContext(options)
{
    public static DbContextOptions<PolicyMigrationContext> CreateOptions(string connectionString) =>
        new DbContextOptionsBuilder<PolicyMigrationContext>()
            .UseNpgsql(connectionString, x => x.MigrationsHistoryTable("__CGPolicyMigrations", "public")).Options;
}

[DbContext(typeof(PolicyMigrationContext))]
[Migration("20261227000200_InitialPolicyStore")]
public sealed class InitialPolicyStore : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.policies (
            workspace_id uuid NOT NULL REFERENCES chronicle_gate.workspaces(workspace_id),
            policy_id uuid NOT NULL,
            active_version_id uuid,
            generation bigint NOT NULL DEFAULT 0 CHECK (generation >= 0),
            PRIMARY KEY (workspace_id,policy_id)
        );
        CREATE TABLE chronicle_gate.policy_versions (
            workspace_id uuid NOT NULL,
            policy_id uuid NOT NULL,
            version_id uuid NOT NULL,
            rules jsonb NOT NULL CHECK (jsonb_typeof(rules)='array' AND jsonb_array_length(rules)<=128),
            created_by uuid NOT NULL,
            PRIMARY KEY (workspace_id,policy_id,version_id),
            FOREIGN KEY (workspace_id,policy_id) REFERENCES chronicle_gate.policies(workspace_id,policy_id),
            FOREIGN KEY (workspace_id,created_by) REFERENCES chronicle_gate.identities(workspace_id,identity_id)
        );
        ALTER TABLE chronicle_gate.policies ADD CONSTRAINT policy_active_version_fk
            FOREIGN KEY (workspace_id,policy_id,active_version_id)
            REFERENCES chronicle_gate.policy_versions(workspace_id,policy_id,version_id);
        CREATE TABLE chronicle_gate.policy_reviews (
            workspace_id uuid NOT NULL,
            policy_id uuid NOT NULL,
            review_id uuid NOT NULL,
            version_id uuid NOT NULL,
            reviewed_generation bigint NOT NULL CHECK (reviewed_generation >= 0),
            reviewed_by uuid NOT NULL,
            cases integer NOT NULL CHECK (cases BETWEEN 1 AND 64),
            baseline_allowed integer NOT NULL CHECK (baseline_allowed BETWEEN 0 AND cases),
            candidate_allowed integer NOT NULL CHECK (candidate_allowed BETWEEN 0 AND cases),
            changed integer NOT NULL CHECK (changed BETWEEN 0 AND cases),
            PRIMARY KEY (workspace_id,policy_id,review_id),
            FOREIGN KEY (workspace_id,policy_id,version_id) REFERENCES chronicle_gate.policy_versions(workspace_id,policy_id,version_id),
            FOREIGN KEY (workspace_id,reviewed_by) REFERENCES chronicle_gate.identities(workspace_id,identity_id)
        );
        CREATE TABLE chronicle_gate.policy_activations (
            workspace_id uuid NOT NULL,
            policy_id uuid NOT NULL,
            generation bigint NOT NULL CHECK (generation > 0),
            review_id uuid NOT NULL,
            activated_by uuid NOT NULL,
            PRIMARY KEY (workspace_id,policy_id,generation),
            FOREIGN KEY (workspace_id,policy_id,review_id) REFERENCES chronicle_gate.policy_reviews(workspace_id,policy_id,review_id),
            FOREIGN KEY (workspace_id,activated_by) REFERENCES chronicle_gate.identities(workspace_id,identity_id)
        );
        REVOKE ALL ON chronicle_gate.policies, chronicle_gate.policy_versions,
            chronicle_gate.policy_reviews, chronicle_gate.policy_activations FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE chronicle_gate.policy_activations;
        DROP TABLE chronicle_gate.policy_reviews;
        ALTER TABLE chronicle_gate.policies DROP CONSTRAINT policy_active_version_fk;
        DROP TABLE chronicle_gate.policy_versions;
        DROP TABLE chronicle_gate.policies;
        """);
}
[DbContext(typeof(PolicyMigrationContext))]
public sealed class PolicyStoreSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.0").HasAnnotation("Relational:MaxIdentifierLength", 63);
        modelBuilder.HasAnnotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);
    }
}
