# Local infrastructure and consolidated container

CG-01b provides a Docker gateway image and two **local** Compose profiles. Docker with Compose v2, Bash, curl and Python 3 are required for the smoke tests. No provider resources are created by these files. The local profile starts PostgreSQL 17, RabbitMQ 4.1 and Redis 7.4 alongside the gateway. Only the gateway is published, on loopback (default port 5083); dependency ports are not exposed to the host.

From the repository root, generate a local-only credentials file (only on first use, never commit it):

```sh
(
  umask 077
  set -C
  {
    printf 'CG_POSTGRES_PASSWORD=%s\n' "$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
    printf 'CG_RABBITMQ_PASSWORD=%s\n' "$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
    printf 'CG_REDIS_PASSWORD=%s\n' "$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
  } > .env
)
docker compose --env-file .env -f infrastructure/docker/compose.local.yaml up -d --build --wait
curl --fail http://127.0.0.1:5083/health/live
docker compose --env-file .env -f infrastructure/docker/compose.local.yaml down
```

Run the consolidated gateway container independently after stopping the local stack:

```sh
docker compose -f infrastructure/docker/compose.consolidated.yaml up -d --build
curl --fail http://127.0.0.1:5083/health/live
docker compose -f infrastructure/docker/compose.consolidated.yaml down
```

The Compose project uses named volumes for local PostgreSQL and RabbitMQ; retain the same credentials during normal restarts. To reset **disposable synthetic data only**, add `--volumes` to the appropriate local shutdown command, then recreate credentials if needed. Never rotate or overwrite a real database password or remove live data using this workflow. Local development credentials are visible to administrators of the local Docker engine; do not reuse hosted credentials. Container image tags select supported major/minor runtime lines and can move; pin reviewed digests before release reproducibility/security validation.

Run the CI-equivalent smoke test from the repository root with no other listener on the test port:

```sh
bash tests/integration/infrastructure-smoke.sh
```

The test validates required env handling, builds the gateway image, starts both profiles, asserts actual HTTP process liveness, verifies PostgreSQL SQL, RabbitMQ authenticated user, Redis authenticated ping and anonymous denial, and checks that dependency ports are not host-published. Disposable containers/volumes are cleaned even on failure. The gateway currently does **not** connect to the dependencies; its liveness endpoint is not dependency readiness or product functionality. PostgreSQL tenant migrations/authorization and bounded broker/cache integration are still future CG-02/CG-03/CG-06 work. The consolidated profile is only a container boot smoke; Supabase, Render and all public deployment configuration remain separately gated and are not configured by these files. See [roadmap](ROADMAP.md) and [local development](DEVELOPMENT.md).
