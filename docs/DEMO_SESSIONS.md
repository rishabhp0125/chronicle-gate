# Anonymous synthetic session foundation (CG-17a)

This internal PostgreSQL module allocates a fresh server-generated workspace and
proof for each anonymously admitted synthetic session. No caller can choose a
workspace or identity; no human, role, permission, operator token or policy
bypass is created. It is **not wired to a public route**. It never calls real
customer/payment services or modifies hosting.

## Bounds and authorization

- 256-bit random proof, SHA-256 digest only stored; explicit constant-time
  comparison binds the proof to its opaque session identifier. Secret omitted
  from JSON and default textual expansion of the issuance object.
- Database time controls expiry (15 minutes). A revoked or expired session
  cannot authorize new actions.
- Dedicated advisory transaction lock serializes admission across repository
  instances: eight simultaneously active sessions, four allocations in a
  rolling minute globally, 64 permanently allocated slots in this foundation.
  The slot range and uniqueness enforce a physical row-count bound.
- Retained expired/revoked workspace and session metadata are **not recycled**:
  dependent synthetic state can otherwise survive and be exposed to a new
  anonymous user. Exhaustion fails closed pending coordinated cleanup and
  verified retention work; no public production availability claim.
- AuthenticateAsync is a proof/expiry snapshot only. Future work must call
  ConsumeActionAsync in the **same transaction** as the scoped synthetic
  operation, using the workspace returned from that method. It locks the row
  against concurrent revocation and reserves one of 32 total committed
  actions per session. Rollback also rolls back the action budget; revocation
  remains possible after action exhaustion. Higher-level endpoints still need
  request/time/body and failed-attempt rate limits even for invalid proofs.
- Credential issuance and revocation do not authorize operator functions.
  Future HTTP handlers must require HTTPS and no-store, return proof once
  explicitly (never URL/log/local storage), derive scope server-side and
  enforce synthetic allowlisted actions with bounded state.

## Migration and verification

Apply the tenant migration first, then DemoSessionMigrationContext with
separate __CGDemoSessionMigrations history. Do not rollback/recreate in live
environments to reset a cap: this foundation intentionally does not delete
workspaces or their dependencies. No automatic migration on startup.

Standard free CI runs the following against a disposable PostgreSQL 17 test
container:

    dotnet test tests/integration/ChronicleGate.DemoSessions.Tests/ChronicleGate.DemoSessions.Tests.csproj -c Release

It exercises concurrent admission/rate/action quotas, proof isolation,
expiration/revocation, rollbacks, digest storage, no role grants, and total
storage cap.

Remaining: secure anonymous HTTP boundary, per-request and failed-attempt rate
limits, synthetic fixture lifecycle and retention coordinated across all
tenant tables, isolated UI and all six end-to-end scenarios. No hosted writes
or paid services.
