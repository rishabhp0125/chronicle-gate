# Synthetic commerce foundation (CG-09a)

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
uses disposable PostgreSQL. The scenario controller, public/session
authorization, split network service endpoints, trace/audit integration,
broker dispatch and replay/lineage remain separate roadmap work. Storage
retention and workspace limits must be implemented before public activation.
