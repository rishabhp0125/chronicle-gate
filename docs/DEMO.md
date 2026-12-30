# Synthetic commerce foundation and internal scenarios (CG-09a/09b)

This module is a registered, **internal synthetic fixture only**. No customer
records, credentials, monetary amounts, payment instruments, or real external
actions are accepted. No HTTP route or public scenario controller is enabled.

* Apply tenant, outbox, and then commerce migrations explicitly in the
  appropriate disposable/test environment. Commerce has independent migration
  history (`__CGCommerceMigrations`) and no startup or hosted migrations.
* The trusted controller supplies the workspace and must already enforce action
  permissions/session limits. Seed opaque fixture product IDs once, with
  stock between zero and 1000; repeat seeding never overwrites inventory.
* Place an order using opaque order, product, operation and correlation IDs,
  quantity 1–100, and server-provided fake payment mode/timestamp. A
  successful **simulated** payment decrements stock in the same transaction
  that records its order outcome and metadata-only outbox event. Insufficient
  stock produces SoldOut without decrementing.
* Payment Outage leaves stock untouched and the order Pending. The trusted
  controller explicitly retries with a new operation ID; at most three
  total attempts are allowed, then the synthetic order is Exhausted.
* An identical operation returns its original result, including an earlier
  pending outcome after later recovery. A redelivered place operation for
  the same immutable order never consumes inventory again. An explicit
  retry is the only way to continue a pending order. Reusing an effectful
  operation ID with conflicting inputs is rejected. Transport metadata may
  change on retry; prior outbox metadata remains immutable.
* All effectful attempts, state transitions and outbox events share a
  transaction. The scoped inventory row prevents overselling, while composite
  keys isolate workspaces. No broker or cache call occurs in this module.

Verification: `dotnet test tests/integration/ChronicleGate.Demo.Tests/ChronicleGate.Demo.Tests.csproj -c Release`
uses disposable PostgreSQL. Public/session
authorization, split network service endpoints, durable audit and consumer span capture,
operational broker scheduling and replay/lineage remain separate roadmap work. Storage
retention and workspace limits must be implemented before public activation.

## Internal scenario orchestration (CG-09b)

`SyntheticScenarioController` runs two fixed synthetic scenario families in the
trusted workspace, using a new opaque, nonempty run ID. Fixture identities are
deterministically derived from workspace, scenario, run and purpose; all event
times are synthetic logical timestamps. Each run seeds exactly one fixture
product with stock five; every action uses quantity two.

| Family | Actual expected end conditions |
| --- | --- |
| Duplicate order | Paid once; exact operation replay and different-operation redelivery both no-op; stock three; one receipt and one state event. |
| Fake payment outage | Initial Pending with stock five; explicit recovery Paid on second attempt, stock three; recovered operation replay no-op. Separate permanently failing order Exhausted after three attempts; attempted late recovery no-op; stock remains three; two and three receipts/events respectively. |

Checks compare actual outcomes, stock, persisted order state/attempt counts,
receipt counts and event IDs, correlations, causal references and logical times
against fixed expectations. A failed check means the run is not passed. Same
run ID for the same scenario and workspace is rejected rather than reseeding;
interrupted runs may preserve partial fixture state and require a new run ID.
No unbounded retry loop, external calls, or fabricated completion event. The
other four required scenario families are implemented separately; this internal database-backed
controller is not the public session route. Public integration, retention, replay/fault/lineage
and broader trace capture remain separate work.


## Actual traced commerce events (CG-07/09)

The internal controller now starts one fresh server-local trace per registered run,
retaining its deterministic correlation, event identifiers and logical times.
Each actual state-changing operation carries a typed SDK span to the transactionally
appended outbox event. A later attempt derives its parent and cause only from a
preceding non-replayed committed operation; duplicate and late terminal operations
still create no state events. The caller remains trusted and workspace-scoped;
trace context is not authorization. Legacy direct commerce callers may omit it.
The controller independently checks persisted traceparent values alongside receipts.
Real broker integration verifies continuation in a trusted receipt callback; no
hosted worker, externally accessible commerce endpoint, persisted consumer span
store or public scenario integration is enabled by this change.
