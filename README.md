# ChronicleGate — Distributed Application Governance & Replay

ChronicleGate is a developer infrastructure platform in development for policy-aware data access, distributed tracing, lineage, isolated counterfactual execution replay, and scenario-based resilience testing, designed for both microservices and AI agents.

**Status: active implementation.** The repository includes an ASP.NET Core gateway, a React/TypeScript console, PostgreSQL-backed synthetic workflows, and bounded infrastructure integrations. Implemented slices include scoped operator authentication and revocation, policy evaluation and reviewed activation, audited decisions, observed synthetic lineage, historical and isolated replay, and evidence-grounded incident findings. Capabilities remain limited to supported synthetic workflows and explicit opt-in configurations. The full 2.0 flagship and release acceptance remain in progress.

See [local development](docs/DEVELOPMENT.md), [Product specification](docs/PRODUCT_SPEC.md), [Architecture](docs/ARCHITECTURE.md), [Roadmap](docs/ROADMAP.md), and [Release acceptance](docs/ACCEPTANCE.md). Development is governed by [AGENTS.md](AGENTS.md) and [Workflow](docs/WORKFLOW.md). Examples of merged implementation evidence include [operator sessions](https://github.com/rishabhp0125/chronicle-gate/pull/70), [policy management](https://github.com/rishabhp0125/chronicle-gate/pull/62), [lineage inspection](https://github.com/rishabhp0125/chronicle-gate/pull/80), [full and selective synthetic replay](https://github.com/rishabhp0125/chronicle-gate/pull/82), and [incident findings](https://github.com/rishabhp0125/chronicle-gate/pull/86). The [2.0 transition](https://github.com/rishabhp0125/chronicle-gate/pull/88) establishes the expanded scope and targets.

## Stack and planned deployment profiles

C# / ASP.NET Core, React + TypeScript, PostgreSQL, RabbitMQ, Redis, OpenTelemetry, Docker Compose; optional Kubernetes/Terraform deployment profiles; GitHub Actions, xUnit, Testcontainers, Playwright, k6 and Trivy.

## Demo vision

The intended synthetic e-commerce sandbox covers customer, orders, inventory, simulated payment, and AI-support services. Its goal is to let users trace a request, inspect policy decisions and provenance, branch an isolated execution, and compare policy or reliability outcomes. No real payments or real customer records are involved.

A live portfolio deployment remains a release requirement and must cost the owner nothing. A public deployment and its acceptance checks have not been verified here. Free-tier quotas, account eligibility, and cold starts are explicit design constraints.

## Authorship and contribution

Project direction and specification were provided and approved by Rishabh Prasad, with AI-assisted research and engineering planning. Implementation uses AI development agents under owner direction, with a transparent review and test history. The repository will not represent unperformed work as human-authored or claim benchmarks/features before verification.

## ChronicleGate 2.0 — development direction

ChronicleGate is expanding from governance, tracing and replay into security simulation, verification and governance for AI agents and distributed applications. The six approved additions are counterfactual impact analysis, policy optimization, consequence graph, incident-to-regression testing, business invariant verification and privacy-preserving replay. See [product specification](docs/PRODUCT_SPEC.md), [active roadmap](docs/ROADMAP.md), [architecture](docs/ARCHITECTURE.md) and [acceptance](docs/ACCEPTANCE.md). These are planned requirements, not a claim all six are already implemented or deployed. $0 combined hosting; January 22 beta and February 5 measured release target, February 19 contingency.
