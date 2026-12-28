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

For a hosted separate API, set public build variable `VITE_GATEWAY_ORIGIN` to the verified API HTTPS origin (not a secret or a URL path). The production API must first implement a narrowly scoped CORS policy for the verified frontend origin, or be served behind a same-origin reverse proxy. No deployment or public access claim is made here. Authentication, tenant scopes and data UI remain future gated work.

The client does not poll automatically; checks occur on initial load and explicit refresh, with an eight-second timeout. The displayed status is process liveness only, never dependency readiness.

## Local visual/declarative draft editor (CG-05b)

The Policies section creates and edits bounded draft rules without storing credentials, making remote calls, or activating a policy. Visual edits immediately update JSON. JSON edits must be explicitly validated and applied or discarded before visual edits resume. The local schema mirrors the current engine's fixed selectors, allow/deny, field/mask and row-scope constraints; it is not a server API contract and cannot authorize access. Server persistence, simulation, explicit activation and authenticated workspace UI remain pending. Node tests exercise round-trip validation, malformed and oversized draft rejection. No live deployment claim.
