# Transactional outbox foundation (CG-06a/b)

This narrow .NET component appends typed reference-only metadata to PostgreSQL inside the caller's existing transaction, so the caller can commit or roll back state and the outbox together. A fixed workspace from verified server authorization scopes every operation; the database rejects unknown workspaces and uses a composite workspace/event primary key. Identical event retries are no-ops; conflicting event IDs are rejected. No arbitrary payload, raw secrets, private values, or external side effects are supported.

For a disposable development database, explicitly migrate the tenant context first and then `OutboxMigrationContext` using its `CreateOptions` factory for independent migration history. Outbox migration down must precede tenant migration down; never roll back production data by default. No automatic migration occurs at gateway startup.

## Delivery bookkeeping

`TransactionalOutbox.ReadBatchAsync` remains for inspecting metadata, not for claiming delivery. `OutboxDispatch.ClaimAsync` claims at most 100 due rows for a trusted workspace using PostgreSQL row locks and SKIP LOCKED. Commit the claim transaction before publishing. A 30-second lease and per-batch unguessable token fence acknowledgement or retry per event; stale/expired/foreign tokens cannot change state. Use a fresh transaction for acknowledgement or retry. Retries wait 1–300 seconds, with five total attempts; a fifth failure or exhausted expired lease becomes terminal (dead). Claiming sweeps at most one bounded batch of exhausted leases. An expired nonterminal claim can be recovered by another worker. Database time controls all delivery deadlines. Dead records and received-event metadata remain stored for now; retention and operational inspection are pending.

Delivery is at least once, not exactly once: if a worker crashes after publishing but before acknowledgement, another worker can publish the same event. `TryRecordReceiptAsync` records a bounded consumer key and composite event ID inside the consumer's caller transaction; the caller must skip duplicate effects when false and commit receipt plus database-only effect atomically. This receipt requires the outbox row in the same database; external consumers will need their own durable inbox. Do not send the lease token as event payload or expose it to clients.

Run the real PostgreSQL integration suite with Docker and .NET 10:

`dotnet test tests/integration/ChronicleGate.Outbox.Tests/ChronicleGate.Outbox.Tests.csproj -c Release`

Remaining CG-06: connect transactional append to authorized state actions; wire bounded dispatcher to RabbitMQ, consumer transport, operational dead letter/retention and Redis integration or documented consolidated fallback. These are not implemented or deployed. No hosting or real external calls are involved here.
