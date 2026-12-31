# Local development

CG-01a introduces the ASP.NET Core gateway and shared deployment-profile contract. It requires .NET 10 SDK, Bash, curl and Python 3 for the smoke test. No provider account or paid infrastructure is needed.

```bash
dotnet build apps/api-gateway/ChronicleGate.Gateway.csproj -c Release
dotnet test tests/unit/ChronicleGate.Contracts.Tests/ChronicleGate.Contracts.Tests.csproj -c Release
bash tests/integration/gateway-smoke.sh
ChronicleGate__Profile=local dotnet run --project apps/api-gateway --urls http://127.0.0.1:5083
```

GET /health/live reports process liveness, service name and selected topology (local or consolidated). An unknown configured profile prevents startup. An unset profile selects local. No dependency readiness, persistent state, authenticated data endpoints, cloud deployment, or working distributed topology is claimed. PostgreSQL, RabbitMQ, Redis and Compose wiring remain separate upcoming CG-01/CG-02/CG-06 work.

## Local Compose dependency migration note

For the updated local profile, build with `docker compose -f infrastructure/docker/compose.local.yaml up --build` after setting the existing required credential variables. The broker now uses a separate `rabbitmq-data-v43` volume: old 4.1 broker volumes remain on disk but are not attached to 4.3.9. This is fresh synthetic broker state, **not** an automatic data migration. If retaining existing messages or configuration matters, stop and plan an approved staged 4.2 migration or export/import per [RabbitMQ upgrade guidance](https://www.rabbitmq.com/docs/upgrade). Do not delete old volumes or attach them directly to the new broker; do not downgrade a 4.3 volume. PostgreSQL retains its existing major version and data mount; back up any retained local data before upgrading. Redis remains non-persistent. See [performance evidence](PERFORMANCE_EVIDENCE.md) for the scan gate and candidate details.
