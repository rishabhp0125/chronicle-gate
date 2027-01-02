# Anonymous synthetic session foundation (CG-17a)

This internal PostgreSQL module allocates a fresh server-generated workspace and
proof for each anonymously admitted synthetic session. No caller can choose a
workspace or identity; no human, role, permission, operator token or policy
bypass is created. The opt-in gateway lifecycle boundary is implemented below; it is not publicly deployed. It never calls real
customer/payment services or modifies hosting.

## Bounds and authorization

- 256-bit random proof, SHA-256 digest only stored; explicit constant-time
  comparison binds the proof to its opaque session identifier. Secret omitted
  from JSON and default textual expansion of the issuance object.
- Database time controls expiry (15 minutes). A revoked or expired session
  cannot authorize new actions.
- Dedicated advisory transaction lock serializes admission across repository
  instances: eight simultaneously active sessions, four allocations in a
  rolling minute globally, 64 allocated slots.
  The slot range and uniqueness enforce a physical row-count bound.
- CG-17b adds internal empty-workspace retention. Numeric slots can be recycled
  only after complete atomic removal of a verified, service-managed, expired
  workspace. IDs and proofs are never reused. All unmarked, renamed or unknown-dependent workspaces stay retained.
  Explicit managed retention of the bounded scenario run table is described below. No public production availability claim.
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
separate __CGDemoSessionMigrations history. Apply both demo-session migrations; prior sessions remain unmarked and ineligible
for cleanup. Do not rollback/recreate in live environments to reset a cap.
No automatic migration on startup.

Standard free CI runs the following against a disposable PostgreSQL 17 test
container:

    dotnet test tests/integration/ChronicleGate.DemoSessions.Tests/ChronicleGate.DemoSessions.Tests.csproj -c Release

It exercises concurrent admission/rate/action quotas, proof isolation,
expiration/revocation, rollbacks, digest storage, no role grants, and total
storage cap.

## Empty-workspace retention (CG-17b)

Trusted internal maintenance can call CleanupExpiredEmptyWorkspacesAsync; it is
not an HTTP route or automatic admission side effect. The optional background
worker uses the managed-workspace cleanup described below. The empty-workspace method shares the
admission lock, inspects at most 64 expired eligible leases, skips busy candidate
rows, and removes at most eight per call. An explicit issuance provenance marker
and expected synthetic workspace name are required. Expiration and the rolling
minute creation window must both have elapsed. A nonempty workspace causes an
immediate restrictive foreign-key violation; rollback to the candidate savepoint
keeps both workspace and session. Unsafe cascading/deferred foreign keys or custom
triggers/rules on the target tables abort cleanup. The design relies on the
current tenant schema where workspace-owned data references the workspace
through restrictive foreign keys. Future migrations must maintain that invariant.
No generic child-table deletion or orphan reuse; the empty-only method never deletes populated workspaces.
The PostgreSQL suite tests retained dependencies, unrelated workspaces, provenance,
caps, rolling rate limits, safe slot reuse, and unsafe-schema refusal.

Remaining: broader instrumented tenant-table lifecycle and deployment. No hosted writes
or paid services.

## Opt-in anonymous HTTP lifecycle (CG-17c)

Disabled by default. Enable only on a trusted HTTPS boundary using explicit
`ChronicleGate:Demo:EnableAnonymousSessions=true` and the server-only
`ChronicleGate:Demo:AnonymousPostgres` connection (apply tenant and session
migrations first). Do not expose an internal database connection to clients.
No forwarded-header trust is configured by this change: a verified trusted
proxy configuration or direct TLS is still required before hosted operation.

- POST /api/demo/anonymous/session: empty body, no authorization or cookie;
  returns 201 with sessionId, workspaceId, expiresAt, secret once.
- GET /api/demo/anonymous/session: Authorization: ChronicleGateAnonymous
  <session-id>.<64-hex-secret>; returns only server-derived scope and expiry.
- POST /api/demo/anonymous/session/revoke: same proof; empty body, 204 if revoked.

