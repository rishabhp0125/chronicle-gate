using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace ChronicleGate.Demo.Commerce;

// Explicit migration after tenant and outbox migrations; never on public startup.
public sealed class CommerceMigrationContext(DbContextOptions<CommerceMigrationContext> options) : DbContext(options)
{
    public static DbContextOptions<CommerceMigrationContext> CreateOptions(string connectionString) =>
        new DbContextOptionsBuilder<CommerceMigrationContext>()
            .UseNpgsql(connectionString, x => x.MigrationsHistoryTable("__CGCommerceMigrations", "public")).Options;
}

[DbContext(typeof(CommerceMigrationContext))]
[Migration("20261227000100_InitialSyntheticCommerce")]
public sealed class InitialSyntheticCommerce : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE chronicle_gate.demo_inventory (
            workspace_id uuid NOT NULL REFERENCES chronicle_gate.workspaces(workspace_id),
            product_id uuid NOT NULL,
            remaining integer NOT NULL CHECK (remaining BETWEEN 0 AND 1000),
            PRIMARY KEY (workspace_id,product_id)
        );
        CREATE TABLE chronicle_gate.demo_orders (
            workspace_id uuid NOT NULL REFERENCES chronicle_gate.workspaces(workspace_id),
            order_id uuid NOT NULL,
            product_id uuid NOT NULL,
            quantity integer NOT NULL CHECK (quantity BETWEEN 1 AND 100),
            state varchar(24) NOT NULL CHECK (state IN ('Pending','Paid','SoldOut','Exhausted')),
            attempts integer NOT NULL CHECK (attempts BETWEEN 0 AND 3),
            CHECK ((state='Pending' AND attempts<3) OR (state='Exhausted' AND attempts=3)
                OR (state IN ('Paid','SoldOut') AND attempts>0)),
            PRIMARY KEY (workspace_id,order_id),
            FOREIGN KEY (workspace_id,product_id) REFERENCES chronicle_gate.demo_inventory(workspace_id,product_id)
        );
        CREATE TABLE chronicle_gate.demo_payment_attempts (
            workspace_id uuid NOT NULL,
            operation_id uuid NOT NULL,
            order_id uuid NOT NULL,
            attempt integer NOT NULL CHECK (attempt BETWEEN 1 AND 3),
            mode varchar(16) NOT NULL CHECK (mode IN ('Available','Outage')),
            is_retry boolean NOT NULL,
            outcome varchar(24) NOT NULL CHECK (outcome IN ('Pending','Paid','SoldOut','Exhausted')),
            PRIMARY KEY (workspace_id,operation_id),
            UNIQUE (workspace_id,order_id,attempt),
            FOREIGN KEY (workspace_id,order_id) REFERENCES chronicle_gate.demo_orders(workspace_id,order_id)
        );
        REVOKE ALL ON chronicle_gate.demo_inventory,chronicle_gate.demo_orders,chronicle_gate.demo_payment_attempts FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE chronicle_gate.demo_payment_attempts;
        DROP TABLE chronicle_gate.demo_orders;
        DROP TABLE chronicle_gate.demo_inventory;
        """);
}

[DbContext(typeof(CommerceMigrationContext))]
public sealed class CommerceSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasAnnotation("ProductVersion", "10.0.0")
            .HasAnnotation("Relational:MaxIdentifierLength", 63)
            .HasAnnotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);
}
