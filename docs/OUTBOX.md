# Transactional outbox foundation (CG-06a)

This narrow .NET component appends typed reference-only metadata to PostgreSQL inside the caller's existing transaction, so the caller can commit or roll back state and the outbox together. A fixed workspace from verified server authorization scopes every operation; the database rejects unknown workspaces and uses a composite workspace/event primary key. Identical event retries are no-ops; conflicting event IDs are rejected. The bounded read interface is not an acknowledgement mechanism. No arbitrary payload, raw secrets, private values, or external side effects are supported.

For a disposable development database, explicitly migrate the tenant context first and then `OutboxMigrationContext` using its `CreateOptions` factory for independent migration history. Outbox migration down must precede tenant migration down; never roll back production data by default. No automatic migration occurs at gateway startup.

Run the real PostgreSQL integration suite with Docker and .NET 10:

`dotnet test tests/integration/ChronicleGate.Outbox.Tests/ChronicleGate.Outbox.Tests.csproj -c Release`

Remaining CG-06: connect transactional append to authorized state actions; bounded dispatcher claiming/acknowledgement, RabbitMQ transport, idempotent consumer, retry/dead letter and Redis integration or documented consolidated fallback. These are not implemented or deployed. No hosting or real external calls are involved here.
