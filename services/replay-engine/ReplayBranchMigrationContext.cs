using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace ChronicleGate.Replay;

// Explicit migration after tenant, outbox and commerce; never auto-migrated at public startup.
public sealed class ReplayBranchMigrationContext(DbContextOptions<ReplayBranchMigrationContext> options) : DbContext(options)
{
    public static DbContextOptions<ReplayBranchMigrationContext> CreateOptions(string cs) =>
        new DbContextOptionsBuilder<ReplayBranchMigrationContext>().UseNpgsql(cs,
            x => x.MigrationsHistoryTable("__CGReplayBranchMigrations","public")).Options;
}

[DbContext(typeof(ReplayBranchMigrationContext))]
[Migration("20261228000100_InitialReplayBranches")]
public sealed class InitialReplayBranches : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.replay_order_branches (
            workspace_id uuid NOT NULL REFERENCES chronicle_gate.workspaces(workspace_id),
            branch_id uuid NOT NULL CHECK (branch_id <> '00000000-0000-0000-0000-000000000000'),
            parent_branch_id uuid,
            order_id uuid NOT NULL,
            anchor_attempt integer NOT NULL CHECK (anchor_attempt BETWEEN 1 AND 2),
            anchor_event_id uuid NOT NULL,
            attempt integer NOT NULL CHECK (attempt BETWEEN 2 AND 3),
            reducer_version integer NOT NULL CHECK (reducer_version=1),
            simulated_payment varchar(16) NOT NULL CHECK (simulated_payment IN ('Available','Outage')),
            assumed_stock integer NOT NULL CHECK (assumed_stock BETWEEN 0 AND 1000),
            remaining_stock integer NOT NULL CHECK (remaining_stock BETWEEN 0 AND 1000),
            simulated_state varchar(24) NOT NULL CHECK (simulated_state IN ('Pending','Paid','SoldOut','Exhausted')),
            consumed_units integer NOT NULL CHECK (consumed_units BETWEEN 0 AND 100),
            observed_state varchar(24) CHECK (observed_state IN ('Pending','Paid','SoldOut','Exhausted')),
            observed_consumed integer CHECK (observed_consumed BETWEEN 0 AND 100),
            PRIMARY KEY (workspace_id,branch_id),
            UNIQUE (workspace_id,order_id,branch_id),
            FOREIGN KEY (workspace_id,order_id,parent_branch_id)
                REFERENCES chronicle_gate.replay_order_branches(workspace_id,order_id,branch_id),
            FOREIGN KEY (workspace_id,order_id,anchor_attempt)
                REFERENCES chronicle_gate.demo_payment_attempts(workspace_id,order_id,attempt),
            FOREIGN KEY (workspace_id,anchor_event_id)
                REFERENCES chronicle_gate.outbox(workspace_id,event_id),
            CHECK (parent_branch_id IS NULL OR parent_branch_id <> branch_id),
            CHECK (attempt > anchor_attempt),
            CHECK ((parent_branch_id IS NULL AND attempt=anchor_attempt+1)
                OR (parent_branch_id IS NOT NULL AND anchor_attempt=1 AND attempt=3)),
            CHECK (remaining_stock=assumed_stock-consumed_units),
            CHECK ((simulated_state='Paid' AND consumed_units>0) OR (simulated_state<>'Paid' AND consumed_units=0)),
            CHECK ((simulated_payment='Outage' AND
                        ((attempt=2 AND simulated_state='Pending') OR (attempt=3 AND simulated_state='Exhausted')))
                 OR (simulated_payment='Available' AND simulated_state IN ('Paid','SoldOut'))),
            CHECK ((observed_state IS NULL AND observed_consumed IS NULL)
                OR (observed_state IS NOT NULL AND observed_consumed IS NOT NULL))
        );
        CREATE FUNCTION chronicle_gate.prevent_replay_branch_update() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN RAISE EXCEPTION 'replay branches are immutable'; END; $$;
        CREATE TRIGGER replay_branch_immutable BEFORE UPDATE ON chronicle_gate.replay_order_branches
            FOR EACH ROW EXECUTE FUNCTION chronicle_gate.prevent_replay_branch_update();
        REVOKE ALL ON chronicle_gate.replay_order_branches FROM PUBLIC;
        REVOKE ALL ON FUNCTION chronicle_gate.prevent_replay_branch_update() FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE chronicle_gate.replay_order_branches;
        DROP FUNCTION chronicle_gate.prevent_replay_branch_update();
        """);
}

[DbContext(typeof(ReplayBranchMigrationContext))]
public sealed class ReplayBranchMigrationSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) => modelBuilder
        .HasAnnotation("ProductVersion","10.0.0").HasAnnotation("Relational:MaxIdentifierLength",63)
        .HasAnnotation("Npgsql:ValueGenerationStrategy",NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);
}
