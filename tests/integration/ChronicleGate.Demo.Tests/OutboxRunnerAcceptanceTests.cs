using System.Diagnostics;
using System.Globalization;
using ChronicleGate.Demo.Commerce;
using ChronicleGate.Outbox;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;
using Xunit.Abstractions;

namespace ChronicleGate.Demo.Tests;

public sealed class OutboxRunnerAcceptanceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RealLocalRunnerProcessesScopedCommerceEventsInBothModes()
    {
        var runnerDll = FindBuiltRunner();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = deadline.Token;
        await using var pg = new PostgreSqlBuilder().WithImage(CommerceTestImages.Postgres).Build();
        await using var rabbit = new RabbitMqBuilder().WithImage(CommerceTestImages.RabbitMq).Build();
        await Task.WhenAll(pg.StartAsync(ct), rabbit.StartAsync(ct));

        // Only use endpoints yielded by the disposable containers, and refuse remote
        // Docker hosts. Never reinterpret a remote hostname as a local target.
        var pgSettings = new NpgsqlConnectionStringBuilder(pg.GetConnectionString());
        Assert.True(IsLocalHost(pgSettings.Host), "Test requires a local Docker PostgreSQL endpoint.");
        pgSettings.Host = "127.0.0.1";
        var broker = new UriBuilder(rabbit.GetConnectionString());
        Assert.True(IsLocalHost(broker.Host), "Test requires a local Docker RabbitMQ endpoint.");
        broker.Host = "127.0.0.1";
        var cs = pgSettings.ConnectionString;
        var brokerUri = broker.Uri.AbsoluteUri;

        await using var tenant = new TenantMigrationContext(
            new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(cs).Options);
        await tenant.Database.MigrateAsync(ct);
        await using var outbox = new OutboxMigrationContext(OutboxMigrationContext.CreateOptions(cs));
        await outbox.Database.MigrateAsync(ct);
        await using var commerce = new CommerceMigrationContext(CommerceMigrationContext.CreateOptions(cs));
        await commerce.Database.MigrateAsync(ct);
        await using var source = NpgsqlDataSource.Create(cs);
        await using var connection = await source.OpenConnectionAsync(ct);

        async Task Seed(Guid workspace, int runs)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO chronicle_gate.workspaces VALUES (@workspace,'Synthetic runner test')
                """, connection);
            command.Parameters.AddWithValue("workspace", workspace);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
            for (var i = 0; i < runs; i++)
            {
                var result = await new SyntheticScenarioController(workspace, source)
                    .RunAsync(Guid.NewGuid(), SyntheticCommerceScenario.PaymentOutage, ct);
                Assert.True(result.Passed, "Synthetic commerce setup failed.");
            }
        }

        async Task<(long Total, long Delivered, long Receipts, long DeadOrLeased, long Traced)> State(Guid workspace)
        {
            await using var query = new NpgsqlCommand("""
                SELECT
                    (SELECT count(*) FROM chronicle_gate.outbox WHERE workspace_id=@workspace),
                    (SELECT count(*) FROM chronicle_gate.outbox
                        WHERE workspace_id=@workspace AND delivered_at IS NOT NULL),
                    (SELECT count(*) FROM chronicle_gate.outbox_receipts
                        WHERE workspace_id=@workspace AND consumer_key=@consumer),
                    (SELECT count(*) FROM chronicle_gate.outbox
                        WHERE workspace_id=@workspace AND (dead_at IS NOT NULL OR lease_token IS NOT NULL)),
                    (SELECT count(*) FROM chronicle_gate.outbox_receipts
                        WHERE workspace_id=@workspace AND consumer_key=@consumer AND consumer_trace_parent IS NOT NULL)
                """, connection);
            query.Parameters.AddWithValue("workspace", workspace);
            query.Parameters.AddWithValue("consumer", OutboxEventCountProjection.ConsumerKey);
            await using var reader = await query.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                reader.GetInt64(4));
        }

        async Task<IReadOnlyDictionary<OutboxEventKind, long>> Projection(Guid workspace)
        {
            await using var tx = await connection.BeginTransactionAsync(ct);
            var result = await new OutboxEventCountProjection(workspace).ReadAsync(tx, ct);
            await tx.CommitAsync(ct);
            return result;
        }

        async Task<List<(Guid EventId, DateTimeOffset ReceivedAt, string TraceParent)>> Receipts(Guid workspace)
        {
            await using var query = new NpgsqlCommand("""
                SELECT event_id,received_at,consumer_trace_parent FROM chronicle_gate.outbox_receipts
                    WHERE workspace_id=@workspace AND consumer_key=@consumer ORDER BY event_id
                """, connection);
            query.Parameters.AddWithValue("workspace", workspace);
            query.Parameters.AddWithValue("consumer", OutboxEventCountProjection.ConsumerKey);
            await using var reader = await query.ExecuteReaderAsync(ct);
            var result = new List<(Guid, DateTimeOffset, string)>();
            while (await reader.ReadAsync(ct))
                result.Add((reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetString(2)));
            return result;
        }

        async Task AssertProcessed(Guid workspace)
        {
            Assert.Equal((10L, 10L, 10L, 0L, 10L), await State(workspace));
            var count = Assert.Single(await Projection(workspace));
            Assert.Equal(OutboxEventKind.StateChanged, count.Key);
            Assert.Equal(10L, count.Value);
        }

        async Task AssertControl(Guid workspace)
        {
            Assert.Equal((5L, 0L, 0L, 0L, 0L), await State(workspace));
            Assert.Empty(await Projection(workspace));
        }

        foreach (var mode in new[] { "rabbitmq", "consolidated" })
        {
            for (var trial = 1; trial <= 2; trial++)
            {
                // Fresh workspaces per trial: two real payment outage scenarios in each
                // selected workspace produce ten committed events; the control stays pending.
                var a = Guid.NewGuid();
                var b = Guid.NewGuid();
                var control = Guid.NewGuid();
                await Seed(a, 2);
                await Seed(b, 2);
                await Seed(control, 1);
                Assert.Equal((10L, 0L, 0L, 0L, 0L), await State(a));
                Assert.Equal((10L, 0L, 0L, 0L, 0L), await State(b));
                Assert.Empty(await Projection(a));
                Assert.Empty(await Projection(b));
                await AssertControl(control);

                var elapsed = await RunCli(runnerDll, mode, cs, brokerUri, a, b, rounds: 2, ct);
                await AssertProcessed(a);
                await AssertProcessed(b);
                await AssertControl(control);
                var receiptsA = await Receipts(a);
                var receiptsB = await Receipts(b);

                // A second executable invocation performs only empty passes. The
                // receipts, projections and pending foreign workspace are unchanged.
                await RunCli(runnerDll, mode, cs, brokerUri, a, b, rounds: 1, ct);
                await AssertProcessed(a);
                await AssertProcessed(b);
                await AssertControl(control);
                Assert.Equal(receiptsA, await Receipts(a));
                Assert.Equal(receiptsB, await Receipts(b));

                // Count only verified durable receipts. Timing includes startup, the
                // inter-round wait and dispatch; excludes seeding and verification.
                var verified = receiptsA.Count + receiptsB.Count;
                Assert.Equal(20, verified);
                Assert.True(elapsed.TotalSeconds > 0);
                output.WriteLine(FormattableString.Invariant(
                    $"CG_OUTBOX_MEASUREMENT mode={mode} trial={trial} workspaces=2 events={verified} rounds=2 seconds={elapsed.TotalSeconds:F6} receipts_per_second={verified / elapsed.TotalSeconds:F3}"));
            }
        }
    }

    private static bool IsLocalHost(string? host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1";

    private static string FindBuiltRunner()
    {
        // The test project references the runner for build ordering only. Execute
        // the repo-built binary, not an environment-supplied executable path.
        var outputDir = new DirectoryInfo(AppContext.BaseDirectory);
        var config = outputDir.Parent?.Name;
        Assert.True(config is "Debug" or "Release", "Expected normal .NET test build configuration.");
        for (DirectoryInfo? dir = outputDir; dir is not null; dir = dir.Parent)
        {
            var runnerProject = Path.Combine(dir.FullName, "infrastructure", "outbox-runner");
            if (!File.Exists(Path.Combine(runnerProject, "OutboxRunner.csproj"))) continue;
            var dll = Path.Combine(runnerProject, "bin", config!, "net10.0", "OutboxRunner.dll");
            Assert.True(File.Exists(dll), "Repository-built local runner DLL is missing.");
            return dll;
        }
        throw new InvalidOperationException("Repository-local runner project is missing.");
    }

    private static async Task<TimeSpan> RunCli(string dll, string mode, string cs,
        string brokerUri, Guid a, Guid b, int rounds, CancellationToken ct)
    {
        var info = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        info.ArgumentList.Add(dll);
        foreach (var name in info.Environment.Keys.Where(k =>
            k.StartsWith("CG_OUTBOX", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(name);
        info.Environment["CG_OUTBOX_LOCAL_ONLY"] = "YES";
        info.Environment["CG_OUTBOX_MODE"] = mode;
        info.Environment["CG_OUTBOX_WORKSPACES"] = $"{a:D},{b:D}";
        info.Environment["CG_OUTBOX_ROUNDS"] = rounds.ToString(CultureInfo.InvariantCulture);
        info.Environment["CG_OUTBOX_PASS_LIMIT"] = "5";
        info.Environment["CG_OUTBOX_POSTGRES"] = cs;
        if (mode == "rabbitmq") info.Environment["CG_OUTBOX_RABBITMQ"] = brokerUri;

        using var process = new Process { StartInfo = info };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(50));
        var watch = Stopwatch.StartNew();
        Assert.True(process.Start(), "Could not start the repository-built local runner.");
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            watch.Stop();
            var expected = $"Outbox schedule: Completed; rounds={rounds}; passes={2 * rounds}; failed=0" + Environment.NewLine;
            // Do not include captured streams, process environment, arguments, or IDs
            // in assertion failures. The positive run permits only aggregate counters.
            var actualOut = await stdout;
            var actualErr = await stderr;
            Assert.True(process.ExitCode == 0 && actualOut == expected && actualErr.Length == 0,
                "Local runner did not exit successfully with the expected sanitized counters.");
            return watch.Elapsed;
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("Local runner exceeded its bounded test deadline.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(cleanup.Token);
            }
        }
    }
}
