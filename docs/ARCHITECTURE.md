# Technical architecture — planned, unimplemented

## Boundary and topology

Gateway and developer SDK → Identity/policy engine → authorized synthetic/registered service actions. Instrumentation records metadata and causation. A transactional outbox persists events alongside state changes, RabbitMQ transports async processing, idempotent consumer handles duplicates and bounded retry/dead letter paths. PostgreSQL supplies persistent tenant-scoped versioned policy, audit, execution, lineage, branch and scenario entities; Redis caches policies and transient state. OpenTelemetry trace context propagates through synchronous and asynchronous paths; optional SignalR updates the React TypeScript console.

Modules: gateway, identity, policy engine, event processor, lineage engine, replay engine, fault simulator, scenario tests, incident analysis/comparison, reporting and shared SDK/contracts. Shared domain abstractions allow separate local services or consolidated ASP.NET Core host, without rewriting product contracts.

Registered state reducers and immutable versioned inputs drive replay. Snapshot rebuilds are bounded. External dependencies are simulated/stubbed with no real third-party effects. Causal parent/context fields and confidence distinguish observed/inferred relations. Tamper-evident hashes do not certify storage. Mask and redact at persistence and API boundaries. Logs, replay and export obey workspace-level authorization.

## Data entities (initial design)

Workspace, Identity, Role, Resource, Policy, PolicyVersion, AccessDecision, Execution, Event, Span, StateSnapshot, LineageEdge, ReplayBranch, FaultScenario, TestSuite, Investigation and AuditRecord. Tenant/workspace identifiers enforce service and database scoping; immutable history references original policy version and sanitized data references. No schema migrations created during setup.

## Proposed interfaces (design only)

- /api/identities, /api/policies, /api/policies/evaluate, /api/policies/simulate
- /api/events, /api/executions, /api/lineage
- /api/replays, /api/scenarios, /api/test-suites, /api/investigations
- Admin UI handles policy validation and approval; read-only incident assistant queries authorized trace/policy evidence. Exact contracts and models implemented only after unlock.

## Stack and deployment profiles

Full local: C# ASP.NET Core and Entity Framework Core; React/TypeScript; PostgreSQL, RabbitMQ, Redis; OpenTelemetry; REST/OpenAPI, SignalR; Docker and Compose. Optional local Kubernetes manifests and Azure-compatible Terraform definitions. Testcontainers integration, xUnit unit, Playwright E2E, k6 bounded load tests, Trivy scan, GitHub Actions on standard runners with quality gates.

Public profile: Cloudflare Pages static frontend candidate, Render free Docker host candidate, Neon free PostgreSQL candidate, CloudAMQP free RabbitMQ candidate; bounded consolidated worker and cache fallbacks if dedicated broker or Redis unavailable. Azure Container Apps alternative only after verifying owner-approved student entitlement, free/credit policy and enforceable spend constraints. No paid service, card-backed trial/auto-upgrade, or Azure/student enrollment is authorized. Approved combined budget across projects: exactly $0. Provider availability, quotas, terms, cold starts and actual costs must be checked at deployment; no claim of hosting or uptime is made. Avoid relying on expired temporary credits.

Public demo uses per-session isolation with bounded requests, replay sizes, concurrency, timeouts, data/storage TTLs and rate limiting. Use only synthetic data and simulations. If real hosted compute is insufficient, show documented profile limitations and keep full tested local environment, rather than claim unimplemented features. A functioning live application (not only static mockups) remains an acceptance requirement.

## Directory plan (future only)

- apps/{web,api-gateway}
- services/{identity,policy-engine,event-processor,lineage-engine,replay-engine,fault-simulator}
- packages/{developer-sdk,shared-contracts}
- demo/{customer-service,order-service,inventory-service,payment-service,support-agent,scenario-controller}
- infrastructure/{docker,kubernetes,terraform}
- tests/{unit,integration,security,e2e,performance}
- docs / .github/workflows

Setup intentionally created no feature source; implementation starts after the verified unlock.
