using ChronicleGate.DeveloperSdk;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace ChronicleGate.Demo.Commerce;

public enum SyntheticCommerceScenario { DuplicateOrder, PaymentOutage }

public sealed record ScenarioStep(string Name, SyntheticOrderResult Outcome, int? Stock);
public sealed record ScenarioAssertion(string Name, string Expected, string Observed)
{
    public bool Passed => Expected == Observed;
}
public sealed record CommerceScenarioResult(Guid RunId, SyntheticCommerceScenario Scenario,
    Guid ProductId, IReadOnlyList<ScenarioStep> Steps, IReadOnlyList<ScenarioAssertion> Assertions)
{
    public bool Passed => Assertions.Count > 0 && Assertions.All(x => x.Passed);
}

/// <summary>
/// Internal, deterministic, synthetic-only fixture orchestration. A trusted caller must authorize
/// the workspace, action and demo session, enforce creation/rate/retention limits and supply a new
/// run ID. No public endpoint, payment, broker, customer or other external action.
/// </summary>
public sealed class SyntheticScenarioController
{
    private readonly Guid workspace;
    private readonly NpgsqlDataSource source;
    private readonly SyntheticCommerce commerce;

    public SyntheticScenarioController(Guid authorizedWorkspaceId, NpgsqlDataSource source)
    {
        commerce = new SyntheticCommerce(authorizedWorkspaceId, source);
        workspace = authorizedWorkspaceId;
        this.source = source;
    }

