# 21-day internal release + 9-day validation buffer — ChronicleGate (December 24–January 22)

Status: both independent scheduled setup preflights verified; implementation authorized upon merge of the unlock PR. The table is a prioritized work plan, not work already performed. A meaningful issue/PR per scoped item; tasks advance only after setup verification and owner approval. The lead selects non-overlapping scopes; assigned subagents return test results to lead.

| Phase | ID | Deliverable | Owner scope / dependencies | Verify |
|---|---|---|---|---|
|Setup|S0|Approved docs, AGENTS lock, separate repo and automation access test|Lead, setup only|Inventory and remote read/write proof; no product source|
|Days 1–2|CG-01|Scaffold contracts + full local and consolidated profiles|Backend/infra; S0 unlock|Build and run smoke tests|
|Days 2–3|CG-02|Postgres tenant data model + migrations|Backend; contracts|Testcontainers migration and isolation|
|Days 3–4|CG-03|Authentication, identity, RBAC/ABAC, credential revocation|Security/backend; CG-02|Identity and tenant denial tests|
|Days 4–5|CG-04|Versioned policy evaluation, masking, constraints and draft workflow|Policy specialist; CG-03|Default denial, conflict, field/row isolation and rollback tests|
|Days 2–5|CG-05|Console baseline and visual/code policy builder|Frontend; shared contracts|Vitest as applicable and inspection|
|Days 3–5|CG-06|Transactional outbox / RabbitMQ / Redis or bounded fallbacks|Backend/infra; CG-02|Integration, bounded retries, duplicate delivery tests|
|Days 5–6|CG-07|Tracing, correlation, SDK and sanitized hash-linked audit|Systems specialist; CG-06|Trace propagation, tamper detection, secret redaction|
|Days 6–7|CG-08|Observed lineage and provenance graph|Backend/graph specialist; CG-07|Field relationship and inference labels|
|Days 5–7|CG-09|Synthetic five-service ecosystem and scenario controller|Backend; CG-04/06/07|Test only synthetic records and no external effect|
|Days 6–8|CG-10|Overview/executions/lineage/identities UI|Frontend; CG-05/07/08|Playwright core trace workflow|
|Days 7–8|CG-11|Supported reducers and bounded snapshots + historical view|Replay specialist; CG-07/09|Expected-state reconstruction|
|Days 8–9|CG-12|Isolated full/selective/counterfactual replay and hierarchy|Replay specialist; CG-11|Model clocks/seeds; repeatability, no side effects|
|Days 9–10|CG-13|Fault simulator and execution comparisons|Systems specialist; CG-12|Sandbox target restriction and state diffs|
|Days 10–11|CG-14|Scenario test suites and reviewable policy impact simulation|Backend; CG-04/13|Expected outcomes and manual policy activation|
|Days 9–11|CG-15|Replay/Fault Lab and Test Suites UI|Frontend; CG-11–14|Guided and sandbox interaction E2E|
|Days 10–12|CG-16|Algorithmic incident findings and exports; optional LLM|Backend/AI; CG-08/13|Evidence-only analysis, authorization, no external cost|
|Days 10–12|CG-17|Public demo sessions, guided journeys, SaaS workspace limits|Security/frontend; CG-09/15|Tenant and session isolation, bounded creation|
|Days 2–14|CG-18|Quality checks and load/scan result documentation|Quality lead; all core|xUnit, Testcontainers, Playwright, k6, Trivy|
|Days 1–5 readiness; 11–13 deployment|CG-19|Deploy candidate free-only profile; verify smoke and quota|Infra; CG-18|Public endpoint works, no charges, disclose cold starts|
|Days 13–15|CG-20|User docs, API spec, integration example, demo walkthrough, release|Lead; CG-19|Acceptance reviewed and actual measured results|

Version 1 core prioritizes policy, tracing, state/replay/fault scenarios, demo and live backend. Advanced nested branch depth, all lineage granularities, optional LLM, Kubernetes execution and cloud Terraform deployment are capacity-dependent. Preserve roadmap decisions; if time blocks, accurately report scope pending, no claim of finished features. User travels; no continuous or unattended progress guarantee. Verify runner access & scheduled workflow before relying on it.

## Day-by-day execution target (EST)

Owner approved a 21-day internal feature-complete, tested and live target (January 13, 2027), with nine additional days through January 22 for quality, deployment, remaining approved work and release verification, on December 24, 2026. Day 1 already has CG-01a merged (gateway liveness, contracts and CI); continue from the actual Git checkpoint. These are timeboxed targets, not acceptance claims; no unchecked work becomes complete by date alone. Do not drop required scope or change architecture without explicit approval. Use small parallel non-overlapping issue scopes and one integrator for migrations/contracts. Pull forward tests, security checks and deployment readiness rather than waiting until the last run.