All responses are no-store; query strings, cookies, cross-site browser
requests and bodies are rejected. No CORS expansion, no operator access,
no local storage recommendation. Invalid proofs are rejected before or by
the database; a shared per-process fixed-window 40/minute limiter with no
queue covers all three endpoints, in addition to DB admission caps; request
handling has an eight-second deadline. Scenario routes use the transactional action fence described below.
No public service, migrations against hosting, or feature-complete claims.

## Registered anonymous policy scenarios (CG-17e)

With the same opt-in HTTPS boundary, POST an empty body to
`/api/demo/anonymous/scenarios/{scenario}` using the anonymous session proof.
The four policy slugs are: `agent-over-permission`, `sensitive-field-exposure`,
`cross-tenant-attempt`, and `policy-regression` (S01, S02, S05, S06).
The server uses the proof-derived workspace, reserves one action under the
session row lock, and evaluates the registered synthetic fixture within
the same transaction. A failed transaction rolls back the action. A
successful result contains the fixture run ID, synthetic observations,
field names (not values), named checks and pass status. No client-supplied
workspace or fixture content, actual customer data, operator authority,
policy mutation or external calls are involved. The registered public outcome is persisted as described below.
Unknown slugs return 404 after syntactic proof validation; invalid, expired,
revoked or exhausted proofs cannot run an action. The existing global
request limiter and database caps apply. The two additional registered slugs are `duplicate-order` (S03) and
`payment-outage` (S04). They run a bounded, isolated synthetic order fixture
through the actual order model under the same transactional action fence.
The response labels its evidence `synthetic-fixture`: it is not an observed
production or actual order history. No payment service, broker, or actual
customer order is contacted. Distributed trace integration and hosting acceptance remain. This is not public deployment.

## Same-origin browser acceptance (CG-17/18)

A trusted deployment or local runner can explicitly configure an absolute
`ChronicleGate:Web:DistPath` pointing to a dedicated Vite dist directory
(containing index.html and assets). Without it the gateway remains API-only.
Only the index and assets are exposed, no arbitrary fallback or repository files.
Build with `VITE_ENABLE_ANONYMOUS_DEMO=true`; HTTPS remains mandatory for all
anonymous routes. This does not configure trusted forwarded headers or a public
host, and no migrations run at gateway startup.

The browser workflow uses a fresh disposable loopback PostgreSQL database,
explicit tenant/session migrations, temporary self-signed test TLS, the actual
compiled console and gateway, and Chromium. It never uploads browser traces,
credentials, screenshots or artifacts. The self-signed certificate exception is
only for the isolated test endpoint. Reproduce on an isolated machine with
.NET 10, Node 24, Docker and Playwright installed via the locked test manifest:

`bash tests/e2e/run-anonymous-demo.sh` after building the gateway and opt-in web
console. Do not run against live credentials or a shared database. No production
hosting, observed distributed trace, or full release claim follows.

## Saved synthetic scenario outcomes (CG-17/09)

Apply the new AnonymousScenarioRuns migration after the prior two demo-session
migrations. Every successful registered scenario now records its server-generated,
bounded public outcome in the same transaction as its reserved action, or rolls
back together. One row per action number (1–32), max 8 KiB JSON text per row, max
64 sessions. The recorded_at value is database time. No request payload, proof,
customer field values, real effects, or operator data are recorded. This is
saved modeled evidence, not a distributed execution trace.

GET /api/demo/anonymous/runs/{runId} requires the same proof, direct HTTPS,
no-store restrictions and existing rate limiter. The read and authorization
share one transaction and session lock. It returns exactly the registered
outcome, 403 for invalid/expired/revoked credentials and 404 for missing or another
session's run (no disclosure). Reads do not consume a write action. The console
can explicitly verify its displayed result against the saved outcome. Reload
forgets proof as before.

Trusted internal maintenance may call CleanupExpiredManagedWorkspacesAsync
to retire only the known scenario run rows before deleting the eligible
service-managed expired workspace/session pair. Unknown dependencies cause all
candidate deletions to roll back; unsafe cascading/deferred/unvalidated foreign
keys or custom triggers/rules on any of the three tables abort. No public delete
route is introduced. Empty-only maintenance still retains any runs. Broader
instrumented trace lifecycle and production hosting remain pending.

## Optional gateway retention worker

