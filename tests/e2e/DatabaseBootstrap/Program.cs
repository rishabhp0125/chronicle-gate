using ChronicleGate.Demo.Commerce;
using ChronicleGate.DemoSessions;
using ChronicleGate.Outbox;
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


// This branch is never selected by the anonymous/hosted test. The database host,
// port, name and role above are fixed to the disposable browser fixture.
if (!string.Equals(Environment.GetEnvironmentVariable("CG_E2E_PRIVATE"), "true", StringComparison.Ordinal))
    return;

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var ct = deadline.Token;
await using var outbox = new OutboxMigrationContext(OutboxMigrationContext.CreateOptions(settings.ConnectionString));
await outbox.Database.MigrateAsync(ct);
await using var commerce = new CommerceMigrationContext(CommerceMigrationContext.CreateOptions(settings.ConnectionString));
await commerce.Database.MigrateAsync(ct);

var a = Guid.Parse("11111111-1111-4111-8111-111111111111");
var actor = Guid.Parse("22222222-2222-4222-8222-222222222222");
var order = Guid.Parse("33333333-3333-4333-8333-333333333333");
var foreignOnly = Guid.Parse("44444444-4444-4444-8444-444444444444");
var b = Guid.Parse("55555555-5555-4555-8555-555555555555");
var product = Guid.Parse("66666666-6666-4666-8666-666666666666");
var role = Guid.Parse("77777777-7777-4777-8777-777777777777");

await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
await using (var connection = await source.OpenConnectionAsync(ct))
await using (var cmd = new NpgsqlCommand("""
    INSERT INTO chronicle_gate.workspaces VALUES (@a,'Browser synthetic A'),(@b,'Browser synthetic B');
    INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name)
        VALUES (@a,@actor,'human','Browser operator A'),(@b,@actor,'human','Browser operator B');
    INSERT INTO chronicle_gate.roles VALUES (@a,@role,'browser-operator'),(@b,@role,'browser-operator');
    INSERT INTO chronicle_gate.identity_roles VALUES (@a,@actor,@role),(@b,@actor,@role);
    INSERT INTO chronicle_gate.role_permissions VALUES
        (@a,@role,'demo:order:replay'),(@b,@role,'demo:order:replay');
    """, connection))
{
    cmd.Parameters.AddWithValue("a", a);
    cmd.Parameters.AddWithValue("b", b);
    cmd.Parameters.AddWithValue("actor", actor);
    cmd.Parameters.AddWithValue("role", role);
    await cmd.ExecuteNonQueryAsync(ct);
}

var commerceA = new SyntheticCommerce(a, source);
var commerceB = new SyntheticCommerce(b, source);
if (!await commerceA.SeedInventoryAsync(product, 5, ct) ||
    !await commerceB.SeedInventoryAsync(product, 0, ct))
    throw new InvalidOperationException("Browser fixture must start with fresh synthetic stock.");

var at = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
var correlation = Guid.Parse("88888888-8888-4888-8888-888888888888");
var first = new SyntheticOrderCommand(order, product, 2,
    Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaa1"), correlation, null, at, FakePaymentMode.Outage);
var retry = first with
{
    OperationId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaa2"),
    CausationId = first.OperationId,
    OccurredAt = at.AddSeconds(1),
    Payment = FakePaymentMode.Available
};
var foreign = first with
{
    OperationId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbb1"),
    Payment = FakePaymentMode.Available
};

Require(await commerceA.PlaceAsync(first, ct), SyntheticOrderState.Pending, 1);
Require(await commerceA.RetryAsync(retry, ct), SyntheticOrderState.Paid, 2);
Require(await commerceB.PlaceAsync(foreign, ct), SyntheticOrderState.SoldOut, 1);
Require(await commerceB.PlaceAsync(foreign with
{
    OrderId = foreignOnly,
    OperationId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbb2")
}, ct), SyntheticOrderState.SoldOut, 1);
if (await commerceA.ReadStockAsync(product, ct) != 3 || await commerceB.ReadStockAsync(product, ct) != 0)
    throw new InvalidOperationException("Browser fixture stock did not match committed synthetic attempts.");
Console.WriteLine("Disposable private browser fixture: committed two-workspace order histories and verified stock.");

static void Require(SyntheticOrderResult result, SyntheticOrderState state, int attempts)
{
    if (result.State != state || result.Attempts != attempts || result.Replayed)
        throw new InvalidOperationException("Synthetic browser seed outcome did not match fixture.");
}
