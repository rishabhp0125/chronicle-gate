using ChronicleGate.DemoSessions;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

// Dedicated operator tool: never invoked by the gateway or container entry point.
// Standard output contains only review SQL, stage names or counts; no secrets or server errors.
if (args.Length != 1 || args[0] is not ("plan" or "apply" or "verify"))
{
    Console.Error.WriteLine("Usage: HostedMigration plan|apply|verify");
    return 2;
}

var mode = args[0];
var stage = "configuration";
try
{
    const string offline = "Host=localhost;Database=review_only;Username=cg_hosted_migrator";
    if (mode == "plan")
    {
        await using var tenantPlan = Tenant(offline);
        await using var demoPlan = Demo(offline);
        Console.WriteLine("-- REVIEW ONLY: run the guarded apply command, not this SQL directly.");
        Console.WriteLine(HostedSql.Preflight);
        Console.WriteLine(tenantPlan.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent));
        Console.WriteLine(demoPlan.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent));
        Console.WriteLine("BEGIN;");
        Console.WriteLine(HostedSql.Grants);
        Console.WriteLine(HostedSql.Verify);
        Console.WriteLine("COMMIT;");
        return 0;
    }

    if (mode == "apply" && Environment.GetEnvironmentVariable("CG_HOSTED_MIGRATION_APPROVED") != "YES")
        throw new InvalidOperationException();
    var cs = new NpgsqlConnectionStringBuilder(Required("CG_HOSTED_MIGRATION_POSTGRES"));
    if (cs.SslMode != SslMode.VerifyFull || cs.Host.StartsWith('/') || cs.Host.Contains(',') ||
        !string.Equals(cs.Host, Required("CG_HOSTED_EXPECTED_HOST"), StringComparison.OrdinalIgnoreCase) ||
        cs.Database != Required("CG_HOSTED_EXPECTED_DATABASE") || string.IsNullOrWhiteSpace(cs.Password) ||
        !(cs.Username == "cg_hosted_migrator" || cs.Username.StartsWith("cg_hosted_migrator.")))
        throw new InvalidOperationException();
    cs["GSS Encryption Mode"] = "Disable";
    cs.Remove("Trust Server Certificate");
    cs["Log Parameters"] = false;
    cs.IncludeErrorDetail = false;
    cs.PersistSecurityInfo = false;
    cs.Pooling = false;
    cs.Timeout = 10;
    cs.CommandTimeout = 30;
    cs.SearchPath = "public";
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    var ct = deadline.Token;

    stage = "verified TLS connection and role preflight";
    await using var connection = new NpgsqlConnection(cs.ConnectionString);
    await connection.OpenAsync(ct);
    // Confirm the actual server-side identity and target, not merely supplied connection syntax.
    await using (var identity = new NpgsqlCommand(
        "SELECT current_database() = @db AND current_user = 'cg_hosted_migrator' AND session_user = current_user", connection))
    {
        identity.Parameters.AddWithValue("db", cs.Database!);
        if (await identity.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException();
    }
    // A session-level lock coordinates this tool's own invocations. Other migration tooling
    // must remain stopped; use a direct or session-pooler connection, not a transaction pooler.
    await using (var acquire = new NpgsqlCommand("SELECT pg_try_advisory_lock(434718, 129)", connection))
        if (await acquire.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException();
    await Run(connection, HostedSql.Preflight, null, ct);

    await using var tenant = Tenant(cs.ConnectionString);
    await using var demo = Demo(cs.ConnectionString);
    stage = "migration history preflight";
    var tenantCount = await CheckHistory(tenant, mode == "verify", ct);
    if (tenantCount == 0)
    {
        await using var existingSchema = new NpgsqlCommand(
            "SELECT to_regnamespace('chronicle_gate') IS NOT NULL", connection);
        if (await existingSchema.ExecuteScalarAsync(ct) is true)
            throw new InvalidOperationException();
    }
    await CheckHistory(demo, mode == "verify", ct);

    if (mode == "apply")
    {
        stage = "tenant migrations";
        await tenant.Database.MigrateAsync(ct);
        stage = "anonymous demo migrations";
        await demo.Database.MigrateAsync(ct);
        stage = "migration history verification";
        await CheckHistory(tenant, true, ct);
        await CheckHistory(demo, true, ct);
        stage = "scoped grants";
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await Run(connection, HostedSql.Grants, transaction, ct);
        stage = "effective privilege verification";
        await Run(connection, HostedSql.Verify, transaction, ct);
        await transaction.CommitAsync(ct);
    }
    else
    {
        stage = "read-only effective privilege verification";
        await Run(connection, HostedSql.Verify, null, ct);
    }

    Console.WriteLine("Hosted migration " + mode + " succeeded: migration histories and bounded privilege matrix verified.");
    return 0;
}
catch (PostgresException ex)
{
    // SQLSTATE is a five-character diagnostic class/code, not the server's message or detail.
    Console.Error.WriteLine("Hosted migration stopped at " + stage + ". SQLSTATE " + ex.SqlState + ".");
    return 1;
}
catch (Exception)
{
    Console.Error.WriteLine("Hosted migration stopped at " + stage + ". No credential or server details emitted; follow the recovery runbook.");
    return 1;
}

static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v
    ? v : throw new InvalidOperationException();
static TenantMigrationContext Tenant(string cs) =>
    new(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs,
        x => x.MigrationsHistoryTable("__EFMigrationsHistory", "public")).Options);
static DemoSessionMigrationContext Demo(string cs) => new(DemoSessionMigrationContext.CreateOptions(cs));

static async Task<int> CheckHistory(DbContext db, bool complete, CancellationToken ct)
{
    var expected = db.Database.GetMigrations().ToArray();
    var actual = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
    if (expected.Length == 0 || actual.Length > expected.Length ||
        !actual.SequenceEqual(expected.Take(actual.Length)) || (complete && actual.Length != expected.Length))
        throw new InvalidOperationException();
    return actual.Length;
}

static async Task Run(NpgsqlConnection connection, string sql, NpgsqlTransaction? transaction, CancellationToken ct)
{
    await using var command = new NpgsqlCommand(sql, connection, transaction);
    await command.ExecuteNonQueryAsync(ct);
}
