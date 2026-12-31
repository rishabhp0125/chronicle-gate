# Core measurement evidence (CG-18)

Measurements below are bounded synthetic test results, not estimates of live capacity or a production SLA. The release criteria remain in [ACCEPTANCE.md](ACCEPTANCE.md). All commands operate against disposable local/CI fixtures, never a public or live service. No billing or hosting changes.

## Hosted preview fixture

Tested PR head: `84e54e8d85b4f5d9f23b6f8897a7dff7550be0f5`, merged as [PR #132](https://github.com/rishabhp0125/chronicle-gate/pull/132) after the four applicable jobs passed. [Hosted CI](https://github.com/rishabhp0125/chronicle-gate/actions/runs/52929771609/job/163869448355), December 31, 2026. Standard Ubuntu 24.04 GitHub Actions runner, actual 512 MiB runtime container, disposable verified-TLS PostgreSQL/HTTPS edge and k6 2.4.0. Two independent trials, two virtual users with one journey each (one over-permission fixture and one duplicate-order fixture); 61-second rate-window separation. Values rounded from emitted aggregate data.

| Metric | Trial 1 | Trial 2 |
| --- | ---: | ---: |
| Iterations / HTTP requests | 2 / 12 | 2 / 12 |
| Checks passed / total | 56 / 56 | 56 / 56 |
| Unexpected HTTP errors | 0 | 0 |
| Measured burst duration (s) | 0.118 | 0.061 |
| Requests/s within burst | 101.66 | 198.11 |
| HTTP mean / p95 (ms) | 17.86 / 42.47 | 6.95 / 19.55 |
| Policy fixture request (ms, n=1) | 43.51 | 5.33 |
| Order fixture request (ms, n=1) | 35.89 | 4.48 |
| Saved-result p95 (ms, n=2) | 8.30 | 3.86 |

These are short bursts including session setup, scenario calls, result reads and revocation. They neither establish sustained throughput nor absolute policy evaluator or replay engine latency. Small sample percentiles are descriptive only. Browser verification of all six registered original scenarios, synthetic session isolation/revocation, observed traces, saved results, and disposable logical recovery passed in the same hosted job. Trivy 0.77.0 scanned the exact built runtime image and completed with no HIGH/CRITICAL findings (including unfixed) in that run. This is not a claim of no vulnerabilities or a scan of all distributed services. The separate [gateway job](https://github.com/rishabhp0125/chronicle-gate/actions/runs/52929771534) passed 10 contract and 25 gateway integration tests, including PostgreSQL authorization and both profile smokes; [browser job](https://github.com/rishabhp0125/chronicle-gate/actions/runs/52929771516) and [docs job](https://github.com/rishabhp0125/chronicle-gate/actions/runs/52929771603) passed.

Reproduce with the repository's hosted preview workflow or its documented disposable harness ([runbook](HOSTED_PREVIEW.md)). Do not run against Render or Supabase.

## Core component measurements

The standalone policy, audit journal and registered replay measurements use the existing test projects and normal CI test suites. Review the exact measurement test source and workflow logs for workload size, repetitions, actual elapsed time, outcomes and sample limits. Passing tests assert correctness; numerical observations are reported, not compared to invented production performance targets.

```sh
dotnet test tests/unit/ChronicleGate.Policy.Tests/ChronicleGate.Policy.Tests.csproj -c Release --logger 'console;verbosity=detailed'
dotnet test tests/integration/ChronicleGate.EventProcessor.Tests/ChronicleGate.EventProcessor.Tests.csproj -c Release --logger 'console;verbosity=detailed'
dotnet test tests/integration/ChronicleGate.Replay.Tests/ChronicleGate.Replay.Tests.csproj -c Release --logger 'console;verbosity=detailed'
```

Run with the .NET 10 SDK and a disposable Docker environment for PostgreSQL-backed integration tests. No actual component metrics are established by these commands alone; acceptance depends on the recorded successful CI result at the tested SHA. Full-profile container scan results, sustained event-dispatch/end-to-end throughput, multi-tenant stress and observed public-preview performance remain outstanding.

## Full local Compose image scan gate

The standard infrastructure workflow runs `bash tests/integration/infrastructure-smoke.sh --scan-images` with the same version/hash-pinned Trivy 0.77.0 Linux x64 release as hosted acceptance. It retains the actual full local and consolidated container checks, then scans all five exercised image references by immutable local image ID (gateway, PostgreSQL, RabbitMQ, Redis, consolidated gateway). The disposable vulnerability DB is downloaded fresh for the run; subsequent scans share only that ephemeral directory. HIGH and CRITICAL findings, including unfixed findings, or scanner/database errors fail the gate. The normal local smoke without `--scan-images` is not scan evidence. Record the observed job and individual image results, including failures; no claim that scans passed without actual evidence. No cloud resources, paid runners or uploaded caches/artifacts.
