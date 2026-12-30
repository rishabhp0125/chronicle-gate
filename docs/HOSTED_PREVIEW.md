# Hosted core preview

CG-19 ([issue 127](https://github.com/rishabhp0125/chronicle-gate/issues/127)) prepares a single-service candidate for owner review. The December 30 handoff authorizes readiness engineering only. Provisioning, credential creation or use, database migrations, grant changes, deployment and live smoke tests each require separate owner authorization. No public endpoint, provider entitlement, billing state or live acceptance has been verified by this runbook.

## Candidate and limits

- Build `infrastructure/docker/HostedGateway.Dockerfile` from the repository root. The image builds the real React console with the anonymous demo opt-in and serves it and the ASP.NET Core API from one origin. The runtime runs as a non-root user and serves the built files from `/app/web`.
- The container listens on `PORT` with a default of 10000. Render should route the web service to that port. The image enables the consolidated hosted and anonymous-session/retention options; do not enable additional public capabilities without review.
- The public experience is limited to the registered synthetic anonymous fixture. Sessions and operations must remain bounded and isolated. It does not deliver the complete six-engine 2.0 flagship or replace the full local architecture. No real transactions, customer data or external side effects belong in the preview.
- Local Compose remains the full development profile with PostgreSQL, RabbitMQ and Redis. The hosted candidate uses bounded consolidated fallbacks. Follow [DEVELOPMENT.md](DEVELOPMENT.md), [ARCHITECTURE.md](ARCHITECTURE.md), [ROADMAP.md](ROADMAP.md) and [ACCEPTANCE.md](ACCEPTANCE.md) for the full scope and release gates.

## Configuration

| Setting | Hosted use |
| --- | --- |
| `PORT` | Platform-provided listening port, default 10000. |
| `ChronicleGate__Profile` | `consolidated`, set by the image. |
| `ChronicleGate__Hosted__Enabled` | `true`, set by the image. |
| `ChronicleGate__Demo__EnableAnonymousSessions` | `true`, set by the image. |
| `ChronicleGate__Demo__EnableAnonymousRetention` | `true`, set by the image. |
| `ChronicleGate__Web__DistPath` | `/app/web`, set by the image. |
| `ChronicleGate__Hosted__TrustedProxyIp` | Required exact IP of the independently verified trusted proxy. Supply a single address. Never use a wildcard, trust-all setting or arbitrary forwarded headers. |
| `ChronicleGate__Demo__AnonymousPostgres` | Secret Npgsql connection string for the least-privilege anonymous runtime role. Require `SSL Mode=VerifyFull` and a trusted CA for the actual hostname. |

The proxy configuration trusts only `X-Forwarded-Proto` from the configured peer. Before production use, independently establish the actual immediate proxy IP and verify that the edge overwrites any client-supplied value and that direct access cannot bypass the edge. If the provider cannot supply a stable, verifiable single peer or those checks fail, stop and review the design. Do not substitute trust-all forwarding. Do not bake secrets into the image, commit them, place them in command history or log connection strings.

Use the provider's verified connection details. Supabase's session pooler on port 5432 is an option when direct connectivity is unavailable, including on IPv4-only networks. Confirm the custom role's pooler username format, hostname, certificate chain and connectivity for the selected endpoint. Use the system trust store or an explicitly provisioned trusted CA as appropriate and verify hostname validation. Do not disable TLS verification. See [Supabase connection options](https://supabase.com/docs/guides/database/connecting-to-postgres) and [SSL connection guidance](https://supabase.com/docs/guides/database/psql).

## Database separation

Use a separately authorized migration identity to apply reviewed migrations to an isolated target database. The application runtime must not run migrations or own the schema. The disposable harness exercises these intended runtime privileges on the `chronicle_gate` schema.

| Object | Runtime privilege |
| --- | --- |
| `chronicle_gate` | USAGE |
| `chronicle_gate.workspaces` | SELECT, INSERT, DELETE |
| `chronicle_gate.anonymous_demo_sessions` | SELECT, INSERT, UPDATE, DELETE |
| `chronicle_gate.anonymous_scenario_runs` | SELECT, INSERT, DELETE |

No other application table privileges or schema CREATE are intended. A separate follow-up must implement and verify the migration runner and grants against the actual migration history. Before any live action, the owner should review the target and migration SQL, take an appropriate recovery checkpoint, approve the privileged execution separately, and verify applied migration versions. Verify effective privileges including inherited roles, PUBLIC grants, ownership, default privileges and any sequence requirements. Test allowed operations and denied access to unrelated tables, DDL and migration operations using the runtime identity. Confirm the gateway does not possess the migration credential. Record sanitized evidence and revoke temporary migration access as appropriate. The disposable harness does not establish live grants or migration readiness.

## Local readiness checks

From the repository root, build the candidate with Docker.

```sh
docker build -f infrastructure/docker/HostedGateway.Dockerfile -t chronicle-gate-hosted:local .
```

Use only a disposable database and test credentials for local checks. The build requires access to the base images and package registries. Exercise HTTPS through a controlled proxy with its exact peer address configured. Verify the real console loads and completes the registered anonymous journey against the same origin. Exercise separate sessions and denial boundaries, spoofed forwarded headers, direct-bypass attempts, missing or invalid configuration, and database unavailability. Confirm secrets do not appear in logs.

- `GET /health/live` reports process liveness.
- `GET /health/ready` performs a bounded database probe. An unavailable database or invalid configuration must prevent readiness; liveness alone does not establish usability.

Record actual commands and results with the tested commit. Container or browser tests and CI results must be independently recorded for the candidate commit before release. This document does not assert a passing CI run or live smoke test.

## Owner deployment checklist

1. Verify both projects' combined hosting spend remains exactly $0. Check Render and database account eligibility, current free plan limits, shared instance-hour usage, outbound transfer, database/storage limits and billing controls. Confirm no card, paid trial, auto-upgrade, credits or paid fallback is required. Stop if a no-charge configuration cannot be established. See [Render free service limits](https://render.com/docs/free) and [Supabase pricing](https://supabase.com/pricing).
2. Obtain explicit approval for the particular service, database, credentials, migrations, grants and deployment. Review the exact candidate commit, required CI and local security evidence. Confirm a recovery owner and rollback point.
3. After approval, create or select the isolated free database and apply the separately reviewed migration and runtime grants procedure. Verify TLS and effective runtime permissions. Keep privileged credentials out of the service.
4. After approval, configure one Render Free Docker web service with the Dockerfile path above and repository-root build context. Set secrets in the provider's secret settings, configure the verified proxy IP and use `/health/ready` as the health check. Verify the service's assigned port and the edge overwrite and direct-access checks before public use.
5. After approval, check HTTPS, readiness and a fresh browser session through the actual public URL. Verify same-origin API calls, isolation, bounded operations and sanitized logs. Record the exact deployed commit, endpoint, measured results and quota state. Stop the service if any security, budget or functional gate fails.
6. Expect cold starts. Render Free services spin down after 15 minutes without inbound traffic and may take about a minute to start. Do not use keepalive traffic. Monitor the shared quota and stop at the limit. Do not upgrade or switch to paid resources automatically.

## Rollback

Stop or suspend the service if the candidate is unsafe or exceeds the approved free envelope. Roll back only to an owner-approved previously verified image or commit with compatible schema and configuration. If none exists, keep the service stopped. Database rollback or restore requires separate owner review of migration compatibility and recovery data. Revoke or rotate exposed credentials through the approved process. Verify readiness, security boundaries and a fresh synthetic journey before resuming, and record the outcome.
