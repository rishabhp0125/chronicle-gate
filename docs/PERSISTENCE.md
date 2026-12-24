# Tenant schema foundation

CG-02a adds an explicit EF Core migration for a private PostgreSQL schema. Workspace-scoped identity and role composite keys prevent assigning an identity to another workspace's role. Identity kinds are constrained to human, service, application and agent. No gateway database access or production migration is wired. Table constraints are not read authorization: tenant-scoped queries, EF entity mappings, least privilege and access enforcement must follow before exposing data. The migration uses SQL deliberately; future migrations must preserve existing SQL constraints and avoid automatic destructive scaffolding.

Run the disposable PostgreSQL test via Docker and .NET 10:

```bash
dotnet test tests/integration/ChronicleGate.Persistence.Tests/ChronicleGate.Persistence.Tests.csproj -c Release
```

CI exercises actual up/down/up migration and foreign-key/check/unique constraints. Never run the down migration against live data. Supabase remains unmodified; no production secrets or credentials are necessary.
