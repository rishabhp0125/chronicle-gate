# Gateway authentication integration (CG-03d)

The access-check route `GET /api/workspaces/{workspaceId}/access-check` verifies only the authentication and RBAC gate. It responds with empty 204 when the active identity has the exact `gateway:probe` permission through a current server-side workspace-scoped role assignment and explicit persisted grant; it denies invalid credentials, scope, tenant or role with empty 403 and missing credentials with 401. It returns no identity information, IDs, records or authorization claims and never permits resource data access. Domain endpoints still require contextual policy (ABAC), tenant constraints and field filtering. It is bounded by a global 120 requests/minute limiter (zero queue). Responses are not cacheable. The liveness endpoint is unchanged.

The first-party human path uses `Authorization: Bearer <JWT>`, verified with a dedicated configured key, issuer, audience, expiry and workspace identity before any workspace lookup. JWT role/scope claims are ignored. Machine credentials use `Authorization: ChronicleGate <credential-id>.<secret>`; URL workspace and credential ID are untrusted candidates for lookup only. The scoped private credential digest is validated before role or resource access and the current persisted identity, role assignment and exact permission grant are checked. No raw credential is stored in PostgreSQL; no requests should log authorization headers. The probe uses fresh reads, not cached authorization decisions. `GatewayAuthenticator.AuthenticateAsync` returns a trusted request-bound identity for one explicitly requested permission only after all these checks pass. This context must not be reused across requests.

Server configuration variables (never commit actual values): `ChronicleGate__Auth__Postgres` (trusted database connection string), `ChronicleGate__Auth__JwtIssuer`, `ChronicleGate__Auth__JwtAudience`, and `ChronicleGate__Auth__JwtKeyBase64` (base64 dedicated random key, at least 32 bytes). Omitting the database configuration disables the probe. For machine-only mode omit all JWT settings; partial or invalid JWT configuration disables the probe. Store secrets only via the authorized server secret store. Require secure transport at deployment; the basic authentication path has no login or token issuance (see the optional private synthetic session module below). Configure the tenant schema explicitly before use, not automatically at startup.

The `chronicle_gate.role_permissions` table uses a composite workspace/role foreign key. The migration backfills `gateway:probe` only for existing `gateway-probe` roles to preserve existing probe behavior; any future role or permission needs an explicit grant, never a role-name inference. Removing a grant or assignment immediately denies subsequent requests. No public role editor or public signup endpoint is provided.

Remaining: general secure login/issuer/key rotation, generalized resource authorization, access-check audit, endpoint-specific hardening and release validation. Persisted grants are necessary but not sufficient for domain-resource authorization. Never assume this probe suffices for access to domain data.

Disposable HTTP integration tests use real PostgreSQL migrations, credentials and explicit grant lookup, including cross-tenant denial and permission revocation; run `dotnet test tests/integration/ChronicleGate.Gateway.Tests/ChronicleGate.Gateway.Tests.csproj -c Release` with Docker and .NET 10.

## Opt-in synthetic customer policy path (CG-04c)

`GET /api/workspaces/{workspaceId}/demo/customer` exercises actual gateway authorization, PostgreSQL active policy selection, row ownership and field projection against one fixed **synthetic-only** customer row. It is disabled unless the operator explicitly sets `ChronicleGate__Demo__EnableSyntheticCustomer=true` and supplies nonempty `ChronicleGate__Demo__WorkspaceId`, `ChronicleGate__Demo__CustomerPolicyId`,  `ChronicleGate__Demo__CustomerOwnerId`, and `ChronicleGate__Demo__CustomerResourceId` (nonempty GUIDs; the latter identifies the synthetic row independently of its owner and policy). Configure tenant, policy and audit schemas independently before use; no automated migrations or seed writes occur on startup. Do not point it to real records. Other workspaces are denied, even with their own valid credentials.

