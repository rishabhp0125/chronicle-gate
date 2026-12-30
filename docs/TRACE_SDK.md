# Trace propagation SDK (CG-07b foundation)

`TraceEnvelope.Start()` creates a W3C trace ID and local span ID with a random
correlation ID. `Child(precedingEventId)` creates a child span with an explicit
observed event reference. `Headers()` emits only version 00 traceparent,
cg-correlation-id and (if present) cg-causation-id. A registered authenticated
service can extract the envelope via `TryContinue`; it preserves the trace and
correlation IDs but creates a new local span. Unsupported versions, invalid
reference IDs, duplicate/comma-joined headers, and malformed flags fail validation.

Trace headers are not authorization or proof of causality. The caller must
authenticate the sender, enforce workspace scope and verify referenced events.
Do not forward arbitrary baggage, tracestate, user data or credentials.
The anonymous gateway uses the SDK for its actual, bounded in-process scenario
call boundaries (see [demo sessions](DEMO_SESSIONS.md)). The transactional outbox now carries validated producer trace context through PostgreSQL and RabbitMQ (see [outbox](OUTBOX.md)); the committed receipt stores a distinct consumer child span derived from the persisted producer header. A trusted callback can independently continue the parent span; this is not the stored receipt span. Audit propagation and application-wide instrumentation are not yet wired; no full distributed trace acceptance claim. Tests: `dotnet test tests/unit/ChronicleGate.DeveloperSdk.Tests -c Release`.
