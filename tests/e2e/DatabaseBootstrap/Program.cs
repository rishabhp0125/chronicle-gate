using ChronicleGate.DemoSessions;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

// Disposable test PostgreSQL only: no arbitrary connection input or production migration entry point.
var password = Environment.GetEnvironmentVariable("CG_E2E_PASSWORD");
if (string.IsNullOrEmpty(password)) throw new InvalidOperationException("Missing disposable database password.");
var settings = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Port = 55432, Database = "cg_browser_test",
    Username = "cg_browser_test", Password = password, IncludeErrorDetail = false
};
await using var tenant = new TenantMigrationContext(
    new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(settings.ConnectionString).Options);
await tenant.Database.MigrateAsync();
await using var demo = new DemoSessionMigrationContext(DemoSessionMigrationContext.CreateOptions(settings.ConnectionString));
await demo.Database.MigrateAsync();
Console.WriteLine("Disposable tenant and demo session migrations applied.");