The original Day 1–15 sequence remains an aggressive stretch plan, including the early hosting checkpoints, not a deadline that overrides quality. Pull work forward as dependencies allow; Days 16–21 close any remaining approved core work and Days 22–30 are reserved for testing/deployment hardening, unresolved work, and conditional extensions where feasible. If everything passes earlier, release earlier; do not create filler work. Date targets are not guaranteed and do not reduce product scope.

| Day | Date | Critical outcome |
|---|---|---|
| 1 | Dec 24 | CG-01b infrastructure profile and start hosting entitlement/access audit (CG-19); checkpoint CG-01a evidence. |
| 2 | Dec 25 | Local Compose gateway/PG/broker/cache smoke; CG-02 migrations and CG-05 frontend shell in parallel; CI quality checks. |
| 3 | Dec 26 | Tenant model and credential foundations; bounded outbox/RabbitMQ/Redis local wiring; integration suite. |
| 4 | Dec 27 | CG-03 identity/RBAC/ABAC enforcement and revocation; CG-04 policy engine; console consumes actual API. |
| 5 | Dec 28 | Policy version/simulation/masking/rollbacks with denial tests; outbox/idempotency; synthetic scenario services. Confirm deploy route and user action needed. |
| 6 | Dec 29 | Trace propagation, causal metadata and sanitized hash-linked audits; synthetic service integration; observed lineage. |
| 7 | Dec 30 | Lineage graph and trace/policy/identity UI; all six scenario families wired; reducer/snapshot contract. |
| 8 | Dec 31 | State reconstruction, historical replay and deterministic sandbox; frontend execution/lineage flows validated. |
| 9 | Jan 1 | Full/selective/counterfactual replay, execution branches and fault constraints; actual replay/UI integration. |
| 10 | Jan 2 | Fault simulator, comparisons and scenario assertions; replay and fault UI; deterministic incident findings. |
| 11 | Jan 3 | Test suite and policy regression flows; public demo isolation, bounded sessions, sanitized reporting; first release-candidate deployment if eligibility verified. |
| 12 | Jan 4 | Public demo guided/open journeys and grounded findings; exports/API/SDK docs; evaluate all required scenarios and security boundaries. |
| 13 | Jan 5 | Both frontend/backend public URLs targeted; actual fresh-session demo smoke, health and budget verification; fix blocked core features first. |
| 14 | Jan 6 | Quality freeze: Playwright, xUnit, Testcontainers, contract/security, k6 bounded measurements, Trivy; repair defects; document evidence and free-profile limitations. |
| 15 | Jan 7 | Stretch preliminary release gate, fresh public smoke, quota/billing proof, reproducible full local profile, walkthrough and actual release/resume evidence. |
| 16 | Jan 8 | Resolve any remaining core policy, identity and lineage acceptance gaps; verify migrations, authorization and data handling. |
| 17 | Jan 9 | Close replay/branching/fault and deterministic scenario acceptance gaps; integration regression. |
| 18 | Jan 10 | Finish required console, reporting, incident and scenario testing workflows; audit traceability. |
| 19 | Jan 11 | End-to-end acceptance across all six scenarios, all required roles, full local profile and public candidate; address defects. |
| 20 | Jan 12 | Verify required deployment, synthetic demo isolation, load/security, quota and recovery; close remaining core gaps. |
| 21 | Jan 13 | Internal feature-complete, tested and live target; acceptance matrix with evidence and explicit remaining blockers. |
| 22 | Jan 14 | Fresh regression and dependency/security review; triage any required gaps immediately. |
| 23 | Jan 15 | Failure recovery, deterministic replay and tenant boundary stress tests; fix reproducible defects. |
| 24 | Jan 16 | Public demo reliability, deployment recovery and quota checks; validate integration example. |
| 25 | Jan 17 | Cross-browser/accessibility and load validation within free limits; repair issues. |
| 26 | Jan 18 | Complete conditional extensions only where verified available within $0 and core remains stable; otherwise record limitations. |
| 27 | Jan 19 | Final acceptance matrix and docs/SDK/export reproducibility; close outstanding core issues. |
| 28 | Jan 20 | Release candidate freeze; repeat CI, actual fresh public smoke, budget and security checks. |
| 29 | Jan 21 | Fix release-blocking defects, verify clean user walkthrough and deployment evidence. |
| 30 | Jan 22 | Final verified release target: actual public endpoints, acceptance evidence, tagged release, accurate portfolio summary and any unmet requirements. |

### Release critical path and $0 guardrail

