using ChronicleGate.Demo.Commerce;
using ChronicleGate.DemoSessions;
using ChronicleGate.EventProcessor;
using ChronicleGate.Lineage;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using ChronicleGate.Policy;
using ChronicleGate.PolicyStore;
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
await using var policyMigration = new PolicyMigrationContext(PolicyMigrationContext.CreateOptions(settings.ConnectionString));
await policyMigration.Database.MigrateAsync(ct);
await using var audit = new AuditMigrationContext(AuditMigrationContext.CreateOptions(settings.ConnectionString));
await audit.Database.MigrateAsync(ct);
await using var lineage = new LineageMigrationContext(LineageMigrationContext.CreateOptions(settings.ConnectionString));
await lineage.Database.MigrateAsync(ct);

var a = Guid.Parse("11111111-1111-4111-8111-111111111111");
var actor = Guid.Parse("22222222-2222-4222-8222-222222222222");
var order = Guid.Parse("33333333-3333-4333-8333-333333333333");
var foreignOnly = Guid.Parse("44444444-4444-4444-8444-444444444444");
var b = Guid.Parse("55555555-5555-4555-8555-555555555555");
var product = Guid.Parse("66666666-6666-4666-8666-666666666666");
var role = Guid.Parse("77777777-7777-4777-8777-777777777777");
var reader = Guid.Parse("77777777-7777-4777-8777-777777777778");
var foreignNode = Guid.Parse("99999999-9999-4999-8999-999999999999");
var policy = Guid.Parse("77777777-7777-4777-8777-777777777777");
var baselineA = Guid.Parse("dddddddd-dddd-4ddd-8ddd-ddddddddddd1");
var baselineB = Guid.Parse("dddddddd-dddd-4ddd-8ddd-ddddddddddd2");

await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
await using (var connection = await source.OpenConnectionAsync(ct))
await using (var cmd = new NpgsqlCommand("""
    INSERT INTO chronicle_gate.workspaces VALUES (@a,'Browser synthetic A'),(@b,'Browser synthetic B');
    INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name)
        VALUES (@a,@actor,'human','Browser operator A'),(@b,@actor,'human','Browser operator B');
    INSERT INTO chronicle_gate.roles VALUES (@a,@role,'policy-admin'),(@b,@role,'policy-admin'),(@a,@reader,'reader');
    INSERT INTO chronicle_gate.identity_roles VALUES (@a,@actor,@role),(@b,@actor,@role),(@a,@actor,@reader);
    INSERT INTO chronicle_gate.role_permissions VALUES
        (@a,@role,'demo:order:replay'),(@b,@role,'demo:order:replay'),
        (@a,@role,'demo:policy:manage'),(@a,@role,'demo:customer:read'),(@a,@role,'demo:lineage:read');
    """, connection))
{
    cmd.Parameters.AddWithValue("a", a);
    cmd.Parameters.AddWithValue("b", b);
    cmd.Parameters.AddWithValue("actor", actor);
    cmd.Parameters.AddWithValue("role", role);
    cmd.Parameters.AddWithValue("reader", reader);
    await cmd.ExecuteNonQueryAsync(ct);
}

// A foreign-only opaque node is a denial control, not a manufactured observed edge.
await using (var connection = await source.OpenConnectionAsync(ct))
await using (var transaction = await connection.BeginTransactionAsync(ct))
{
    if (!await new LineageGraph(b).RegisterAsync(transaction, new(foreignNode, LineageNodeKind.Field), ct))
        throw new InvalidOperationException("Foreign lineage node must be newly registered.");
    await transaction.CommitAsync(ct);
}

// Both workspaces start with the same policy ID but distinct immutable versions.
// Only workspace A's browser operator is granted the policy management permission.
// The trusted bootstrap may establish B's baseline via the server repository;
// HTTP policy management still requires a scoped permission and a live session.
await SeedBaselineAsync(a, baselineA, "demo:policy:manage");
await SeedBaselineAsync(b, baselineB, null);
Console.WriteLine("Disposable private browser fixture: two default-deny active policy baselines.");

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

async Task SeedBaselineAsync(Guid workspace, Guid versionId, string? requiredPermission)
{
    var repository = new PolicyRepository(settings.ConnectionString, workspace, actor, requiredPermission);
    var version = new PolicyVersion(workspace, policy, versionId, []);
    var testCase = new PolicySimulationCase(
        new TrustedPolicyContext(workspace, actor, true, "customer", "read", "support", ["policy-admin"]),
        new TrustedPolicyRow(workspace, actor, "customer", new Dictionary<string, string?> { ["name"] = "Synthetic fixture" }));
    await repository.SaveDraftAsync(version, ct);
    var review = await repository.ReviewAsync(policy, versionId, [testCase], ct);
    if (review.Generation != 0 || review.Cases != 1 || review.BaselineAllowed != 0 || review.CandidateAllowed != 0 ||
        !await repository.ActivateAsync(policy, review.ReviewId, ct))
        throw new InvalidOperationException("Browser policy baseline was not established through review and activation.");

    var active = await repository.GetActiveAsync(policy, ct);
    if (active is null || active.VersionId != versionId || active.Rules.Any() ||
        PolicyEvaluator.Evaluate(active, testCase.Context, testCase.Row).Allowed)
        throw new InvalidOperationException("Browser policy baseline is not the expected immutable default-deny version.");

    await using var connection = await source.OpenConnectionAsync(ct);
    await using var pointer = new NpgsqlCommand("""
        SELECT generation FROM chronicle_gate.policies
        WHERE workspace_id=@workspace AND policy_id=@policy AND active_version_id=@version
        """, connection);
    pointer.Parameters.AddWithValue("workspace", workspace);
    pointer.Parameters.AddWithValue("policy", policy);
    pointer.Parameters.AddWithValue("version", versionId);
    if (await pointer.ExecuteScalarAsync(ct) is not 1L)
        throw new InvalidOperationException("Browser policy baseline should be at generation one.");
}

static void Require(SyntheticOrderResult result, SyntheticOrderState state, int attempts)
{
    if (result.State != state || result.Attempts != attempts || result.Replayed)
        throw new InvalidOperationException("Synthetic browser seed outcome did not match fixture.");
}
