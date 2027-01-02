# Web console development

CG-05a introduces the React/TypeScript overview with a real gateway liveness check, loading and unavailable states, and deployment-profile display. No application metrics, scenarios, identity or policy endpoints are simulated. The browser sends no credentials to the liveness route.

Run the gateway at port 5083 using [local development](DEVELOPMENT.md), then:

```bash
cd apps/web
npm ci
npm test
npm run build
npm run dev
```

Open the Vite development URL printed by the terminal. Its local proxy sends /health requests to the actual gateway at 127.0.0.1:5083. Stop the gateway and refresh to verify the unavailable state. CI runs the contract tests and production build, and checks that the development proxy returns real gateway liveness from a built .NET gateway. An invalid or non-success response is never interpreted as healthy.

For a hosted separate API, set public build variable `VITE_GATEWAY_ORIGIN` to the verified API HTTPS origin (not a secret or a URL path). The production API must first implement a narrowly scoped CORS policy for the verified frontend origin, or be served behind a same-origin reverse proxy. No deployment or public access claim is made here. The anonymous session lifecycle has a separate same-origin setup below.

The client does not poll automatically; checks occur on initial load and explicit refresh, with an eight-second timeout. The displayed status is process liveness only, never dependency readiness.

## Local visual/declarative draft editor (CG-05b)

The Policies section creates and edits bounded draft rules without storing credentials, making remote calls, or activating a policy. Visual edits immediately update JSON. JSON edits must be explicitly validated and applied or discarded before visual edits resume. The local schema mirrors the current engine's fixed selectors, allow/deny, field/mask and row-scope constraints; it is not a server API contract and cannot authorize access. See the opt-in private operator integration below; local draft editing still does not send requests. Node tests exercise round-trip validation, malformed and oversized draft rejection. No live deployment claim.

## Private operator integration (CG-05c)

The local editor remains the default. The optional private operator controls require
`VITE_ENABLE_PRIVATE_OPERATOR=true` at build time, a secure HTTPS frontend, and either
the same HTTPS origin routed to the gateway or `VITE_GATEWAY_ORIGIN` set to the
verified HTTPS gateway origin with narrowly scoped CORS configured independently.
The current HTTP development proxy is intentionally not sufficient for operator
credentials. No browser credential is accepted by this UI over HTTP. Do not use a
public preview or a third-party shared frontend for private credentials.

Use the configured fictional workspace UUID and the operator-only 64-hex-character
bootstrap provided independently through an approved secure channel. Never put
a bootstrap, bearer token, signing key, or database credentials in build variables,
commands, URLs, logs, or source. The bootstrap input clears when submitted; the
short-lived bearer is held in memory only, never browser storage/cookies.
Explicit logout invokes the real revocation route and clears local state even if
revocation cannot be confirmed. Tab close/reload discards local state; server
expiry remains the upper bound, not a guarantee of immediate revocation.

The operator drafts endpoint accepts only customer/read/support rules, reader or
policy-admin roles (or null for a deny), workspace/actor-owned row scope, and
name/email fields. The console rejects unsupported local draft selectors rather
than silently broadening or narrowing them. It saves a new immutable version,
simulates that exact server version, displays aggregate real review counts, and
requires an explicit reviewed activation. Editing a draft resets its review; the
server also fences review generation, current grants, scope, and live session.
There is no automatic activation, retry, or rollback. Any unconfirmed activation
must be investigated and reviewed again; this is not public signup or a production
readiness claim. Local Node tests cover strict origin, request route/header/body
contracts, review validation, expiry and revocation. Actual gateway HTTP/PG tests
remain the backend security evidence. The private replay/fault and policy workflows have a disposable real browser
CI test (below); other private operator workflows and secure hosted integration
remain pending.

## Private operator lineage (CG-10a)

Start a private operator session using the HTTPS setup above. The configured
workspace needs customer lineage capture and lineage reads enabled. The current
human session needs the separate `demo:lineage:read` grant. To open lineage from
the customer action, the session also needs customer read permission and an
active policy allowing the synthetic projection.

Use **Read customer and open lineage** to make an audited synthetic customer
read. The console uses the opaque `cg-lineage-root-id` response header and
discards the customer response body. With separate HTTPS origins, configure the
gateway or reverse proxy to expose that header to the verified frontend origin.
Use **Open node** with a known node UUID to inspect lineage directly.

The console shows a bounded, one-hop view with incoming and outgoing edges,
relation, observed or inferred confidence, and available evidence event IDs.
Select an adjacent node to navigate one hop at a time. The view flags truncation
and distinguishes an empty neighborhood from an unavailable node. Lineage
stays in the current session and clears on expiry and sign-out.