    public async Task<CommerceScenarioResult> RunAsync(Guid runId, SyntheticCommerceScenario scenario,
        CancellationToken cancellationToken = default)
    {
        if (runId == Guid.Empty || !Enum.IsDefined(scenario)) throw new ArgumentException("Invalid scenario run.");
        var ct = cancellationToken;
        Guid Id(string label) => new(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"chronicle-gate:commerce:v1:{workspace:N}:{runId:N}:{scenario}:{label}")).AsSpan(0, 16));
        var product = Id("product");
        var correlation = Id("correlation");
        // Fresh actual run context; deterministic fixture/event references remain unchanged.
        // Only committed, non-replayed operation spans are eligible as observed causes.
        var root = TraceEnvelope.Start(correlation, recorded: true);
        var observed = new Dictionary<Guid, TraceEnvelope>();
        // Synthetic logical time, not the real execution start time.
        var epoch = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        const int initialStock = 5;
        if (!await commerce.SeedInventoryAsync(product, initialStock, ct))
            throw new InvalidOperationException("Scenario already started. A new run ID is required.");

        var steps = new List<ScenarioStep>();
        var checks = new List<ScenarioAssertion>();
        void Check(string name, object expected, object? observed) =>
            checks.Add(new(name, expected.ToString()!, observed?.ToString() ?? "(missing)"));
        SyntheticOrderCommand Command(string order, string operation, int seconds, FakePaymentMode mode,
            Guid? cause = null)
        {
            TraceEnvelope trace;
            if (cause is Guid prior)
            {
                if (!observed.TryGetValue(prior, out var parent))
                    throw new InvalidOperationException("Synthetic cause has no observed effect.");
                trace = parent.Child(prior);
            }
            else
            {
                // The registered run is the observed local call boundary, not a persisted event.
                if (!TraceEnvelope.TryContinue(root.Headers()[TraceEnvelope.TraceParentHeader],
                        correlation.ToString("D"), null, out var local) || local is null)
                    throw new InvalidOperationException("Synthetic trace context invalid.");
                trace = local;
            }
            return new(Id(order), product, 2, Id(operation), correlation, cause, epoch.AddSeconds(seconds), mode, trace);
        }

        async Task Step(string name, SyntheticOrderCommand command, bool retry,
            SyntheticOrderState state, int attempts, bool replayed, int stock)
        {
            var result = retry ? await commerce.RetryAsync(command, ct) : await commerce.PlaceAsync(command, ct);
            if (!result.Replayed && command.Trace is { } trace)
                observed.Add(command.OperationId, trace);
            var observedStock = await commerce.ReadStockAsync(product, ct);
            steps.Add(new(name, result, observedStock));
            Check(name + "/state", state, result.State);
            Check(name + "/attempts", attempts, result.Attempts);
            Check(name + "/replayed", replayed, result.Replayed);
            Check(name + "/stock", stock, observedStock);
        }

        // Check the final order row, actual persisted receipts and matching event metadata, not just
        // the return value of the fixture call. Reads are scoped by trusted workspace and fixture ID.
        async Task VerifyOrder(string label, Guid order, SyntheticOrderState state, params SyntheticOrderCommand[] effects)
        {
            await using var connection = await source.OpenConnectionAsync(ct);
            NpgsqlCommand Query(string sql)
            {
                var query = new NpgsqlCommand(sql, connection);
                query.Parameters.AddWithValue("workspace", workspace);
                query.Parameters.AddWithValue("order", order);
                return query;
            }

            await using (var query = Query("""
                SELECT state,attempts FROM chronicle_gate.demo_orders
                WHERE workspace_id=@workspace AND order_id=@order
                """))
            await using (var reader = await query.ExecuteReaderAsync(ct))
            {
                var found = await reader.ReadAsync(ct);
                Check(label + "/stored-state", state, found ? reader.GetString(0) : null);
                Check(label + "/stored-attempts", effects.Length, found ? reader.GetInt32(1) : null);
            }

            await using (var query = Query("""
                SELECT count(*) FROM chronicle_gate.demo_payment_attempts
                WHERE workspace_id=@workspace AND order_id=@order
                """))
                Check(label + "/receipt-count", effects.Length, await query.ExecuteScalarAsync(ct));

            // Include all state events for this isolated order; reject missing/extra or mismatched
            // correlations/causations. Only read the bounded expected count plus one extra row.
            await using var events = Query("""
                SELECT event_id,correlation_id,causation_id,occurred_at,event_kind,trace_parent
                FROM chronicle_gate.outbox WHERE workspace_id=@workspace AND resource_id=@order
                ORDER BY occurred_at,event_id LIMIT 4
                """);
            await using var rows = await events.ExecuteReaderAsync(ct);
            var index = 0;
            while (await rows.ReadAsync(ct))
            {
                if (index < effects.Length)
                {
                    var effect = effects[index];
                    var prefix = $"{label}/event-{index + 1}";
                    Check(prefix + "/id", effect.OperationId, rows.GetGuid(0));
                    Check(prefix + "/correlation", correlation, rows.GetGuid(1));
                    Check(prefix + "/cause", (object?)effect.CausationId ?? "(missing)",
                        rows.IsDBNull(2) ? null : rows.GetGuid(2));
                    Check(prefix + "/kind", "StateChanged", rows.GetString(4));
                    Check(prefix + "/traceparent", effect.Trace!.Headers()[TraceEnvelope.TraceParentHeader],
                        rows.IsDBNull(5) ? null : rows.GetString(5));
                    Check(prefix + "/logical-time", effect.OccurredAt.UtcTicks,
                        rows.GetFieldValue<DateTimeOffset>(3).UtcTicks);
                }
                index++;
            }
            Check(label + "/event-count", effects.Length, index);
        }

        if (scenario == SyntheticCommerceScenario.DuplicateOrder)
        {
            var first = Command("order", "place", 0, FakePaymentMode.Available);
            await Step("place", first, false, SyntheticOrderState.Paid, 1, false, 3);
            await Step("exact-redelivery", first, false, SyntheticOrderState.Paid, 1, true, 3);
            await Step("new-operation-redelivery", first with { OperationId = Id("redeliver") },
                false, SyntheticOrderState.Paid, 1, true, 3);
            await VerifyOrder("duplicate", first.OrderId, SyntheticOrderState.Paid, first);
        }
        else
        {
            var failed = Command("recoverable", "outage", 0, FakePaymentMode.Outage);
            await Step("initial-outage", failed, false, SyntheticOrderState.Pending, 1, false, 5);
            var recovered = Command("recoverable", "recovery", 1, FakePaymentMode.Available, failed.OperationId);
            await Step("recovery", recovered, true, SyntheticOrderState.Paid, 2, false, 3);
            await Step("recovery-redelivery", recovered, true, SyntheticOrderState.Paid, 2, true, 3);
            await VerifyOrder("recovered", failed.OrderId, SyntheticOrderState.Paid, failed, recovered);

            var first = Command("terminal", "terminal-first", 2, FakePaymentMode.Outage);
            await Step("permanent-outage", first, false, SyntheticOrderState.Pending, 1, false, 3);
            var second = Command("terminal", "terminal-second", 3, FakePaymentMode.Outage, first.OperationId);
            await Step("bounded-retry", second, true, SyntheticOrderState.Pending, 2, false, 3);
            var third = Command("terminal", "terminal-third", 4, FakePaymentMode.Outage, second.OperationId);
            await Step("exhausted", third, true, SyntheticOrderState.Exhausted, 3, false, 3);
            var late = Command("terminal", "late-recovery", 5, FakePaymentMode.Available, third.OperationId);
            await Step("late-recovery-rejected", late, true, SyntheticOrderState.Exhausted, 3, true, 3);
            await VerifyOrder("exhausted", first.OrderId, SyntheticOrderState.Exhausted, first, second, third);
        }
        return new(runId, scenario, product, steps.AsReadOnly(), checks.AsReadOnly());
    }
}
