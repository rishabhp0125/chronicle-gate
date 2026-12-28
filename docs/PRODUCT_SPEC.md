# Final product specification

ChronicleGate — Distributed Application Governance & Replay Platform. Design accepted by the owner; implementation authorized following the verified setup unlock. Aimed at engineers integrating microservices and AI agents, security/data engineers and developers investigating distributed application failures. It governs what data may be accessed, tracks observed causal execution, and simulates alternatives using sandboxed, instrumented workloads.

## Final decisions (all 38)

| # | Decision | Approved selection |
|---:|---|---|
|1|Scope|Unified microservices and AI agents|
|2|Integration|Hybrid API gateway plus SDK|
|3|Replay|Historical/isolated/counterfactual replay|
|4|Demo|Fully interactive synthetic application ecosystem|
|5|Budget|$0 combined across both projects|
|6|Identity|Unified human/service/application/agent identity and authorization; JWT, scoped service credentials, RBAC, ABAC|
|7|Policy|Version-controlled contextual policies, deterministic default-deny, explicit denial precedence|
|8|Policy creation|Visual + declarative synchronized policy builder|
|9|Data protection|Field filtering, masking, redaction, row restrictions, tenant isolation|
|10|Lineage|Multi-level source, dataset, logical record, field, transformation, destination and derived-output lineage where observed|
|11|Audit|Tamper-evident append-only event history (not a guarantee of tamper-proof storage)|
|12|Policy deployment|Draft → simulate → impact review → manual activation → monitor/rollback|
|13|Tracing|Causal distributed traces; trace/span IDs, parent-child, correlation and causation IDs, API and message propagation|
|14|State reconstruction|Event sourcing with snapshots for supported instrumented services|
|15|Replay modes|Historical observer, full, selective and counterfactual sandboxed replay|
|16|Branches|Persistent hierarchical execution branches|
|17|Fault injection|Configurable simulated faults only in registered sandbox workloads|
|18|Comparison|Multi-dimensional security, data/state, performance, reliability and event-sequence diff|
|19|Incident analysis|Algorithmic baseline plus optional free-only grounded AI assistant|
|20|Scenario testing|Reusable automated scenario suites with assertions|
|21|Demo domain|Synthetic e-commerce|
|22|Website access|Public session-isolated demo and authenticated developer workspaces|
|23|Demo mode|Guided walkthrough and open sandbox|
|24|Demo scenarios|Comprehensive scenario library (six required scenarios below)|
|25|Layout|Hybrid developer console, feature pages and linked investigation workflows|
|26|Reporting|Downloadable JSON traces, CSV metrics, private/shareable sanitized investigation reports|
|27|Assistant placement|Contextual deterministic findings and optional global grounded assistant|
|28|Visual design|Professional adaptive light/dark responsive developer console|
|29|Backend|C# ASP.NET Core|
|30|Topology|Full local distributed architecture and consolidated publicly hosted profile|
|31|Hosting|Hybrid cloud; free-only permanent hosting first, Azure optional|
|32|Infrastructure|Docker Compose, optional Kubernetes manifests, Azure Terraform definitions|
|33|Data infrastructure|PostgreSQL, RabbitMQ, Redis; documented bounded/appropriate fallbacks for free host|
|34|Testing|Unit, integration, API contract, security, end-to-end, load, container scans|
|35|GitHub|Production-style issue/branch/PR workflows, meaningful commits|
|36|CI/CD|Quality gated CI/CD, deployment health and smoke verification|
|37|Structure|Public monorepo with distinct modules|
|38|Priority|Production-quality functional core, then advanced extensions; cloud quotas/LLM optional|

## Functional modules and user journeys

- Gateway intercepts approved requests, evaluates identities and policies, returns only approved records/fields; SDK reports authenticated, scoped service events. Identities have expiring/revocable credentials. Never trust arbitrary client "purpose" claims without validated context.
- Policy engine stores immutable versions and explains a decision. Declarative schema validation, constrained UI/code editor, simulation using recorded metadata, explicit human activation and rollback. Rules default deny, explicit deny takes priority; policy version associated with decision. Server-side masking and field access, row filters and tenant checks.
- Event processor records event ID, timestamp, actor/resource references, correlation/causation, parent trace/span, policy version and outcome. Hash-linked records detect modifications within trust model. Never record raw secrets or unrestricted sensitive values. Distinguish directly observed lineage/causality from inference; chronology alone does not prove causality.
- Replay engine reconstructs registered application states from events/snapshots, models clocks and random seeds; historical mode only observes, full/partial/counterfactual replay uses isolated state and fake service dependencies, not external effects. Branches reference parent and selected point, state references, modifications, policy version and outcomes. Comparison engine identifies event/state differences, metrics, and access decisions.
- Fault injection targets only bounded synthetic workloads (delay, timeout, outage, duplicate/dropped/misordered events, invalid schema, downstream failure and policy conflict). Scenario suites declare test cases and expected state. Analysis engine derives likely findings from evidence; optional AI explains retrieved authorized context with uncertainty, no paid dependency.
- Demo pages: Overview, Identities, Policies, Executions, Data Lineage, Replay Lab, Fault Lab, Test Suites, Integrations, Settings. Cross-link investigations. Responsive light/dark UI; provide guided and open demo sessions with expiration, quotas and isolation. Exports are sanitized, private by default; never leak another tenant's records.
- Core demo services: customer profile, orders, inventory, payment simulation, AI-support agent (non-LLM tool simulation acceptable when free LLM unavailable), scenario controller. All data and transaction effects synthetic.