The internal gateway worker is disabled unless both
`ChronicleGate:Demo:EnableAnonymousSessions=true` and
`ChronicleGate:Demo:EnableAnonymousRetention=true` are explicitly configured
with a valid server-only `ChronicleGate:Demo:AnonymousPostgres` connection.
It performs one bounded `CleanupExpiredManagedWorkspacesAsync` sweep on
background start, then waits 60 seconds after each pass before the next.
Each pass has an eight-second deadline. Failure logging is generic and does
not include credentials or workspace details.

The worker uses the existing database lock, provenance checks and cleanup
caps. Unknown dependencies continue to retain the affected workspace. It adds
no public route, migration, external scheduler or keep-alive. It stops when
the gateway host sleeps or is off, so retention depends on host availability.
This describes the optional implementation and makes no hosted deployment claim.

## Observed in-process execution trace (CG-07/09)

New runs capture two actual call boundaries after session authorization: the
registered scenario dispatcher and the invoked policy or order fixture. The
trusted SDK generates independent trace, span and correlation IDs; the
child's parent and causation references link to the actual root entry.
Elapsed microseconds are measured with a monotonic clock around those calls,
not estimated from modeled steps. The root excludes authentication, network
and database commit time. Incoming trace headers, baggage, credentials and
customer values are not captured.

The outcome's bounded JSON includes an executionTrace object with evidence
"observed-in-process", stored atomically with the existing run. The same scoped
GET retrieves it; no new permission, table, or retention mechanism. Older runs
without that object remain readable but cannot claim trace evidence. The UI
validates the parent/child shape and saved verification compares the trace too.
This is actual local instrumentation of a synthetic execution, not an
observed distributed network trace, field lineage, production transaction or
a latency benchmark. Broker/SDK propagation, deeper observed lineage and
release acceptance remain outstanding.

## Verified anonymous run export (CG-16/17)

The current scenario result can be downloaded as a private local JSON file. Each
explicit download re-fetches the saved run using the current scoped anonymous
proof through the existing same-origin, no-store API; the visible parsed result
must match the saved normalized result, including any observed in-process trace.
Expiry, revoked/missing proof, mismatch, cancellation and invalid data prevent
export. No extra server endpoint, upload, sharing or storage is introduced.
The versioned `chronicle-gate-anonymous-run/v1` envelope contains only the
normalized scenario result (registered scenario, run identifier, modeled
observations and checks, optional observed local trace), never raw response
fields, session/workspace identifiers or credentials. File names contain only
the run ID. The downloaded file is under the user's control; it is not a
shareable investigation link or distributed trace. Legacy results without
trace evidence must not claim it. Full reporting, authenticated exports,
distributed tracing and public deployment acceptance remain outstanding.

The same explicit saved-run verification and privacy gate supports
`chronicle-gate-metrics.csv`, an identifier-free aggregate download. Its fixed
`metric,value` schema contains check totals/passed/failed, observation totals,
and either allowed/denied policy decisions or duplicate-ignored, fault-applied
and terminal-skipped order steps. When a validated recorded trace exists, the
two recorded root and fixture elapsed durations are included in microseconds;
these are observed saved-run durations, not simulated impact estimates. Legacy
runs omit elapsed rows. All values are nonnegative integers and metric names
are fixed, with no user text, formulas, identifiers or credentials. This
single-run local export does not establish full reporting or public acceptance.

## Guided original-scenario walkthrough (CG-17)

The anonymous console defaults to open sandbox mode. After session admission, users can start a guided walkthrough of the six registered original scenarios in order. Each step uses the existing proof-scoped scenario POST and saved-run verification GET; advancing requires a passing result and successful saved-run verification for that exact run. No scenario is started automatically, no additional authority is granted, and all admission/action/request limits remain unchanged. Returning to the open sandbox clears guided progress and the displayed result without changing server authority. End, expiry, invalid session, page hide and reload clear the local progress and displayed scope. No proof or progress is persisted in browser storage.

The disposable browser acceptance exercises all six real fixture outcomes, traces, verification and exports in guided order, checks explicit progression controls and independent open sandbox, and retains revocation/reload checks. Actual passing CI at the candidate commit is required; this walkthrough is not proof of public deployment or six-engine 2.0 acceptance.

