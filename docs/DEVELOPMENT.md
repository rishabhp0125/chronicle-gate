# Local development

CG-01a introduces the ASP.NET Core gateway and shared deployment-profile contract. It requires .NET 10 SDK, Bash, curl and Python 3 for the smoke test. No provider account or paid infrastructure is needed.

```bash
dotnet build apps/api-gateway/ChronicleGate.Gateway.csproj -c Release
dotnet test tests/unit/ChronicleGate.Contracts.Tests/ChronicleGate.Contracts.Tests.csproj -c Release
bash tests/integration/gateway-smoke.sh
ChronicleGate__Profile=local dotnet run --project apps/api-gateway --urls http://127.0.0.1:5083
```

GET /health/live reports process liveness, service name and selected topology (local or consolidated). An unknown configured profile prevents startup. An unset profile selects local. No dependency readiness, persistent state, authenticated data endpoints, cloud deployment, or working distributed topology is claimed. PostgreSQL, RabbitMQ, Redis and Compose wiring remain separate upcoming CG-01/CG-02/CG-06 work.