## Six required scenario families

1. Excessive AI support permissions → request scoped and simulation shows updated decision.
2. Sensitive field exposure in an intentionally permissive synthetic policy → new policy removes restricted data.
3. Duplicate order message → enforce idempotence and show replay state differences.
4. Payment service outage → fake fault, inspect trace, test retries/recovery.
5. Cross-tenant access attempt → deny isolated demo request and verify no exposed record.
6. Proposed policy regression → simulate historical legitimate request, review changed outcome before activation.

No production-grade security certification, arbitrary third-party replay, unbounded chaos target, model inference guarantee or benchmark claim is in scope. Optional/stretch advanced lineage, all replay modes, Kubernetes and Terraform execution, hosted message broker/cache, global LLM and complex scenarios depend on demonstrated feasibility, without removing decisions from roadmap.

## ChronicleGate 2.0 — approved December 28, 2026 (CG2-00)

All original 38 decisions remain required, with the following approved Option C decisions 39–48. The initial startup wedge is AI-agent security policy verification, while retaining traditional distributed application support. The six engines are integrated and must not be represented as completed until verified.

- **39 Counterfactual Impact:** immutable branch references, registered adapters, historical/full/selective/counterfactual/batch replay, seeded clock and inputs, policy/tool/response/fault/approval/flag changes, side-by-side outcomes for authorization, completion, latency, state, reliability and human approval burden. Resource caps, evidence coverage, abstention and no external effects.
- **40 Automatic Security Policy Optimization:** permission graph, excess/unused/conflicting/restrictive policy analysis, preserve declared rare legitimate operations; bounded candidate generation/templates and Z3 where feasible; replay candidates, enforce hard security/invariants, rank or Pareto-set soft outcomes, evidence/diff/uncertainty/infeasibility; continuous assessment, manual authorized activation and rollback only.
- **41 Chain of Consequence:** evidence-linked identity/tool/call/service/data/state/transaction/invariant graph, observed/derived/inferred/unknown edge distinctions, upstream/downstream, root cause hypotheses, blast radius, explicit modeled cost assumptions and alternative comparison; no causality solely from temporal proximity.
- **42 Incident-to-Regression:** authorized event selection, bounded dependency-aware delta debugging, sanitized fixture and assertions, C#/xUnit and portable JSON/API export, vulnerable fail/fixed pass/reintroduced failure, GitHub Actions and policy deployment gates.
- **43 Business Invariant Verification:** visual/declarative shared schema, numeric/state/uniqueness/identity/tenant/temporal/cross-service/privacy rules; deterministic assertions, state machine, FsCheck, bounded Z3 solving and reproducible counterexamples. Pass/fail/inconclusive/unsupported, evidence and bounds; hard constraints gate optimization.
- **44 Privacy-Preserving Replay:** metadata-only/redacted/pseudonymized/selective/synthetic capture, classification before persistence, tenant-scoped transformations, never raw tokens/passwords/keys, restricted mappings, fidelity-loss reporting, synthetic reconstruction, retention/expiry/deletion, scoped exports and local/self-host replay.
- **45–48:** AI and traditional apps; integration-first SDK/API/gateway/OpenTelemetry/OpenAPI/message adapters; deterministic findings plus optional independently verified no-cost/local/customer AI (untrusted evidence, no autonomous activation or external side effects); stage expanded architecture now while preserving existing scope.

Console adds Impact Lab, Optimizer, Consequence Map, Invariants, Regression Tests and Capture Policies to original navigation. Synthetic scenarios S01–06 remain; S07 unauthorized refund, S08 optimizer, S09 downstream consequences, S10 incident-to-test, S11 excess refund, S12 approval order, S13 sanitized replay, S14 historical-policy comparison. Flagship: unauthorized refund → consequence trace → candidate policy → simulated comparison → hard invariant gate → regression fixture → authorized sandbox activation → catch reintroduced regression. Privacy throughout. Public demo isolated, bounded and expiring; private by default.
No paid AI, purchased credits, paid hosting, production mutations, enterprise or formal verification claims. Saved product reference: ChronicleGate_2.0_Specification.pdf (Dec 28). Release dates in ROADMAP override earlier proposed dates.
