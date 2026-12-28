# Release acceptance criteria — not yet performed

## Setup gate (before product implementation)

- [x] Separate project repository and development context confirmed.
- [x] README, AGENTS, spec, architecture, roadmap, acceptance and workflow tracked in remote.
- [x] All 38 approved product decisions preserved.
- [x] Verify GitHub identity/read/write without exposing any token; genuine planning commit/issue visible.
- [x] Scheduled execution context can read repository; verify actual run and its output.
- [x] No product feature source, cloud resource, spend commitment or unrequested paid plan created.
- [x] Owner conditionally authorized on December 24; both scheduled preflights and actual CI confirmed before proposing the unlock. See [setup evidence](SETUP_STATUS.md).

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

## 2.0 additive release acceptance (CG2-00)

Retain all original gates. Track pass/fail/pending/justified N/A with actual test and deployment links, never claim a forecast is observed. Beta must exercise six real slices and integrated flagship; full release requires original scope and all applicable criteria below.

- A01–04 observed fresh-session public frontend/backend smoke, auth and tenant controls, tracing/lineage, state/branch reconstruction.
- A05 impact: measured deterministic supported batch comparison, bounded and zero external effects.
- A06 optimizer: valid ranked candidate, unsafe candidate rejected, required rare workflow preserved, manual approved activation, uncertainty/infeasibility.
- A07 consequence: known synthetic blast radius and edge evidence, inferred vs observed distinction, unauthorized graph denied.
- A08 regression: verified incident reproduction, sanitized executable/portable fixture, vulnerable fail/fixed pass/reintroduced fail.
- A09 invariants: custom rule, known violation and corrected case, reproducible counterexample, hard optimizer gate, disclosed bounds.
- A10 privacy: seeded prohibited values absent in permissible logs/persistence/exports, preserved required relations, fidelity limits, isolated replay.
- A11–13 isolated expiring anonymous demo; original + S07–14 expected outcomes; full flagship with all six engines.
- A14–19 CI unit/contract/integration/security/property/E2E/load/scan evidence; actual latency/throughput/fidelity/resource measurement with environment and counts; reproducible local; API/architecture/self-host docs; verified $0 provider state; disclose limitations/deferred work. No unsupported claims of universal formal verification or production readiness.
