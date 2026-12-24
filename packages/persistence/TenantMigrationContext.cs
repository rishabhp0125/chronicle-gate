using Microsoft.EntityFrameworkCore;

namespace ChronicleGate.Persistence;

// Explicit migration entry point; no automatic migration on gateway startup.
// Entity mappings and scoped access layer follow in CG-02b.
public sealed class TenantMigrationContext(DbContextOptions<TenantMigrationContext> options) : DbContext(options) { }
