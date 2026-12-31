# Hosted core preview

CG-19 ([hosted image issue 127](https://github.com/rishabhp0125/chronicle-gate/issues/127), [migration readiness issue 129](https://github.com/rishabhp0125/chronicle-gate/issues/129)) prepares a single-service candidate for owner review. The December 30 handoff authorizes readiness engineering only. Provisioning, credential creation or use, database migrations, grant changes, deployment and live smoke tests each require separate owner authorization. No public endpoint, provider entitlement, billing state or live acceptance has been verified by this runbook.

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

Use the provider's verified connection details. Supabase's session pooler on port 5432 is an option when direct connectivity is unavailable, including on IPv4-only networks. Use a session connection, not the transaction pooler, for the migration operation. Confirm the custom role's exact provider-qualified pooler username format (it may include the project reference), hostname, database, port, certificate chain and connectivity for the selected endpoint; never infer these from another project. The database principal returned by `current_user` must still match the intended custom role. Use the system trust store or an explicitly provisioned trusted CA as appropriate and verify hostname validation. Do not disable TLS verification, substitute `Require`, accept an unverified IP/hostname, or retry on a weaker TLS mode. See [Supabase connection options](https://supabase.com/docs/guides/database/connecting-to-postgres) and [SSL connection guidance](https://supabase.com/docs/guides/database/psql).

## Database separation

Use two separately provisioned roles: `cg_hosted_migrator` owns the application schema and migration state and can apply reviewed schema changes; `cg_hosted_runtime` is an unprivileged login that serves only the anonymous preview. Neither role is a superuser, cluster role administrator, replication role, or can bypass row security. The runtime role has no membership allowing it to assume the migration role or any privileged provider role. Do not reuse Supabase's built-in API/database administration identities as runtime identities. The application runtime must not run migrations, own the schema, or receive the migration connection. The disposable harness exercises these intended runtime privileges on the `chronicle_gate` schema.

| Object | Runtime privilege |
| --- | --- |
| `chronicle_gate` | USAGE |
| `chronicle_gate.workspaces` | SELECT, INSERT, DELETE |
| `chronicle_gate.anonymous_demo_sessions` | SELECT, INSERT, UPDATE, DELETE |
| `chronicle_gate.anonymous_scenario_runs` | SELECT, INSERT, DELETE |

No other application table privileges, sequence privileges, or schema CREATE are intended for runtime. Check ownership, role memberships, effective permissions (including inherited or PUBLIC grants), and default ACLs for future objects made by the migration role. Preserve the existing two migration-history table locations in `public`; these are application-owned migration records, not runtime data. Treat unexpected inherited/default grants as a blocker; review application-owned privileges only and do not change provider system roles or unrelated objects to make checks pass.

### Offline review and approved migration

Run from the repository root at the exact reviewed candidate SHA with the .NET 10 SDK. Review tracked migrations and the runner itself before proceeding.

```sh
dotnet run --project infrastructure/hosted-migration/HostedMigration.csproj -- plan
```

The plan is an offline SQL review; it does not access the target database. Save only sanitized SQL and the candidate SHA in the owner's approved review location. Do not mistake the plan for an applied migration.

The owner must explicitly approve a separate, privileged database operation. Before approval, establish the isolated ChronicleGate database target, no-charge recovery/checkpoint procedure, and review the migration SQL, required privileges, migration history and grant changes. If the target is not empty or contains schema/history owned by another identity, do not overwrite it or transfer ownership automatically; stop and perform a reviewed compatibility and recovery assessment. Review migrations for bounded execution and compatibility before deployment. Ensure no application traffic is running during initial migration or incompatible changes.

After approval, the owner provisions both dedicated logins in the existing ChronicleGate project using supported secure provider inputs. Give the migration role database CONNECT and temporarily grant database CREATE for the initial migration. The original tenant migration creates `chronicle_gate` unconditionally, so do not precreate it. If it already exists without the recorded initial migration, stop for compatibility/recovery review. The existing migration histories use `public."__EFMigrationsHistory"` and `public."__CGDemoSessionMigrations"`; the migrator requires explicit USAGE/CREATE on `public` to create and own them. These additional bootstrap privileges are for the migration role only, not the runtime. If the intended history tables already exist, verify their ownership and compatibility; do not take ownership of arbitrary existing objects. The runtime role must only receive database CONNECT, intended application schema USAGE and the table privileges above; it must have no application, migration-history or unrelated provider object ownership and no persistent application/schema DDL, database CREATE, or application GRANT authority. The tool does not change provider-wide PUBLIC privileges, including PostgreSQL TEMP/catalog defaults; review those separately under the approved isolated project and resource limits. Never grant broad administrative role membership, broad table privileges or shared credentials. Review the migration-role defaults for newly created app objects (and any history tables) and enforce denial for runtime on all objects not in the allowlist, including future objects. Do not change provider-managed defaults cluster-wide without a separately scoped review.

The narrowly scoped bootstrap privilege template for the approved database is below. The login creation/password steps are intentionally not a SQL script: use an approved secure input flow for each credential. Replace the quoted database placeholder only with the independently verified database name, and use only the approved role/bootstrap route. Database CREATE is required for the initial migration only; separately scope and revoke that privilege after successful verification; preserve essential migration history ownership and future authorized upgrade responsibilities.

```sql
-- Bootstrap privileges only, run by the authorized owner on the reviewed target.
-- Do not execute until the roles exist and the owner has approved these grants.
GRANT CONNECT ON DATABASE "<reviewed_database>" TO cg_hosted_migrator, cg_hosted_runtime;
GRANT USAGE, CREATE ON SCHEMA public TO cg_hosted_migrator;
-- Temporary initial-migration privilege; do not precreate chronicle_gate.
GRANT CREATE ON DATABASE "<reviewed_database>" TO cg_hosted_migrator;
```

Review the existing database's PUBLIC/schema and role privileges before pursuing this template; do not fix an unexpected runtime DDL privilege by revoking provider-wide privileges without separate review. Prefer a fresh target with no application schema; the initial migration creates and owns it.

Set the following variables in the authorized operator's secure environment. The migration connection is distinct from the runtime connection, and must not be present in the deployed service. Do not put actual secrets into shell history, command arguments, source code, chat, CI inputs/logs or PR comments.

| Setting | Meaning |
| --- | --- |
| `CG_HOSTED_MIGRATION_POSTGRES` | Secret Npgsql connection string for `cg_hosted_migrator`, certificate-verified `SSL Mode=VerifyFull`, exact reviewed host and database, and verified CA if needed. |
| `CG_HOSTED_EXPECTED_HOST` | Exact verified hostname for this migration target, matching the connection configuration. |
| `CG_HOSTED_EXPECTED_DATABASE` | Exact reviewed database name. |
| `CG_HOSTED_MIGRATION_APPROVED` | Set to `YES` only after actual owner approval of this apply operation; this local guard flag is not itself authorization. |
| `ChronicleGate__Demo__AnonymousPostgres` | Distinct secret Npgsql connection for `cg_hosted_runtime` with equivalent verified target/TLS settings; set only in the runtime service's secure configuration. |

Once the secure variables and approvals are in place, an authorized operator executes:

```sh
dotnet run --project infrastructure/hosted-migration/HostedMigration.csproj -- apply
dotnet run --project infrastructure/hosted-migration/HostedMigration.csproj -- verify
```

The apply operation runs the tenant migrations before demo-session migrations, then the scoped runtime grants. It revokes PUBLIC privileges only from ChronicleGate's application schema/objects and its own two migration history tables, removes direct runtime grants within that scope and explicitly grants the allowlist; it audits default ACLs instead of changing provider-wide defaults. Unexpected privileges block verification and require owner review. Verification is separate and read-only; it uses the migration connection/expected target, not the gateway credential. A failure blocks deployment; a success does not replace an independently verified runtime login and synthetic smoke test. Never disable TLS or retry with a broader database login to work around an error. Confirm applied migration versions, expected ownership and effective privileges, including denial of unrelated app tables, history tables, DDL/role management, and permissions from default/PUBLIC or inherited grants. Confirm actual runtime login uses the intended target and current role through a secure, certificate-verifying operator connection and a read-only identity probe, e.g. `SELECT current_user, current_database();`. Verify client TLS via hostname validation and a trusted certificate (a server-side SSL view through a pooler alone is not proof of the client-to-pooler TLS connection). Exercise the intended application operations in the isolated disposable environment; for the live target subsequently exercise only the owner-approved synthetic browser journey. Avoid ad-hoc writes to live data, unreviewed grant mutations or provisioning. Record only sanitized outcomes and version IDs (no password, DSN, SQL error payload or private records). The disposable CI results are not evidence that any live grants have been applied.

After the authorized operation, unset the apply approval guard and remove the migration secret from the operator environment and any temporary access path. Restrict or rotate the migration login as approved by the owner without breaking schema ownership and future authorized migration access; never install that credential into Render. Store only the separate runtime credential in the provider's secure server-side input.

## Local readiness checks

From the repository root, build the candidate with Docker.

```sh
docker build -f infrastructure/docker/HostedGateway.Dockerfile -t chronicle-gate-hosted:local .
```

Use only a disposable database and test credentials for local checks. The build requires access to the base images and package registries. Exercise HTTPS through a controlled proxy with its exact peer address configured. Verify the real console loads and completes the registered anonymous journey against the same origin. Exercise separate sessions and denial boundaries, spoofed forwarded headers, direct-bypass attempts, missing or invalid configuration, and database unavailability. Confirm secrets do not appear in logs.

- `GET /health/live` reports process liveness.
- `GET /health/ready` performs a bounded database probe. An unavailable database or invalid configuration must prevent readiness; liveness alone does not establish usability.

For the disposable CI-equivalent hosted stack, use `bash tests/e2e/run-hosted-preview.sh` from the repository root after the Node, browser, .NET, k6 and Trivy prerequisites used by the hosted preview workflow are available. The workflow pins Linux x64 k6 v2.4.0 and Trivy v0.77.0 public release binaries by version and SHA-256; use the same reviewed packages in local Linux runs. The stack creates and removes only temporary local Docker resources, exercises the same migration utility, checks the privilege boundary, HTTPS and browser flows, redaction, a local logical dump/restore with migration-history and privilege verification in the same disposable cluster, and database outage/recovery. The restore test shares disposable cluster roles and does not establish a production role or cross-cluster recovery procedure. Do not point it at the actual provider database. Record actual commands and results with the tested commit. Container or browser tests and CI results must be independently recorded for the candidate commit before release. This document does not assert a passing CI run or live smoke test.

### Bounded hosted quality gate

The hosted acceptance harness exercises two measured trials of the loopback HTTPS anonymous API, each with two virtual users and one synthetic journey per user. It waits for the server's existing rate windows before each trial. The target is fixed to the disposable loopback origin; no configuration can redirect it to a public service. The test uses certificate verification, not insecure TLS. Each trial checks actual scenario execution, saved-result access and session revocation. Output contains aggregate counts and latency only, with no proofs, identifiers, response bodies or raw request logs. The 512 MiB gateway container and standard Linux CI runner are a constrained test environment, not a production capacity estimate; report the measured values for both trials at the exact candidate SHA. Do not extrapolate to hosted latency, event throughput, peak load, all replay modes or policy-engine standalone performance.

Trivy scans the exact built runtime image after the journey, with fresh vulnerability data and failure on any HIGH/CRITICAL finding (including unfixed findings). Scan failures, missing tools or unavailable vulnerability data block this quality gate. The cache exists only in the disposable temporary directory; no artifacts or caches are uploaded. This is not proof of absence of vulnerabilities or of a scan of every service in the full distributed profile.

## Owner deployment checklist

1. Before any mutation, verify both projects' combined hosting spend remains exactly $0. Check Render and database account eligibility, current free plan limits, shared instance-hour usage, outbound transfer, database/storage limits and billing controls. Confirm no card, paid trial, auto-upgrade, credits or paid fallback is required. Stop if a no-charge configuration cannot be established. See [Render free service limits](https://render.com/docs/free) and [Supabase pricing](https://supabase.com/pricing).
2. Review the exact candidate commit, required CI and local security evidence, then the migration plan, exact target and role privileges. Record the recovery/checkpoint method and confirm it is feasible under the approved $0 budget. Obtain explicit owner approval for the specific database roles/credentials, migrations, grants and recovery procedure. Do not create or alter any provider resources while only the readiness handoff is authorized.
3. After that approval, use only the existing isolated ChronicleGate project; apply and verify the reviewed migration and grants procedure above. Verify TLS, actual migration/runtime identities and effective privileges. Keep privileged credentials out of the service. If the runtime login or any authorization check fails, stop; verify rollback before opening traffic.
4. Obtain separate explicit approval for one Render Free Docker web service, repository-root build context, Dockerfile path above, exact verified edge peer, and provider-side secret configuration. Check free quotas and account eligibility again. Configure the verified proxy IP and use `/health/ready` as the health check. Include only the runtime secret in the service, and verify assigned port, TLS, edge overwrite behavior and lack of direct-access bypass before permitting public traffic.
5. After explicit live-smoke approval, check HTTPS, readiness and a fresh browser session through the actual public URL. Verify same-origin API calls, session isolation, bounded operations, sanitized outputs and logs, and cold start/recovery. Record the exact deployed commit, endpoint, measured results, quota and billing state. Stop the service if any security, budget or functional gate fails.
6. Expect cold starts. Render Free services spin down after 15 minutes without inbound traffic and may take about a minute to start. Do not use keepalive traffic. Monitor the shared quota and stop at the limit. Do not upgrade or switch to paid resources automatically.

## Rollback

Before any approved database mutation, establish the recovery point and record current migration versions and role grant/ownership state without private data in issue logs. Confirm a supported owner-managed no-charge backup/restore or other appropriate recovery approach for this actual project and test it in the disposable environment. If no adequate recovery/checkpoint method can be established under the free plan, stop rather than assume paid backup/PITR features.

If migration/application acceptance fails or a security/budget problem appears:

- Stop or suspend the service and prevent further runtime traffic before repair. Do not authorize more spending or weaken privileges to restore availability.
- Inspect sanitized migration history and effective permissions; don't blindly rerun failed migrations. Verify a partial application or interrupted grant step against the reviewed plan before approving any repair. The utility's verify mode is read-only; it does not reverse changes.
- Roll back only to an owner-approved previously verified image or commit with compatible schema/configuration. If none exists, keep the service stopped.
- Prefer an explicitly reviewed forward repair or verified restore from the recovery point. Automatic down migrations, destructive drops, broad ownership changes, or restoration of an incompatible schema are not part of this runbook. Database rollback/restore, credential rotation or grant reversal require separate specific approval and recovery/compatibility checks.
- Verify migration state, least privilege, TLS, readiness, security boundaries and a fresh synthetic journey before resuming. Recheck free quota and record the actual outcome, including whether a restore was tested or unavailable.