The identity needs an explicit persisted `demo:customer:read` grant; machine credentials must also carry that exact scope. Current server-read role keys, the fixed `customer/read/support` route purpose, and operator-bound ownership form the ABAC context. Query parameters, headers, JWT role claims and arbitrary client policy IDs cannot choose purpose, row, owner, policy version or role. A missing active policy, denied/empty projection or revoked grant returns 403; missing credentials return 401; unavailable database/config returns 503. Successful responses contain only the selected version ID and projected synthetic field map, plus a server-generated opaque correlation response header; masking and explicit denial are enforced by the policy engine. Responses are not cacheable, and the route shares the existing bounded gateway limiter.

The real disposable PostgreSQL/HTTP test verifies no active version and draft denial, cross-tenant isolation, role/credential scope, owner restriction, explicit deny precedence, server-bound purpose, masking, rollback and grant revocation. This is not a general customer API: it is a single configured tenant and fixed fictional row, with the live identity, roles, grant, machine expiry/revocation and policy pointer revalidated in the repeatable-read transaction that commits its access decision. Human JWT verification and initial credential proof remain outside the transaction; it is not a general atomic authorization system for real data. Dynamic session isolation, multi-tenant synthetic records, policy editor and full demo journeys remain required before live release. Do not expose real customer data through this path.

## Decision journal and trace root (CG-07c)

For a successfully authenticated, configured-tenant synthetic read, the gateway verifies the active policy pointer against the previously read immutable policy version, and locks the live authorization rows before evaluating the fictional projection. It appends the allowed or denied decision to the tenant's tamper-evident audit journal and commits before returning fields. If the database/journal is unavailable, if the policy pointer changed, or if concurrent writes prevent the commit, the response is empty 503 (no retry loop, no fallback to unaudited access). Apply the audit migration explicitly after the tenant migration; startup does not migrate or seed. Initial unauthenticated/foreign-workspace rejections do not append to any tenant journal.

Each decision starts a fresh SDK trace root using server-generated W3C trace/span IDs and a correlation UUID. Incoming traceparent, baggage, correlation and causation are not trusted on this route; no raw request header, token, field value, query string or user name enters the journal. Allowed responses carry `cg-correlation-id` for linked investigation. An audit event records only typed outcome, opaque actor/resource/policy/correlation references, trace IDs and timestamp. The resource ID comes from the operator's fixed synthetic configuration, not the owner identity, policy ID or a client request.

The actual disposable PostgreSQL HTTP test checks committed decision count, actor and tenant scope, selected policy, allow/deny outcome, chain verification, ignored client trace IDs, and fail-closed response while the journal table is unavailable. Authenticated internal SDK continuation, audit read/export APIs, retention/quotas, session isolation and general service instrumentation remain pending. This path remains disabled by default and is not approved for a public deployment.

## Opt-in policy management (CG-04d)

The configured synthetic workspace can optionally manage just its registered customer policy using three POST routes under `/api/workspaces/{workspaceId}/demo/policy/`:

- `drafts`: JSON object with exactly `rules` (0–32 entries). Each rule has exactly `effect` (allow/deny), `role` (reader/policy-admin, or null for broad deny), `scope` (workspace/actor-owned), `fields` and `maskedFields` (name/email only; deny arrays must be empty). Returns 201 with a server-generated versionId; drafts never modify active policy.
- `simulate`: JSON object with exactly `versionId` (UUID). Returns an opaque review ID, candidate version, baseline generation and aggregate changes/allow counts for 18 server-created synthetic cases; never accepts live or caller-supplied rows, actor identities, purpose, roles or context. Review compares current active baseline and candidate, not production traffic.
- `activate`: JSON object with exactly `reviewId` (UUID). Returns 204 only for an explicit, current-generation reviewed activation. Unknown, reused or stale reviews return 409; rollback requires a fresh review.

Disabled unless the full customer demo configuration is valid AND `ChronicleGate__Demo__EnablePolicyManagement=true`. Never configure this against real records. Uses the existing human JWT validator and requires the exact persisted `demo:policy:manage` grant PLUS current active human policy-admin membership; the repository rechecks and locks the current admin membership and permission through commit. Machine credentials are denied even with both grants. No caller chooses workspace beyond authenticated route comparison, policy ID, version ID for drafts, row, resource, action, purpose or simulation data. Input is strict JSON with unknown/duplicate properties rejected, 32 KiB and 32-rule caps, shared rate limit, generic errors and no-store responses. Missing credentials return 401, forbidden actor/workspace 403, disabled/unavailable service 503; malformed payloads 400 or 413/415. No SQL details, tokens or raw simulation projections are returned.

