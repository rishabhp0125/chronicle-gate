# Planned implementation backlog and milestones

Status: both independent scheduled setup preflights verified; implementation authorized upon merge of the unlock PR. The table is a prioritized work plan, not work already performed. A meaningful issue/PR per scoped item; tasks advance only after setup verification and owner approval. The lead selects non-overlapping scopes; assigned subagents return test results to lead.

| Phase | ID | Deliverable | Owner scope / dependencies | Verify |
|---|---|---|---|---|
|Setup|S0|Approved docs, AGENTS lock, separate repo and automation access test|Lead, setup only|Inventory and remote read/write proof; no product source|
|Week 1|CG-01|Scaffold contracts + full local and consolidated profiles|Backend/infra; S0 unlock|Build and run smoke tests|
|Week 1|CG-02|Postgres tenant data model + migrations|Backend; contracts|Testcontainers migration and isolation|
|Week 1|CG-03|Authentication, identity, RBAC/ABAC, credential revocation|Security/backend; CG-02|Identity and tenant denial tests|
|Week 1|CG-04|Versioned policy evaluation, masking, constraints and draft workflow|Policy specialist; CG-03|Default denial, conflict, field/row isolation and rollback tests|
|Week 1|CG-05|Console baseline and visual/code policy builder|Frontend; shared contracts|Vitest as applicable and inspection|
|Week 2|CG-06|Transactional outbox / RabbitMQ / Redis or bounded fallbacks|Backend/infra; CG-02|Integration, bounded retries, duplicate delivery tests|
|Week 2|CG-07|Tracing, correlation, SDK and sanitized hash-linked audit|Systems specialist; CG-06|Trace propagation, tamper detection, secret redaction|
|Week 2|CG-08|Observed lineage and provenance graph|Backend/graph specialist; CG-07|Field relationship and inference labels|
|Week 2|CG-09|Synthetic five-service ecosystem and scenario controller|Backend; CG-04/06/07|Test only synthetic records and no external effect|
|Week 2|CG-10|Overview/executions/lineage/identities UI|Frontend; CG-05/07/08|Playwright core trace workflow|
|Week 3|CG-11|Supported reducers and bounded snapshots + historical view|Replay specialist; CG-07/09|Expected-state reconstruction|
|Week 3|CG-12|Isolated full/selective/counterfactual replay and hierarchy|Replay specialist; CG-11|Model clocks/seeds; repeatability, no side effects|
|Week 3|CG-13|Fault simulator and execution comparisons|Systems specialist; CG-12|Sandbox target restriction and state diffs|
|Week 3|CG-14|Scenario test suites and reviewable policy impact simulation|Backend; CG-04/13|Expected outcomes and manual policy activation|
|Week 3|CG-15|Replay/Fault Lab and Test Suites UI|Frontend; CG-11–14|Guided and sandbox interaction E2E|
|Week 4|CG-16|Algorithmic incident findings and exports; optional LLM|Backend/AI; CG-08/13|Evidence-only analysis, authorization, no external cost|
|Week 4|CG-17|Public demo sessions, guided journeys, SaaS workspace limits|Security/frontend; CG-09/15|Tenant and session isolation, bounded creation|
|Week 4|CG-18|Quality checks and load/scan result documentation|Quality lead; all core|xUnit, Testcontainers, Playwright, k6, Trivy|
|Week 4|CG-19|Deploy candidate free-only profile; verify smoke and quota|Infra; CG-18|Public endpoint works, no charges, disclose cold starts|
|Week 4|CG-20|User docs, API spec, integration example, demo walkthrough, release|Lead; CG-19|Acceptance reviewed and actual measured results|

Version 1 core prioritizes policy, tracing, state/replay/fault scenarios, demo and live backend. Advanced nested branch depth, all lineage granularities, optional LLM, Kubernetes execution and cloud Terraform deployment are capacity-dependent. Preserve roadmap decisions; if time blocks, accurately report scope pending, no claim of finished features. User travels; no continuous or unattended progress guarantee. Verify runner access & scheduled workflow before relying on it.
