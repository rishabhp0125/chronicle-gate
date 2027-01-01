# Transactional outbox foundation (CG-06a/b/c/d/e)

This narrow .NET component appends typed reference-only metadata to PostgreSQL inside the caller's existing transaction, so the caller can commit or roll back state and the outbox together. A fixed workspace from verified server authorization scopes every operation; the database rejects unknown workspaces and uses a composite workspace/event primary key. Identical event retries are no-ops; conflicting event IDs are rejected. No arbitrary payload, raw secrets, private values, or external side effects are supported.

For a disposable development database, explicitly migrate the tenant context first and then `OutboxMigrationContext` using its `CreateOptions` factory for independent migration history. Outbox migration down must precede tenant migration down; never roll back production data by default. No automatic migration occurs at gateway startup.

## Delivery bookkeeping

`TransactionalOutbox.ReadBatchAsync` remains for inspecting metadata, not for claiming delivery. `OutboxDispatch.ClaimAsync` claims at most 100 due rows for a trusted workspace using PostgreSQL row locks and SKIP LOCKED. Commit the claim transaction before publishing. A 30-second lease and per-batch unguessable token fence acknowledgement or retry per event; stale/expired/foreign tokens cannot change state. Use a fresh transaction for acknowledgement or retry. Retries wait 1–300 seconds, with five total attempts; a fifth failure or exhausted expired lease becomes terminal (dead). Claiming sweeps at most one bounded batch of exhausted leases. An expired nonterminal claim can be recovered by another worker. Database time controls all delivery deadlines. Dead records and received-event metadata remain stored for now; retention and operational inspection are pending.

Delivery is at least once, not exactly once: if a worker crashes after publishing but before acknowledgement, another worker can publish the same event. `TryRecordReceiptAsync` records a bounded consumer key and composite event ID inside the consumer's caller transaction; the caller must skip duplicate effects when false and commit receipt plus database-only effect atomically. This receipt requires the outbox row in the same database; external consumers will need their own durable inbox. Do not send the lease token as event payload or expose it to clients.

## RabbitMQ transport primitive

`RabbitMqOutboxTransport` is a bounded operator-configured adapter; it does not start workers or poll automatically. Construct it only for an authorized, provisioned workspace and a trusted local broker URI (secure configuration for future deployment, never request input). It uses a durable workspace-specific queue, at most 1,000 queued messages and 2 MiB with reject-publish overflow, persistent reference-only messages at most 1 KiB, mandatory routing and tracked publisher confirms. Do not acknowledge the database outbox event until the publish returns successfully; failed or uncertain publishes may duplicate and require the database lease/retry process. Operations have a ten-second cooperative cancellation deadline, with bounded connection/continuation timeouts.

`ConsumeOneAsync` fetches at most one delivery without auto-ack. It rejects malformed, oversized, or wrong-workspace wire envelopes without requeue; valid events are acknowledged only after the callback completes. A callback must commit receipt plus database effect atomically before returning. A failed callback leaves the delivery unacknowledged for redelivery; callers must avoid hot retry loops. Queue names are not an authorization boundary: deploy with restricted broker accounts and a bounded operator-approved workspace list, not an untrusted queue creation API. A production dead-letter policy, retention and consumer retry scheduling are still pending.

## Single-operation pump

`OutboxDeliveryPump` composes the lease and confirmed transport for a trusted fixed workspace and operator-managed PostgreSQL data source and broker URI. Each `DispatchOneAsync` claims and commits at most one due event, publishes outside the database transaction, then completes the claim in a fresh transaction only after confirmation. A failed/uncertain publish requests a bounded exponential retry (2–32 seconds); the existing five-attempt limit and database lease fencing remain authoritative. Cancellation or database failure leaves the lease recoverable. A 25-second cooperative deadline bounds the operation; do not run a hot polling loop. Results distinguish empty, confirmed, retry scheduled, terminal failure, and lease loss.

`ConsumeOneAsync` uses registered database-only callbacks, holding the PostgreSQL receipt and effect in one transaction before broker acknowledgement. Broker data is not trusted: exact persisted event metadata must match the fixed workspace and event ID; unknown or mismatched metadata is rejected without invoking business code. A database failure or callback failure propagates, rolls back, and leaves the broker message eligible for redelivery. Duplicates skip the effect. The callback is a trusted server implementation, not a public extension API, and must never commit independently or call external systems; workspace filtering remains its responsibility. Automatic consumer scheduling/backoff and a durable broker poison-message policy are not configured yet. One consumer projection key per queue is expected; independent fan-out would require separate queues.

Run real PostgreSQL and RabbitMQ integration tests with Docker and .NET 10:

`dotnet test tests/integration/ChronicleGate.Outbox.Tests/ChronicleGate.Outbox.Tests.csproj -c Release`

