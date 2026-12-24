# Release acceptance criteria — not yet performed

## Setup gate (before product implementation)

- [ ] Separate project repository and development context confirmed.
- [ ] README, AGENTS, spec, architecture, roadmap, acceptance and workflow tracked in remote.
- [ ] All 38 approved product decisions preserved.
- [ ] Verify GitHub identity/read/write without exposing any token; genuine planning commit/issue visible.
- [ ] Scheduled execution context can read repository; verify actual run and its output.
- [ ] No product feature source, cloud resource, spend commitment or unrequested paid plan created.
- [ ] Lead reports blockers and explicitly requests owner authorization before changing setup lock.

## Release gate

- [ ] Functional public web frontend/back end (not just mock data); URLs, health checks and smoke test measured.
- [ ] Anonymous public demo has bounded isolated sessions, state, expiration and rate limits; authenticated workspace with permissions.
- [ ] All six required synthetic scenarios documented, executed, and expected outcomes verified (agent over-permission, field exposure, duplicate order, fake outage, cross-tenant attempt, policy regression).
- [ ] Default-deny conflict resolution, field/row filtering, tenant isolation and credential expiry/revocation tested server-side. No unauthorized data access through audit, replay, UI, exports or AI tools.
- [ ] Actual trace propagation and observed lineage tested; distinguish unknown/inferred edges.
- [ ] State reconstruction for instrumented reducers, snapshots, policy-version replay and actual execution diff verified.
- [ ] Replay/fault simulations restricted to sandbox; no real external effects. Tamper-evident chain verification tested.
- [ ] Required quality gates pass: xUnit, Testcontainers, API contracts, Playwright, k6 bounded benchmark, Trivy; optional checks labeled not performed instead of invented.
- [ ] Measured event throughput/policy latency/replay correctness and latency; record input size, environment, repeated runs and errors. No target metric is claimed achieved until measured.
- [ ] Full development profile reproducible with setup instructions; document hosted profile limitations.
- [ ] $0 verified in actual provider account; no paid tiers or auto-upgrades enabled, resource caps applied, fail closed at limits.
- [ ] LLM optional; deterministic findings available without paid inference.
- [ ] Final limitations, authorship, unresolved work and genuine commit history documented.

No certification/prod-grade guarantee. If a required feature cannot ship in time, release must describe it as deferred, never mark checkbox complete without evidence.