## Anonymous demo sessions and scenarios (CG-17d–e)

The overview displays these controls only when built with
`VITE_ENABLE_ANONYMOUS_DEMO=true` and loaded over HTTPS. Serve the web app
and the gateway's `/api/demo/anonymous/session`,
`/api/demo/anonymous/session/revoke`, and
`/api/demo/anonymous/scenarios/{slug}` routes on the same HTTPS origin.
Enable the gateway feature and run its migrations as described in
[anonymous demo sessions](DEMO_SESSIONS.md). The anonymous routes ignore
`VITE_GATEWAY_ORIGIN`, which can still configure liveness and private operator
requests. The standard HTTP Vite proxy does not exercise this feature.

Start allocates a server-managed session and shows its workspace, session ID
and expiry. Check verifies the current scope on the gateway. End requests
revocation and clears local state immediately. If the gateway response does not
confirm revocation, server expiry remains the upper bound. The proof lives
only in page memory, clears on expiry and page exit, and travels only in the
anonymous authorization header for Check, End, and scenario runs. Requests omit
cookies and reject redirects. Scenario requests are POSTs to six fixed paths
without a body or query string.

With an active session, select Agent over-permission, Sensitive field exposure,
Duplicate order, Payment outage, Cross-tenant attempt, or Policy regression.
Each run shows fixture steps, individual checks, and the overall result.
Policy fixtures report decisions and field names. Order fixtures model payment
and inventory outcomes for fixed synthetic inputs. These steps are modeled.
Observed traces, persisted order history, and public deployment are outside
this slice. A scenario denial can mean the session reached its action budget.
Check and End remain available while the local session is active.

Run `npm test` and `npm run build` from `apps/web` to check the browser client
contracts and compile the console. With a configured HTTPS gateway, check that
two fresh pages get distinct IDs, Check verifies each scope, End revokes
that session, and reload discards its local state. Run each registered scenario
with enough action budget, check the modeled steps and outcomes, then verify
that expiry and End clear the results. Verify the disabled build and the
standard HTTP development page omit the controls.

## Private replay and policy browser acceptance (CG-04/15)

The browser workflow builds the actual anonymous console and runs its existing
journey unchanged, then separately builds the actual private opt-in console
and executes `tests/e2e/run-private-operator.sh` against a fresh loopback-only
PostgreSQL container and HTTPS gateway. It uses synthetic committed commerce
orders in two workspaces, a random disposable operator proof and signing key,
and a local test-only certificate. The private controls exercise actual
full/selective replay and registered fault requests, rendered comparison
evidence, missing/foreign order denial, revocation and session isolation.
The same private test additionally seeds immutable default-deny policy baselines
in both workspaces, uses real draft, simulation and explicit reviewed activation
routes, verifies that declarative edits invalidate stale review controls, checks
unauthenticated, foreign and stale-review denials, and checks that the committed
active pointer references exactly one new review at the prior generation.
It compares all foreign policy rows as well as the unchanged commerce/outbox
rows. No real account or service is contacted. The private build is not the hosted
anonymous build; this is not a public deployment or full policy, historical
branch or replay acceptance claim.

To reproduce in an isolated development environment with Docker, .NET 10,
Node 24, OpenSSL and installed Playwright chromium, build the gateway in Release,
run `VITE_ENABLE_PRIVATE_OPERATOR=true VITE_ENABLE_ANONYMOUS_DEMO=false npm run build`
in `apps/web`, then run `bash tests/e2e/run-private-operator.sh` from the repo
root. It requires the same loopback test ports as the anonymous runner;
run the journeys sequentially. All fixtures and credentials are disposable.

### Projection lineage in the private browser fixture (CG-08/10)

The same disposable journey applies the real audit and lineage migrations, seeds
one foreign-only opaque node and grants the local operator separate customer and
lineage read permissions. A baseline default-deny customer request returns no
lineage root; after the explicitly reviewed policy activation, the actual
customer read opens its observed projection graph. The browser exercises
one-hop and bounded directional traversal, opaque evidence references, endpoint
navigation, absent/foreign node denial, revocation and local state clearing.
The runner compares foreign metadata and audit rows and verifies the committed
local graph has exactly two field-to-transformation reads and two
transformation-to-output derivations, all tied to the one allowed access audit
event; the denied decision creates no edges. Only the isolated synthetic fixture
is exercised. No public deployment, general causal inference, or complete
lineage acceptance is implied.