## Bounded worker and consolidated profile

`OutboxWorker.RabbitMq(workspaceId, database, brokerUri)` composes the delivery pump with the registered `event-count-v1` database-only projection. Its `RunPassAsync(limit)` permits 1–10 iterations, one claim and one consume per iteration, a cooperative 30-second total deadline and a single simultaneous pass per instance. Empty work stops early; failed dispatch or processing stops after the bounded iteration. Failure output is sanitized. The result counters are per-pass operation outcomes, not unique event totals. No background loop or app startup registration is enabled here. A future scheduler must use a fixed approved workspace registry, backoff on failure and stop/alert on repeated consumer failures; broker poison-message handling and retention remain pending.

Apply the `OutboxEventCounts` migration before invoking a worker. Its projection stores at most three aggregate rows per workspace (one per fixed event kind); it increments only after inserting a durable receipt, in the same transaction. Duplicate messages therefore cannot increment the count. `OutboxEventCountProjection.ReadAsync` is a trusted internal scoped read, not a public metrics API. It counts successfully processed events, not historically backfilled records. No payloads, secret values, or external service effects are stored or emitted.

Explicitly select `OutboxWorker.Consolidated(workspaceId, database)` when the consolidated free profile has no broker. It claims and commits an attempt, then commits receipt, aggregate increment and fenced acknowledgement together in a fresh PostgreSQL transaction. A failed transaction leaves no partial receipt or projection; a separate lease-fenced retry preserves the five-attempt bound. The mode is operator-configured, never automatic failover during outages, and must remain fixed for a provisioned workspace. Do not switch a live workspace from RabbitMQ to consolidated mode without a separately verified queue drain/reconciliation plan.

This projection intentionally reads PostgreSQL directly with no in-process or Redis cache; there is no cache coherence or transient state assumption in the consolidated profile. Full-local RabbitMQ/Redis infrastructure remains the target, with separate Redis policy/transient-state integration and bounded fallback for those future paths still pending. Both modes are tested against real disposable containers; no hosted broker, hosted worker, or additional provider resource is enabled here.

Remaining CG-06: connect transactional append to authorized state actions, register bounded application scheduling with failure backoff, add operational dead-letter/retention and Redis policy/transient-state integration. No external effects or deployed transport are claimed.

## Trace context (CG-07 transport slice)

Apply the additive `OutboxTrace` migration before deploying the updated transport. Existing rows and older messages without traceparent remain readable; null is omitted on the wire. A traced event carries just the validated version-00 W3C traceparent (55 characters, nonzero lowercase IDs and supported flags), plus its existing correlation and causation references. No arbitrary baggage or tracestate. Producers must derive the identifiers from their authenticated local `TraceEnvelope` and authorized workspace. Retry equality, claim and wire metadata include the traceparent; the pump rejects a valid-looking but different broker trace before a receipt or effect. In a trusted pump callback, `event.TryContinueTrace(out var child)` continues the producer span, creating a new local span with the delivered event as causation. It returns false for legacy events. These references are not proof of authorization or causality. Deploy producer and consumer code together before emitting traced messages: older strict consumers reject the additive wire member. Do not roll back a migration with traced rows without an explicit data-loss plan.

Real disposable PostgreSQL/RabbitMQ tests cover this boundary. App-wide producer instrumentation and live distributed-service demo are still pending.

## Durable consumer receipt trace (CG-07)

Apply the additive `OutboxReceiptTrace` migration after `OutboxTrace`. On a successful new receipt, the database derives a consumer child traceparent from the persisted producer trace in the same workspace: same trace ID and flags, a fresh distinct server-generated span ID. The receipt's event ID is the consumer causation reference; producer span and correlation ID are available by joining the outbox on **both workspace and event IDs**. This is evidence of the committed registered database effect, not proof of broker acknowledgement, remote side effects, or arbitrary causation. The new receipt and its trace commit/roll back together with the registered effect, in both RabbitMQ and explicitly consolidated modes. Duplicate delivery never rewrites a receipt. Older receipts and events without trace context remain null; no historical trace is invented. The existing receipt FK, scope, and lifecycle are unchanged.

The stored metadata is for trusted server-side inspection only; no public endpoint or broad trace export is added. Read only after authorization and use the workspace, event and consumer keys together. The child generated by a callback's separate `TryContinueTrace` call is not this stored receipt span. No payload, baggage, credential, or timing measurement is stored. The migration down drops the added evidence column; do not roll back traced receipts without an explicit data-loss plan.

## Registered synthetic commerce worker acceptance (CG-06/18)

