# 15-day release roadmap — ChronicleGate (December 24–January 7)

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

Owner approved the shorter schedule and a fully functional live $0 release target on December 24, 2026. Day 1 already has CG-01a merged (gateway liveness, contracts and CI); continue from the actual Git checkpoint. These are timeboxed targets, not acceptance claims; no unchecked work becomes complete by date alone. Do not drop required scope or change architecture without explicit approval. Use small parallel non-overlapping issue scopes and one integrator for migrations/contracts. Pull forward tests, security checks and deployment readiness rather than waiting until the last run.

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
| 15 | Jan 7 | Release gate, fresh public smoke, quota/billing proof, reproducible full local profile, walkthrough and actual release/resume evidence. |

### Release critical path and $0 guardrail

- Day 1–3: verify available free hosting accounts, actual user permission, no-card/no-charge requirements, current provider limits and combined consumption. Identify missing account/access approvals early and notify owner; do not create card-backed trials, buy credits, upgrade tiers, enroll Azure, or broaden access. Day 5 is the hosting decision checkpoint.
- Candidates remain Cloudflare Pages, free Render consolidated backend, and Neon/Supabase free PostgreSQL; full local Compose retains RabbitMQ/Redis, with bounded documented public fallbacks. Official provider docs: https://render.com/docs/free, https://developers.cloudflare.com/pages/platform/limits/, https://neon.com/docs/introduction/plans, https://supabase.com/pricing. Render's free instance hours are shared at workspace level and outbound transfer may incur overage with payment details; verify an enforceable no-charge configuration and combined limits at deployment. Never use keep-alive tricks, paid dependencies, or unbounded services; stop safely at quota. $0 hosting across both projects is mandatory.
- Live release means real public frontend **and** API, isolated synthetic data, six real demo scenarios, validated policy/trace/lineage/replay/fault flows, and actual fresh-session tests (not static placeholders). Keep acceptance requirements in [ACCEPTANCE.md](ACCEPTANCE.md) unchanged. Deploy only within owner-authorized verified-free access and scope; if credentials/consent/billing controls are unavailable, stop and report the exact blocker.
- Optional extensions remain conditional on core quality and confirmed free resources, as originally specified (optional LLM, deep nested branches, advanced lineage, Kubernetes/Terraform execution). Implement them in remaining capacity if possible, never at the cost of required behavior, test integrity, privacy/safety, or $0.
- End every run with actual PRs/commits, test results, blockers, next task and forecast versus Jan 7. Escalate material schedule risk that day, not on release day. If a required item is unshipped, mark it explicitly and request approval for any scope changes; no claim of complete/live without evidence. Expenditure $0 remains hard even if deployment is blocked.