- Day 1–3: verify available free hosting accounts, actual user permission, no-card/no-charge requirements, current provider limits and combined consumption. Identify missing account/access approvals early and notify owner; do not create card-backed trials, buy credits, upgrade tiers, enroll Azure, or broaden access. Day 5 is the hosting decision checkpoint.
- Candidates remain Cloudflare Pages, free Render consolidated backend, and Neon/Supabase free PostgreSQL; full local Compose retains RabbitMQ/Redis, with bounded documented public fallbacks. Official provider docs: https://render.com/docs/free, https://developers.cloudflare.com/pages/platform/limits/, https://neon.com/docs/introduction/plans, https://supabase.com/pricing. Render's free instance hours are shared at workspace level and outbound transfer may incur overage with payment details; verify an enforceable no-charge configuration and combined limits at deployment. Never use keep-alive tricks, paid dependencies, or unbounded services; stop safely at quota. $0 hosting across both projects is mandatory.
- Live release means real public frontend **and** API, isolated synthetic data, six real demo scenarios, validated policy/trace/lineage/replay/fault flows, and actual fresh-session tests (not static placeholders). Keep acceptance requirements in [ACCEPTANCE.md](ACCEPTANCE.md) unchanged. Deploy only within owner-authorized verified-free access and scope; if credentials/consent/billing controls are unavailable, stop and report the exact blocker.
- Optional extensions remain conditional on core quality and confirmed free resources, as originally specified (optional LLM, deep nested branches, advanced lineage, Kubernetes/Terraform execution). Implement them in remaining capacity if possible, never at the cost of required behavior, test integrity, privacy/safety, or $0.
- End every run with actual PRs/commits, test results, blockers, next task and forecast versus Jan 13 internal target and Jan 22 final target. Escalate material schedule risk that day, not on release day. If a required item is unshipped, mark it explicitly and request approval for any scope changes; no claim of complete/live without evidence. Expenditure $0 remains hard even if deployment is blocked.

## Owner-approved active 2.0 sequencing (Dec 28, 2026)

This section supersedes the dates in the previous 21+9-day table for ChronicleGate only; all CG-01–20 obligations and acceptance checks remain. Reconcile against actual merged code and CI; never mark incomplete work done. This is not a restart. Dates are forecast milestones in Eastern.

| Window | Required outcome |
|---|---|
| Dec 29–Jan 5 | CG2-00 documentation transition; remaining original foundations; Jan 3 core candidate and Jan 5 public core preview stretch (only if free access and core acceptance verified). |
| Jan 6–13 | Key engine integration: impact metrics, consequence graph, invariant verification, core integration. |
| Jan 14–22 | Constrained optimizer, incident regression, privacy, complete six-engine synthetic flagship beta; Jan 22 functional 2.0 beta. |
| Jan 23–Feb 5 | Complete advanced modes, privacy/security/reliability, test/evidence, measured live release target Feb 5. |
| Feb 6–19 | Conditional contingency for incomplete acceptance and advanced depth, not automatic scope expansion; stop meaningful development early only if all required acceptance passes and public demo observed. |

| ID | Deliverable and dependencies | Evidence |
|---|---|---|
| CG2-00 | Adopt spec, architecture, gates and workflow via docs-only PR before expanded code | Actual docs checks, merged main |
| CG-21 | Counterfactual batch impact; extend existing replay/branching | deterministic comparisons, bounded jobs, no external effects |
| CG-22 | Consequence graph; extend tracing/lineage | evidence-backed nodes/edges, scope and uncertainty |
| CG-23 | Invariants and counterexamples; shared rules | assertions, temporal/property/solver checks, bounded evidence |
| CG-24 | Policy optimizer on CG-21/23 | valid candidate, hard gate, ranked alternatives, manual activation |
| CG-25 | Incident regression on replay/incident/invariants | minimized reproduction, sanitized test export, vulnerable fail/fixed pass |
| CG-26 | Capture controls and safe reconstruction throughout all engines | prohibited values absent, fidelity and isolation |
| CG-27 | Console and API integration, original + S07–14 scenarios | real API navigation, full flagship |
| CG-28 | SDK/adapters, deterministic assistant and optional no-cost model | contracts, grounded evidence, untrusted input safety |
| CG-29 | Verified no-cost public deployment, performance and reliability | observed demo, quotas, actual test and measurement evidence |
| CG-30 | Final security, documentation and release acceptance | original + 2.0 criteria, limitations and reproducible release |

Use eight ChronicleGate sessions/day, independent from EchoGraph's four; avoid overlapping writes and duplicate work. Continue original $0 hosting checkpoint, record actual access/quota/billing/credential evidence and stop deployment if unverified. No paid resources. Feb 19 contingency is not a guarantee of completion.