The commerce CI job builds the same patched PostgreSQL and RabbitMQ Dockerfile definitions used by local Compose, then passes their local image tags to the disposable Demo.Tests fixtures. It retains existing transaction, scenario and traced-broker tests and additionally compares an actual bounded registered worker projection after synthetic commerce runs in both explicitly selected modes. This is component integration across real disposable containers, not an automatic application scheduler or a public worker deployment. The local image builds are security-refreshable, not promises of identical digests across jobs; full runtime image scans remain a separate required gate.

To reproduce with Docker and .NET 10 from the repository root:

```sh
docker build --pull -f infrastructure/docker/Postgres.Dockerfile -t cg-commerce-postgres:ci .
docker build --pull -f infrastructure/docker/RabbitMq.Dockerfile -t cg-commerce-broker:ci .
CG_TEST_POSTGRES_IMAGE=cg-commerce-postgres:ci CG_TEST_RABBITMQ_IMAGE=cg-commerce-broker:ci \
  dotnet test tests/integration/ChronicleGate.Demo.Tests/ChronicleGate.Demo.Tests.csproj -c Release
```

Testcontainers creates disposable services only. Do not point tests at a hosted database or broker. The worker counts are aggregate registered metadata projections, not a progress claim for a public execution. Application scheduling, operational dead-letter/retention and an authorized asynchronous execution progress source for the advisory Redis cache remain pending. No cache output may drive authorization or consequential decisions.

## Explicit local operator schedule (CG-06)

`OutboxSchedule` is a finite registered worker runner, not a public endpoint or daemon. A trusted operator supplies a fixed registry of 1–4 distinct, pre-authorized nonempty workspace IDs, using the same fixed worker mode per workspace throughout a run. Each round invokes at most one bounded pass per workspace in registry order, serially, at most 20 rounds and 10 iterations per pass. One invocation at a time per schedule instance. Wait 1 second between healthy/empty rounds; 2 or 4 seconds when the highest consecutive per-workspace failure streak is 1 or 2. A third consecutive failed/timed-out/busy pass stops the entire schedule immediately, even mid-round; healthy passes reset only their own workspace streak. The result contains aggregate counts, not unique events or user execution progress. Counts of rounds include fully completed rounds only. Cancellation propagates, no hot retry, no runtime mode switching.

The console tool `infrastructure/outbox-runner/OutboxRunner.csproj` is explicitly invoked for disposable host-local synthetic databases only, not started by the gateway, Compose, hosted image or CI as a daemon. Before running, migrate the disposable tenant and outbox contexts (including receipt trace and projection) and seed the approved synthetic workspaces. Use existing disposable local test setup with authenticated literal loopback endpoints. The normal Compose topology does not expose dependency ports; do not expose them publicly or tunnel a live database/broker into loopback. This tool does not provision, migrate, discover workspaces, accept request input, or authorize users. Its environment is trusted operator configuration; do not run it on a live target. Only run one operator process per registry. No automatic repeated invocations or keepalive.

Set the following locally using secure environment inputs (never commit credentials or echo secrets). All are required except the broker URI in consolidated mode.

| Variable | Value |
| --- | --- |
| `CG_OUTBOX_LOCAL_ONLY` | `YES` explicit disposable local opt-in |
| `CG_OUTBOX_MODE` | `rabbitmq` or `consolidated`, fixed |
| `CG_OUTBOX_WORKSPACES` | Comma-separated GUIDs in D format for 1–4 already provisioned synthetic workspaces |
| `CG_OUTBOX_ROUNDS` | 1–20 |
| `CG_OUTBOX_PASS_LIMIT` | 1–10 |
| `CG_OUTBOX_POSTGRES` | Secret Npgsql connection string with literal loopback host |
| `CG_OUTBOX_RABBITMQ` | Secret AMQP(S) URI with literal loopback host; unset in consolidated mode |

`dotnet run --project infrastructure/outbox-runner/OutboxRunner.csproj -c Release`

The executable enforces a cooperative five-minute deadline and Ctrl+C cancellation, exit 0 only for a completed run with no failed passes, exit 1 for failure/cancellation, exit 2 for denied configuration or unexpected failure. It prints only aggregate results or generic failure text. Review the result; do not automatically restart a failed run. DB leases still fence delivery, but schedule concurrency protection is process-local only, not a distributed lock. Broker poison handling, durable retry/alerting across invocations, automatic scheduling and production privileges remain unconfigured. Redis execution progress still requires a real authorized asynchronous source; count projections are not cache progress or authorization evidence.


The Demo.Tests project builds the same runner executable and launches it in separate bounded acceptance processes with freshly generated synthetic workspaces in each transport mode. The fixture uses only disposable literal loopback endpoints, verifies durable receipts and registered projections per selected workspace, and ensures unselected work stays untouched and repeating an empty schedule creates no effects. See [performance evidence](PERFORMANCE_EVIDENCE.md) for the scope of aggregate measured dispatch latency/throughput. The tests do not enable a daemon or hosted worker.
