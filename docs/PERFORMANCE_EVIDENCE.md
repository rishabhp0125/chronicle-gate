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

### Dependency remediation candidate (December 31)

The previous full-profile scan failed on Alpine packages and the PostgreSQL image's signed but outdated Go-built gosu 1.20 binary. The local-only PostgreSQL derivative retains major 17 and Alpine 3.25, updates distro packages, replaces the sole privilege-drop invocation with Alpine's maintained su-exec, and removes the obsolete executable. It fails the build if the expected entrypoint invocation changes. Actual CI must verify non-root PID 1, authenticated SQL, persistence after restart, and the unchanged full scan. Upstream sources: [Postgres image](https://github.com/docker-library/postgres/blob/5f4fd2610c1a678ef1bc7ec2962e39f32d895387/17/alpine3.25/Dockerfile), [entrypoint](https://github.com/docker-library/postgres/blob/5f4fd2610c1a678ef1bc7ec2962e39f32d895387/docker-entrypoint.sh), [gosu build](https://github.com/tianon/gosu/blob/1.20/Dockerfile), [Alpine su-exec package](https://github.com/alpinelinux/aports/blob/3.25-stable/main/su-exec/APKBUILD).

RabbitMQ 4.3.9 Alpine is a supported candidate with newer OS/runtime packages ([upstream Dockerfile](https://github.com/docker-library/rabbitmq/blob/5e67531b36dfe93ecdf4c33b910bae07e4919d5e/4.3/alpine/Dockerfile)). Its local data volume is explicitly versioned (`rabbitmq-data-v43`); old 4.1 volumes are retained, not mounted or automatically deleted. Existing persistent broker state requires an operator-approved staged 4.2 migration or documented export/import according to [RabbitMQ upgrade guidance](https://www.rabbitmq.com/docs/upgrade); do not directly mount old volumes into 4.3.9 or assume rollback compatibility. CI uses fresh disposable synthetic volumes. Redis remains 7.4.12 but uses the official Bookworm variant ([Dockerfile](https://github.com/redis/docker-library-redis/blob/346d38e447b5f2266de15081b60f952448c93594/debian/Dockerfile)); the shell command runs as its documented UID/GID 999, verified from PID 1, with existing auth, bounds and no persistence unchanged.

These are candidate fixes, not evidence of a successful scan. No vulnerability exclusions or disabled checks; hosted configuration is unchanged.

First remediation trial at `2829f0a6c451d5935238ce5c1b410af745fb374e` ([infrastructure run](https://github.com/rishabhp0125/chronicle-gate/actions/runs/52977928929)): both gateway profiles, all authenticated dependency checks, non-root PostgreSQL/Redis and PostgreSQL restart persistence passed; both gateway images and the PostgreSQL image passed Trivy. RabbitMQ 4.3.9 Alpine retained three BusyBox HIGH findings (fixed revision 1.38.0-r12); Redis Bookworm had 11 HIGH and one CRITICAL (Debian zlib CVE-2023-45853, marked will_not_fix). The full quality gate failed. Second candidate applies current Alpine package upgrades to the same RabbitMQ release and returns Redis to the official [7.4.12 Alpine 3.22 source](https://github.com/redis/docker-library-redis/blob/346d38e447b5f2266de15081b60f952448c93594/alpine/Dockerfile), applying current distro upgrades. The Alpine Redis account is UID 999/GID 1000, explicitly verified in the PID 1 test. All previous privilege, storage, authentication, and unchanged image-scan checks remain required; no exclusions. These local derivative images are security-refreshable builds rather than byte-identical reproducibility promises; each actual exercised immutable local ID is scanned.


## Local outbox operator process acceptance (CG-06/18)

The existing Demo.Tests job also builds the actual `OutboxRunner` executable as a project dependency and runs it as a separate process against disposable loopback PostgreSQL and RabbitMQ endpoints. It uses synthetic commerce scenarios in distinct selected workspaces and a non-selected control, compares durable receipts and projections, and repeats a drained invocation to check idempotence. Both fixed transport modes are exercised separately. No live database, broker, public service or arbitrary operator configuration is used.

The detailed console logger emits aggregate per-trial receipt count, elapsed process wall-clock seconds and verified receipts per second. Startup, finite schedule waits, and local transport overhead are included; verification queries occur after timing. Interpret these as small, bounded, sequential synthetic dispatch measurements, not peak or sustained production capacity. Record actual successful CI run, exact tested commit, trial sizes and values in [issue #141](https://github.com/rishabhp0125/chronicle-gate/issues/141); no metric is established by the planned test alone. Reproduce using the disposable image builds and Demo.Tests command in [OUTBOX.md](OUTBOX.md), adding `--logger 'console;verbosity=detailed'`.
