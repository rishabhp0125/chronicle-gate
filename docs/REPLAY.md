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
selective and policy-version counterfactual replay remain separate tasks. No production or public demo readiness is claimed.

## Bounded persistent counterfactual retry branches (CG-12a)

The internal registered simulator forks after an existing pending synthetic
order attempt. The operator must supply explicit hypothetical inventory units
(0–1000), not a claim about historical stock, and a fake payment mode
(Available or Outage). The pure deterministic reducer predicts one retry,
with at most three total attempts. A pending branch can fork a child that
inherits its simulated remaining stock. Terminal branches cannot be extended;
hierarchy currently has at most two simulated steps. No wall clock, live payment,
broker, stock mutation, or outbox event is used for simulation.

The PostgreSQL repository persists scoped immutable metadata in
`replay_order_branches`, with order/anchor and same-workspace/order parent
references. Apply `ReplayBranchMigrationContext` explicitly after tenant,
outbox and commerce migrations. Branch creation uses a serialized per-workspace
cap of 128 rows; duplicate matching results return the existing row and changed
metadata using the same ID is rejected. A later change in observed history may
cause a conflict, so read an existing branch rather than silently update it.
Only the trusted internal server may choose branch IDs or provide workspace
authorization. Missing or foreign orders and parents are indistinguishable.
Updates are blocked by a database trigger; retention/deletion is not exposed.

Comparisons show state change and attributable consumed-unit difference
against an observed attempt at the same ordinal, if evidence exists.
Unobserved comparisons remain null, never fabricated; no performance,
security or causal certainty claim follows. Branch metadata is not an observed
audit event. Existing actual order state, receipts, inventory and outbox remain
unmodified. The migration and repository are not an authorization boundary by
themselves, and public API, per-session action limits, retention cleanup,
persistent historical snapshots, mode integration and policy-version
counterfactuals still require implementation and verification.


## Bounded full and selective sandbox replay (CG-12b)

The internal `RegisteredOrderReplay` reader now runs the validated synthetic
order receipts against the shared fake-payment transition used by the
counterfactual simulator. Full mode starts before attempt one and re-executes
all one-to-three recorded payment modes. Selective mode starts **after** an
observed pending attempt and re-executes a non-empty contiguous window up to
a specified observed ordinal. An invalid or nonexistent cut is rejected;
arbitrary omission/reordering of events and execution beyond the recorded
window are not supported. The immutable history retains the validated receipt
mode rather than accepting simulated commands from a request.

Both modes require explicit hypothetical inventory (0–1000) at the selected
start. No historic shared-stock quantity is inferred from receipts. Payment
modes come from the corresponding recorded attempts, and only the sandbox's
local stock integer changes. The fake transition is deterministic and makes no
wall-clock or random calls: recorded times and event IDs identify the comparison
evidence, not simulated chronology, latency or newly emitted audit records.
There is no real stock reservation, payment, broker, outbox, database write,
or persistent branch generated. Missing/foreign orders are indistinguishable
through the authorized workspace reader. The internal caller still must enforce
session/action authorization, bounded requests and evidence visibility.

Each re-executed step reports observed and simulated state plus attributable
consumed-unit difference. The comparison is limited to the same recorded
ordinal; it does not infer causal truth, policy/identity/security diffs,
cross-order state, network behavior or measured performance. Counterfactual
mode remains available via explicit fake payment substitutions and persistent
branches (above). General registered reducers, policy-version re-execution,
persistent snapshots, expanded comparisons, authorized API/UI and integrated
fault execution remain pending. The existing replay CI runs additional pure
range/determinism/stock tests and real PostgreSQL same-ID isolation tests that
verify actual inventory, audit-adjacent outbox rows and payment receipts are
unchanged.
