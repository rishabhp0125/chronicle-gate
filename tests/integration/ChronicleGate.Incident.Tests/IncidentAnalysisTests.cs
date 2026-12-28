using System.Text.Json;
using ChronicleGate.Demo.Commerce;
using ChronicleGate.EventProcessor;
using ChronicleGate.IncidentAnalysis;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using ChronicleGate.Replay;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class IncidentAnalysisTests
{
    private static readonly DateTimeOffset Time = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OrderFindingsAreDeterministicAndNeverInventCausalLinksOrDuplicates()
    {
        var order = new ReplayOrderIdentity(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2);
        var correlation = Guid.NewGuid();
        RecordedAttempt Event(int n, FakePaymentMode mode, SyntheticOrderState state,
            Guid? cause, Guid? corr = null) =>
            new(n, n > 1, mode, state,
                new(Guid.NewGuid(), OutboxEventKind.StateChanged, order.OrderId, corr ?? correlation, cause, Time));
        var one = Event(1, FakePaymentMode.Outage, SyntheticOrderState.Pending, null);
        var two = Event(2, FakePaymentMode.Available, SyntheticOrderState.Paid, one.Evidence.EventId);
        var history = SyntheticOrderReducer.Reconstruct(order, [one, two]);
        var report = OrderIncidentAnalyzer.Analyze(history);
        Assert.Equal(JsonSerializer.Serialize(report), JsonSerializer.Serialize(OrderIncidentAnalyzer.Analyze(history)));
        Assert.Equal(2, report.ObservedAttempts);
        var outage = Assert.Single(report.Findings, f => f.Code == FindingCode.SyntheticPaymentOutage);
        Assert.Equal(FindingConfidence.Observed, outage.Confidence);
        Assert.Equal(new[] { one.Evidence.EventId }, outage.EventIds.ToArray());
        Assert.Equal(new[] { one.Evidence.EventId, two.Evidence.EventId },
            Assert.Single(report.Findings, f => f.Code == FindingCode.SyntheticPaymentRecovered).EventIds.ToArray());
        Assert.Equal(FindingConfidence.Observed,
            Assert.Single(report.Findings, f => f.Code == FindingCode.ExplicitRetryReference).Confidence);
        Assert.All(report.Findings, f => Assert.Equal(FindingEvidenceSource.OrderOutbox, f.Source));

        var noLink = SyntheticOrderReducer.Reconstruct(order,
            [one, two with { Evidence = two.Evidence with { CausationId = null } }]);
        var gap = OrderIncidentAnalyzer.Analyze(noLink);
        Assert.DoesNotContain(gap.Findings, f => f.Code == FindingCode.ExplicitRetryReference);
        Assert.Equal(FindingConfidence.Hypothesis,
            Assert.Single(gap.Findings, f => f.Code == FindingCode.PossibleTracePropagationGap).Confidence);
        var mismatched = SyntheticOrderReducer.Reconstruct(order,
            [one, two with { Evidence = two.Evidence with { CorrelationId = Guid.NewGuid() } }]);
        Assert.DoesNotContain(OrderIncidentAnalyzer.Analyze(mismatched).Findings,
            f => f.Code == FindingCode.ExplicitRetryReference);

        var terminalTwo = Event(2, FakePaymentMode.Outage, SyntheticOrderState.Pending, one.Evidence.EventId);
        var terminalThree = Event(3, FakePaymentMode.Outage, SyntheticOrderState.Exhausted, terminalTwo.Evidence.EventId);
        var exhausted = OrderIncidentAnalyzer.Analyze(SyntheticOrderReducer.Reconstruct(order, [one, terminalTwo, terminalThree]));
        Assert.Equal(3, Assert.Single(exhausted.Findings, f => f.Code == FindingCode.RetryBudgetExhausted).EventIds.Count);
        Assert.DoesNotContain(exhausted.Findings, f => f.Code == FindingCode.SyntheticPaymentRecovered);
        var soldOut = OrderIncidentAnalyzer.Analyze(SyntheticOrderReducer.Reconstruct(order,
            [Event(1, FakePaymentMode.Available, SyntheticOrderState.SoldOut, null)]));
        Assert.Equal(FindingCode.InventoryReservationRejected, Assert.Single(soldOut.Findings).Code);
        var healthy = OrderIncidentAnalyzer.Analyze(SyntheticOrderReducer.Reconstruct(order,
            [Event(1, FakePaymentMode.Available, SyntheticOrderState.Paid, null)]));
        Assert.Empty(healthy.Findings);
        // An unfinished prefix does not establish exhaustion or recovery.
        var unfinished = OrderIncidentAnalyzer.Analyze(SyntheticOrderReducer.Reconstruct(order, [one]));
        Assert.Equal(FindingCode.SyntheticPaymentOutage, Assert.Single(unfinished.Findings).Code);
    }

    [Fact]
    public async Task ScopedCommittedEvidenceAndVerifiedJournalProduceBoundedFindings()
    {
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await container.StartAsync(ct);
        var cs = container.GetConnectionString();
        await using var tenant = new TenantMigrationContext(new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var outbox = new OutboxMigrationContext(OutboxMigrationContext.CreateOptions(cs));
        await outbox.Database.MigrateAsync(ct);
        await using var commerceMigration = new CommerceMigrationContext(CommerceMigrationContext.CreateOptions(cs));
        await commerceMigration.Database.MigrateAsync(ct);
        await using var auditMigration = new AuditMigrationContext(AuditMigrationContext.CreateOptions(cs));
        await auditMigration.Database.MigrateAsync(ct);

        await using var source = NpgsqlDataSource.Create(cs);
        await using var setup = await source.OpenConnectionAsync(ct);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var order = Guid.NewGuid();
        var product = Guid.NewGuid();
        var correlation = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.workspaces VALUES (@a,'A'),(@b,'B');
            INSERT INTO chronicle_gate.identities(workspace_id,identity_id,identity_kind,display_name)
            VALUES (@a,@actor,'human','A'),(@b,@actor,'human','B');
            """, setup))
        {
            seed.Parameters.AddWithValue("a", a);
            seed.Parameters.AddWithValue("b", b);
            seed.Parameters.AddWithValue("actor", actor);
            await seed.ExecuteNonQueryAsync(ct);
        }

        var commerceA = new SyntheticCommerce(a, source);
        var commerceB = new SyntheticCommerce(b, source);
        Assert.True(await commerceA.SeedInventoryAsync(product, 5, ct));
        Assert.True(await commerceB.SeedInventoryAsync(product, 0, ct));
        var first = new SyntheticOrderCommand(order, product, 2, Guid.NewGuid(), correlation, null, Time, FakePaymentMode.Outage);
        var second = first with { OperationId = Guid.NewGuid(), CausationId = first.OperationId, Payment = FakePaymentMode.Available };
        Assert.Equal(SyntheticOrderState.Pending, (await commerceA.PlaceAsync(first, ct)).State);
        Assert.Equal(SyntheticOrderState.Paid, (await commerceA.RetryAsync(second, ct)).State);
        Assert.Null(await new OrderIncidentReader(b, source).ReadAsync(order, ct));
        var foreign = first with { OperationId = Guid.NewGuid(), Payment = FakePaymentMode.Available };
        Assert.Equal(SyntheticOrderState.SoldOut, (await commerceB.PlaceAsync(foreign, ct)).State);
        var orderA = Assert.IsType<OrderIncidentReport>(await new OrderIncidentReader(a, source).ReadAsync(order, ct));
        var orderB = Assert.IsType<OrderIncidentReport>(await new OrderIncidentReader(b, source).ReadAsync(order, ct));
        Assert.Contains(orderA.Findings, f => f.Code == FindingCode.SyntheticPaymentRecovered);
        Assert.DoesNotContain(orderA.Findings.SelectMany(f => f.EventIds), id => id == foreign.OperationId);
        Assert.Equal(new[] { foreign.OperationId }, Assert.Single(orderB.Findings).EventIds.ToArray());
        Assert.Equal(3, await commerceA.ReadStockAsync(product, ct));
        Assert.Equal(0, await commerceB.ReadStockAsync(product, ct));

        var resource = Guid.NewGuid();
        var policy = Guid.NewGuid();
        var allowed = new AuditEvent(Guid.NewGuid(), AuditKind.AccessDecision, AuditOutcome.Allowed, actor,
            resource, policy, correlation, null, null, null, Time);
        var denied = allowed with { EventId = Guid.NewGuid(), Outcome = AuditOutcome.Denied, PolicyVersionId = Guid.NewGuid() };
        var unrelated = denied with { EventId = Guid.NewGuid(), ResourceId = Guid.NewGuid() };
        var foreignDenial = denied with { EventId = Guid.NewGuid() };
        async Task Append(Guid workspace, params AuditEvent[] items)
        {
            await using var connection = await source.OpenConnectionAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            foreach (var item in items)
                Assert.True(await new AuditJournal(workspace).AppendAsync(tx, item, ct));
            await tx.CommitAsync(ct);
        }
        await Append(a, allowed, denied, unrelated);
        await Append(b, foreignDenial);
        var readerA = new AuditIncidentReader(a, source);
        var report = await readerA.ReadAsync(resource, ct: ct);
        Assert.Equal(AuditFindingStatus.Complete, report.Status);
        Assert.Equal(AuditIntegrity.Verified, report.Integrity);
        var observed = Assert.Single(report.Findings, f => f.Code == FindingCode.AccessDenied);
        Assert.Equal(FindingConfidence.Observed, observed.Confidence);
        Assert.Equal(new[] { denied.EventId }, observed.EventIds.ToArray());
        var hypothesis = Assert.Single(report.Findings, f => f.Code == FindingCode.PossiblePolicyRegression);
        Assert.Equal(FindingConfidence.Hypothesis, hypothesis.Confidence);
        Assert.Equal(new[] { allowed.EventId, denied.EventId }, hypothesis.EventIds.ToArray());
        Assert.All(report.Findings, f => Assert.Equal(FindingEvidenceSource.AuditJournal, f.Source));
        var other = await new AuditIncidentReader(b, source).ReadAsync(resource, ct: ct);
        Assert.Equal(new[] { foreignDenial.EventId }, Assert.Single(other.Findings).EventIds.ToArray());
        Assert.Empty((await readerA.ReadAsync(Guid.NewGuid(), ct: ct)).Findings);
        var limited = await readerA.ReadAsync(resource, maxEvidence: 1, ct: ct);
        Assert.Equal(AuditFindingStatus.EvidenceLimitReached, limited.Status);
        Assert.Empty(limited.Findings);
        var unverified = await readerA.ReadAsync(resource, maxVerification: 2, ct: ct);
        Assert.Equal(AuditFindingStatus.IntegrityUnverified, unverified.Status);
        Assert.Equal(AuditIntegrity.LimitExceeded, unverified.Integrity);
        Assert.Empty(unverified.Findings);
        var absent = await new AuditIncidentReader(Guid.NewGuid(), source).ReadAsync(resource, ct: ct);
        Assert.Equal(AuditIntegrity.Invalid, absent.Integrity);
        Assert.Empty(absent.Findings);

        // Disposable fixture: privileged tampering must suppress findings, not become new evidence.
        await using (var tamper = new NpgsqlCommand("""
            ALTER TABLE chronicle_gate.audit_records DISABLE TRIGGER audit_records_append_only;
            UPDATE chronicle_gate.audit_records SET outcome=1 WHERE workspace_id=@a AND sequence=2;
            ALTER TABLE chronicle_gate.audit_records ENABLE TRIGGER audit_records_append_only;
            """, setup))
        {
            tamper.Parameters.AddWithValue("a", a);
            await tamper.ExecuteNonQueryAsync(ct);
        }
        var invalid = await readerA.ReadAsync(resource, ct: ct);
        Assert.Equal(AuditIntegrity.Invalid, invalid.Integrity);
        Assert.Equal(AuditFindingStatus.IntegrityUnverified, invalid.Status);
        Assert.Empty(invalid.Findings);
        Assert.Equal(AuditIntegrity.Verified, (await new AuditIncidentReader(b, source).ReadAsync(resource, ct: ct)).Integrity);
    }
}