Only synthetic selectors and approved fields are exposed. Policy activation history in PostgreSQL records actor, review and generation. Per-request human token validation is outside the data transaction; no public admin UI, arbitrary policy management, general login or production readiness is claimed. Optional private synthetic human sessions are described below. The integration test uses real migrated PostgreSQL and HTTP to check authorization and revocation, immutable drafts, server case counts, explicit reviewed activation and stale review rejection.


## Opt-in private synthetic operator sessions (CG-03e / CG-17a foundation)

This narrow addition is not a public signup or general login system. In a registered synthetic workspace,
a trusted operator can mint short-lived revocable first-party human JWTs for exactly one configured
existing active human identity. No requester-selected actor, workspace, role, grant, lifetime or claims are
accepted. Apply tenant migrations, including `HumanSessions`, explicitly; the gateway does not migrate,
seed, provision, or contact external services during startup. Never configure this feature with real data.

In addition to the full synthetic customer and JWT configuration, the operator must explicitly set
`ChronicleGate__Demo__EnableHumanSessions=true`, `ChronicleGate__Demo__SessionActorId` (existing synthetic
human GUID in the configured workspace) and `ChronicleGate__Demo__BootstrapSha256Hex` (64-hex SHA-256
digest of a dedicated CSPRNG-generated 32-byte bootstrap secret, itself represented as 64 hex chars).
Keep the bootstrap secret and digest private and provision using secure operator-only channels; never
include either, the JWT signing key or bearer tokens in logs, source, URLs or browser storage. Do not
configure issuer keys shared with another project or any third-party token issuer.

- Over trusted HTTPS only, send a bodyless POST to `/api/workspaces/{workspaceId}/demo/session` with
  `Authorization: ChronicleGateDemo <bootstrap-secret-as-64-hex>`. Returns 201 with a server-signed
  10-minute access token and expiration; missing or invalid credentials return 401/403, wrong workspace
  returns 403, body input 400, disabled/unavailable 503. Responses are no-store.
- Use the returned bearer token only for routes permitted by the operator's current persisted explicit
  grants. Human JWTs within the configured workspace must now reference a current unrevoked session
  (UUID `jti`); disabling session issuance does not turn minted tokens into legacy sessionless tokens.
  Missing/invalid session configuration with opt-in enabled disables gateway authentication rather than
  silently falling back. Existing sessionless JWTs outside the configured workspace retain their normal
  behavior; machine proof and scope checks are unchanged.
- Bodyless HTTPS POST to `/api/workspaces/{workspaceId}/demo/session/revoke` with that bearer token
  revokes just its own session (204, idempotent). The customer audit and policy mutation transactions
  re-check and share-lock the session row through commit, preventing concurrent revocation from
  racing a committed access decision or policy change. An expired or revoked token cannot start new
  authorized requests. Requests already in flight can complete before the revocation commits.
- Eight session rows per configured workspace within this issuance path, serialized with a transaction
  advisory lock. Revoked/expired rows are pruned during new issuance; no background keep-alive.
  Cap reached returns 429; shared 120/minute rate limiter remains in force. No JWT, bootstrap proof or
  signing secret is persisted in the database. The session table contains only opaque identifiers and
  lifetime/revocation metadata with a tenant composite foreign key.

For this private operator path, valid TLS scheme recognition is mandatory; TLS termination/proxy
configuration has not been validated for a hosted service and must not be inferred from client-supplied
forwarding headers. Other existing domain endpoints retain their earlier transport requirements. The
actual disposable PostgreSQL/HTTP integration test exercises scope, identity, wrong proof, plaintext
rejection, disabled/partial opt-in, legacy bypass prevention, live store failure, concurrent cap, expiry,
revocation, customer access and policy mutation denial. The operator bootstrap is not anonymous isolated
demo creation, public authentication, broad identity administration, refresh/login, persistent browser
session storage, or production readiness. A public demo still needs isolated per-session tenants,
quotas, retention, authorized UI workflows, secure deployment and acceptance validation.
