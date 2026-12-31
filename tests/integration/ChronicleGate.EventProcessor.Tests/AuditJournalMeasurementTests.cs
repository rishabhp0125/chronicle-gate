using System.Diagnostics;
using ChronicleGate.EventProcessor;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;
using Xunit.Abstractions;

namespace ChronicleGate.Tests;

public sealed class AuditJournalMeasurementTests(ITestOutputHelper output)
{
    private const int EventsPerTrial = 64;
    private const string TraceId = "abcdef00000000000000000000000001";
    private const string SpanId = "abcdef0000000001";

    [Fact]
    public async Task MeasureBoundedCommittedAuditEventsAndVerifyEachTenantChain()
    {
        // Disposable local PostgreSQL only. No remotely supplied connection string.
        await using var container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
        await container.StartAsync();
        string cs = container.GetConnectionString();
        await using var tenant = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync();
        await using var migration = new AuditMigrationContext(AuditMigrationContext.CreateOptions(cs));
        await migration.Database.MigrateAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        var workspaces = new[] { Guid.NewGuid(), Guid.NewGuid() };
        // Reuse exact synthetic event IDs across distinct workspaces to exercise
        // scoped deduplication. Each trial starts with an empty journal.
        var fixtures = Enumerable.Range(0, EventsPerTrial).Select(i => new AuditEvent(
            Guid.NewGuid(), AuditKind.AccessDecision, AuditOutcome.Denied, null,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, TraceId, SpanId,
            DateTimeOffset.UnixEpoch.AddSeconds(i + 1))).ToArray();

        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(ct);
        await using (var seed = new NpgsqlCommand(
            "INSERT INTO chronicle_gate.workspaces VALUES (@a,'Synthetic measurement A'),(@b,'Synthetic measurement B')",
            connection))
        {
            seed.Parameters.AddWithValue("a", workspaces[0]);
            seed.Parameters.AddWithValue("b", workspaces[1]);
            await seed.ExecuteNonQueryAsync(ct);
        }

        var measurements = new List<(double DurationSeconds, double MeanMs, double P95Ms, double MaxMs)>();
        foreach (var workspace in workspaces)
        {
            var journal = new AuditJournal(workspace);
            Assert.Equal(new AuditVerification(AuditIntegrity.Verified, 0), await VerifyAsync(journal));

            var durations = new double[EventsPerTrial];
            int committed = 0;
            var trialStart = Stopwatch.GetTimestamp();
            // Time each real append and commit in its own transaction, sequentially
            // on an already-open connection; fixture generation/setup are excluded.
            for (int i = 0; i < fixtures.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                if (await AppendAndCommitAsync(journal, fixtures[i]))
                    committed++;
                durations[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            double seconds = Stopwatch.GetElapsedTime(trialStart).TotalSeconds;
            Assert.Equal(EventsPerTrial, committed);
            Assert.True(double.IsFinite(seconds) && seconds > 0);
            Assert.All(durations, d => Assert.True(double.IsFinite(d) && d >= 0));
            Array.Sort(durations);
            // Nearest-rank p95, including transaction creation, append and commit.
            var p95 = durations[(int)Math.Ceiling(0.95 * durations.Length) - 1];
            measurements.Add((seconds, durations.Average(), p95, durations[^1]));

            // Retry and invalid metadata checks are outside the timed workload.
            Assert.False(await AppendAndCommitAsync(journal, fixtures[0]));
            await using (var tx = await connection.BeginTransactionAsync(ct))
            {
                var invalid = fixtures[0] with
                {
                    EventId = Guid.NewGuid(),
                    TraceId = "synthetic-private-text-not-a-trace"
                };
                await Assert.ThrowsAsync<ArgumentException>(() => journal.AppendAsync(tx, invalid, ct));
                await tx.RollbackAsync(ct);
            }
            Assert.Equal(new AuditVerification(AuditIntegrity.Verified, EventsPerTrial), await VerifyAsync(journal));
        }

        // Verify persisted metadata and exact row order after both trials. Invalid
        // metadata and retries must not create extra rows in either workspace.
        foreach (var workspace in workspaces)
        {
            await using var cmd = new NpgsqlCommand("""
                SELECT sequence,event_id,kind,outcome,trace_id,span_id
                FROM chronicle_gate.audit_records WHERE workspace_id=@w ORDER BY sequence
                """, connection);
            cmd.Parameters.AddWithValue("w", workspace);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            int row = 0;
            while (await reader.ReadAsync(ct))
            {
                Assert.True(row < EventsPerTrial);
                Assert.Equal(row + 1L, reader.GetInt64(0));
                Assert.True(reader.GetGuid(1) == fixtures[row].EventId);
                Assert.Equal((int)fixtures[row].Kind, reader.GetInt32(2));
                Assert.Equal((int)fixtures[row].Outcome, reader.GetInt32(3));
                // Never print metadata values, even on assertion failure.
                Assert.True(reader.GetString(4) == TraceId && reader.GetString(5) == SpanId);
                row++;
            }
            Assert.Equal(EventsPerTrial, row);
        }

        // Emit aggregates only after correctness checks for both trials. No IDs,
        // metadata, connection settings, database contents or credentials are output.
        for (int i = 0; i < measurements.Count; i++)
        {
            var m = measurements[i];
            double rate = EventsPerTrial / m.DurationSeconds;
            Assert.True(double.IsFinite(rate));
            output.WriteLine(FormattableString.Invariant(
                $"CG_AUDIT_BENCHMARK trial={i + 1} committed_events={EventsPerTrial} duration_s={m.DurationSeconds:F6} events_per_s={rate:F2} mean_ms={m.MeanMs:F3} p95_ms={m.P95Ms:F3} max_ms={m.MaxMs:F3} errors=0"));
        }

        async Task<bool> AppendAndCommitAsync(AuditJournal journal, AuditEvent value)
        {
            await using var tx = await connection.BeginTransactionAsync(ct);
            bool appended = await journal.AppendAsync(tx, value, ct);
            await tx.CommitAsync(ct);
            return appended;
        }

        async Task<AuditVerification> VerifyAsync(AuditJournal journal)
        {
            await using var tx = await connection.BeginTransactionAsync(ct);
            var verification = await journal.VerifyAsync(tx, ct: ct);
            await tx.CommitAsync(ct);
            return verification;
        }
    }
}
