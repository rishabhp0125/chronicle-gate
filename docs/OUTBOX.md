# Transactional outbox foundation (CG-06a/b/c)

This narrow .NET component appends typed reference-only metadata to PostgreSQL inside the caller's existing transaction, so the caller can commit or roll back state and the outbox together. A fixed workspace from verified server authorization scopes every operation; the database rejects unknown workspaces and uses a composite workspace/event primary key. Identical event retries are no-ops; conflicting event IDs are rejected. No arbitrary payload, raw secrets, private values, or external side effects are supported.

For a disposable development database, explicitly migrate the tenant context first and then `OutboxMigrationContext` using its `CreateOptions` factory for independent migration history. Outbox migration down must precede tenant migration down; never roll back production data by default. No automatic migration occurs at gateway startup.

## Delivery bookkeeping

`TransactionalOutbox.ReadBatchAsync` remains for inspecting metadata, not for claiming delivery. `OutboxDispatch.ClaimAsync` claims at most 100 due rows for a trusted workspace using PostgreSQL row locks and SKIP LOCKED. Commit the claim transaction before publishing. A 30-second lease and per-batch unguessable token fence acknowledgement or retry per event; stale/expired/foreign tokens cannot change state. Use a fresh transaction for acknowledgement or retry. Retries wait 1–300 seconds, with five total attempts; a fifth failure or exhausted expired lease becomes terminal (dead). Claiming sweeps at most one bounded batch of exhausted leases. An expired nonterminal claim can be recovered by another worker. Database time controls all delivery deadlines. Dead records and received-event metadata remain stored for now; retention and operational inspection are pending.

Delivery is at least once, not exactly once: if a worker crashes after publishing but before acknowledgement, another worker can publish the same event. `TryRecordReceiptAsync` records a bounded consumer key and composite event ID inside the consumer's caller transaction; the caller must skip duplicate effects when false and commit receipt plus database-only effect atomically. This receipt requires the outbox row in the same database; external consumers will need their own durable inbox. Do not send the lease token as event payload or expose it to clients.

## RabbitMQ transport primitive

`RabbitMqOutboxTransport` is a bounded operator-configured adapter; it does not start workers or poll automatically. Construct it only for an authorized, provisioned workspace and a trusted local broker URI (secure configuration for future deployment, never request input). It uses a durable workspace-specific queue, at most 1,000 queued messages and 2 MiB with reject-publish overflow, persistent reference-only messages at most 1 KiB, mandatory routing and tracked publisher confirms. Do not acknowledge the database outbox event until the publish returns successfully; failed or uncertain publishes may duplicate and require the database lease/retry process. Operations have a ten-second cooperative cancellation deadline, with bounded connection/continuation timeouts.

`ConsumeOneAsync` fetches at most one delivery without auto-ack. It rejects malformed, oversized, or wrong-workspace wire envelopes without requeue; valid events are acknowledged only after the callback completes. A callback must commit receipt plus database effect atomically before returning. A failed callback leaves the delivery unacknowledged for redelivery; callers must avoid hot retry loops. Queue names are not an authorization boundary: deploy with restricted broker accounts and a bounded operator-approved workspace list, not an untrusted queue creation API. A production dead-letter policy, retention and consumer retry scheduling are still pending.

Run real PostgreSQL and RabbitMQ integration tests with Docker and .NET 10:

`dotnet test tests/integration/ChronicleGate.Outbox.Tests/ChronicleGate.Outbox.Tests.csproj -c Release`

Remaining CG-06: connect transactional append to authorized state actions; wire application dispatcher and consumer receipts to this transport; operational dead letter/retention and Redis integration or documented consolidated fallback. No hosted broker, app worker, external effects, or deployed transport are enabled here.
