# Registered synthetic order history (CG-11a)

The historical observer supports one bounded synthetic commerce reducer (version
1). It never runs a payment command, writes an event, changes stock, calls a
broker or executes external actions. Its inputs are existing committed order
identity and payment attempt receipts, joined with matching state-change outbox
metadata in the caller's trusted workspace under one read-only repeatable-read
PostgreSQL transaction. Missing or foreign orders are indistinguishable. Each
receipt must have its own matching local event ID and order ID; it is not
sufficient to find the same opaque ID elsewhere.

The reducer consumes one to three contiguous, unique effectful attempts in
persisted attempt order, not timestamp order. It validates retry and terminal
state rules; the receipt records whether an available fake payment actually
reserved stock. Exact delivery retries do not create extra receipts. Each
observed attempt yields an immutable in-memory snapshot with state, attributable
inventory units consumed by that order, and typed event metadata. A historical
cut selects a snapshot by one-based attempt; nonexistent cuts are rejected.
The current reconstructed state and attempt count must match the persisted order
or the history is rejected. An outage consumes no stock; a paid terminal order
consumes its registered quantity once. This is not a reconstruction of total
product stock or other orders' historical state.

Recorded correlation/causation references are exposed as evidence, not proof of
causal truth. The stored receipts/outbox are not a tamper-proof source; these
consistency checks cannot detect coordinated alteration of all matching records.
The reducer has no public routes. Authorization of workspace, session, action
and data access must be enforced by a server before calling it. Apply existing
tenant, outbox and commerce migrations explicitly before using this observer.

Verification: `dotnet test tests/integration/ChronicleGate.Replay.Tests/ChronicleGate.Replay.Tests.csproj -c Release`.
The tests exercise pure transition rejection plus actually committed PostgreSQL
state, same-ID tenant isolation, duplicate attempts, historical cuts, deterministic
reconstruction, stock unchanged after reads, and failure on missing event or
mismatched persisted state. PostgreSQL is a disposable test container.

Remaining CG-11 work: persistent checkpoints/snapshot storage and verification,
other registered reducers, integration into authorized historical views. Full,
selective and policy-version counterfactual replay, branching and comparisons
remain separate tasks. No production or public demo readiness is claimed.
