# Core release readiness

Snapshot of main at `5eb7249061c686da4411763fe69e527c9bc5aa55`. **Release acceptance remains pending.** Merged slices establish bounded implementation evidence; they do not establish end-to-end acceptance or a live deployment. Use [ACCEPTANCE.md](ACCEPTANCE.md) for the authoritative original and 2.0 gates.

## Merged evidence

| Area | Verified scope of merged work | Remaining verification or scope |
|---|---|---|
| Foundations | [Compose profile](https://github.com/rishabhp0125/chronicle-gate/pull/16), [tenant schema](https://github.com/rishabhp0125/chronicle-gate/pull/14), [workspace-scoped reads](https://github.com/rishabhp0125/chronicle-gate/pull/21) | Reproduce the complete local profile and verify dependency readiness. |
| Identity and policy | [Revocable operator sessions](https://github.com/rishabhp0125/chronicle-gate/pull/70), [reviewed synthetic policy API](https://github.com/rishabhp0125/chronicle-gate/pull/62), [private policy controls](https://github.com/rishabhp0125/chronicle-gate/pull/74) | Verify all role, tenant, masking and rollback paths in integrated acceptance. |
| Events and evidence | [Audited traced decisions](https://github.com/rishabhp0125/chronicle-gate/pull/56), [observed projection lineage](https://github.com/rishabhp0125/chronicle-gate/pull/72), [bounded lineage reads](https://github.com/rishabhp0125/chronicle-gate/pull/80) | One-hop observed inspection and [linked private UI](https://github.com/rishabhp0125/chronicle-gate/pull/93) do not establish all lineage granularities or browser E2E. |
| Messaging | [Bounded outbox worker](https://github.com/rishabhp0125/chronicle-gate/pull/54), [transient Redis hints and fallback](https://github.com/rishabhp0125/chronicle-gate/pull/69) | Verify real broker/cache integration and bounded fallback in release profile. |
| Replay and faults | [Historical reconstruction](https://github.com/rishabhp0125/chronicle-gate/pull/68), [full/selective replay](https://github.com/rishabhp0125/chronicle-gate/pull/82), [registered faults](https://github.com/rishabhp0125/chronicle-gate/pull/95) | Fault support is limited to PaymentOutage, PaymentRecovery and DuplicateEvent. Broader fault coverage and full integrated branching remain pending. |
| Demo and findings | [Four bounded policy scenarios](https://github.com/rishabhp0125/chronicle-gate/pull/67) and [duplicate/outage tests](https://github.com/rishabhp0125/chronicle-gate/pull/61); [bounded anonymous HTTPS session lifecycle](https://github.com/rishabhp0125/chronicle-gate/pull/94); [deterministic incident findings](https://github.com/rishabhp0125/chronicle-gate/pull/86) | Session lifecycle alone does not provide public synthetic actions or hosted TLS. Findings are evidence-grounded hypotheses. Verify all six scenarios through authorized and isolated user journeys. |

## Release checklist

- [x] Snapshot push CI succeeded for [gateway](https://github.com/rishabhp0125/chronicle-gate/actions/runs/52453353376), [web](https://github.com/rishabhp0125/chronicle-gate/actions/runs/52453353291), [infrastructure smoke](https://github.com/rishabhp0125/chronicle-gate/actions/runs/52453353375) and [documentation](https://github.com/rishabhp0125/chronicle-gate/actions/runs/52453353218). Repeat on the release candidate.
- [ ] Exercise all original scenarios, tenant denial, credential revocation, policy review/rollback, trace propagation, audit tamper detection, state reconstruction and sandbox isolation with real integration and browser tests.
- [ ] Complete additive 2.0 impact, consequence, invariant, optimizer, regression and privacy engines and the integrated flagship, including S07–14. [2.0 transition](https://github.com/rishabhp0125/chronicle-gate/pull/88) approves scope; it does not certify implementation.
- [ ] Record xUnit, Testcontainers, contract, Playwright, bounded k6 and Trivy results. Measure latency, throughput and replay fidelity with environment, input sizes, repetitions and errors.
- [ ] Verify real public frontend and API in a fresh session, with synthetic-only data, expiry, quotas and rate limits. Confirm account eligibility, enforceable limits and zero combined hosting cost before provisioning. No paid resources, card-backed trials or automatic upgrades.
- [ ] Publish reproducible local and API documentation, walkthrough, limitations and actual acceptance evidence. Record unperformed checks as pending and retain the deterministic non-LLM path.

The active roadmap targets a January 22, 2027 functional beta and February 5 measured release, with February 19 conditional contingency. Dates are forecasts and do not waive gates. No public deployment, measured performance, or production security certification is established by this inventory.

## NuGet dependency security gate (CG-18)

Integration-test tooling uses Testcontainers 4.7.0, which resolves SSH.NET 2024.2.0 by default. The high-severity [GHSA-mggc-4xg6-vcxf](https://github.com/advisories/GHSA-mggc-4xg6-vcxf) and [GHSA-q939-rpr3-3284](https://github.com/advisories/GHSA-q939-rpr3-3284) advisories identify 2026.0.0 as the patched release. The Testcontainers test projects explicitly pin [SSH.NET 2026.0.1](https://www.nuget.org/packages/SSH.NET/2026.0.1) with private assets; production projects are not modified. Keep this pin until the parent dependency resolves a verified patched release without it.

The NuGet dependency security audit workflow restores every tracked .NET project with direct and transitive auditing enabled, failing on high/critical advisories or audit-source failure. It is scoped to NuGet dependency security, not a replacement for integration, browser, container, privacy, authorization, or performance acceptance. No warnings are suppressed. CI results and exact commit are recorded in the issue/PR evidence.

## Hosted quality evidence (Dec 31)

[Bounded performance and scan evidence](PERFORMANCE_EVIDENCE.md) records the actual merged #132 hosted fixture trials and Trivy result, not whole-product acceptance. Original and 2.0 release requirements remain open. See [hosted runbook](HOSTED_PREVIEW.md) for owner-approved deployment gating.
