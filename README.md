# ChronicleGate — Distributed Application Governance & Replay

ChronicleGate is a planned developer infrastructure platform for policy-aware data access, distributed tracing, lineage, isolated counterfactual execution replay, and scenario-based resilience testing, designed for both microservices and AI agents.

**Status: early implementation.** The initial gateway exposes only process liveness and a validated deployment-profile contract. See [local development](docs/DEVELOPMENT.md). Authentication, distributed services, replay, and hosted demo are not yet available. The approved design is recorded in [Product specification](docs/PRODUCT_SPEC.md), [Architecture](docs/ARCHITECTURE.md), [Roadmap](docs/ROADMAP.md), and [Release acceptance](docs/ACCEPTANCE.md). Development is governed by [AGENTS.md](AGENTS.md) and [Workflow](docs/WORKFLOW.md).

## Proposed stack

C# / ASP.NET Core, React + TypeScript, PostgreSQL, RabbitMQ, Redis, OpenTelemetry, Docker Compose; optional Kubernetes/Terraform deployment profiles; GitHub Actions, xUnit, Testcontainers, Playwright, k6 and Trivy.

## Demo vision

A synthetic e-commerce sandbox with customer, orders, inventory, simulated payment, and AI-support services. Users can trace a request, inspect policy decisions and provenance, branch an isolated execution, and compare the resulting policy or reliability outcomes. No real payments or real customer records are involved.

The live portfolio deployment is required and must cost the owner nothing. No live URL or working product is available yet. Free-tier quotas, account eligibility, and cold starts are explicit design constraints.

## Authorship and contribution

Project direction and specification were provided and approved by Rishabh Prasad, with AI-assisted research and engineering planning. Implementation is intended to use AI development agents under owner direction, with a transparent review and test history. The repository will not represent unperformed work as human-authored or claim benchmarks/features before verification.

## ChronicleGate 2.0 — development direction

ChronicleGate is expanding from governance, tracing and replay into security simulation, verification and governance for AI agents and distributed applications. The six approved additions are counterfactual impact analysis, policy optimization, consequence graph, incident-to-regression testing, business invariant verification and privacy-preserving replay. See [product specification](docs/PRODUCT_SPEC.md), [active roadmap](docs/ROADMAP.md), [architecture](docs/ARCHITECTURE.md) and [acceptance](docs/ACCEPTANCE.md). These are planned requirements, not a claim all six are already implemented or deployed. $0 combined hosting; January 22 beta and February 5 measured release target, February 19 contingency.
