# Identity foundation (CG-03a)

The independent .NET identity library implements a narrow machine-credential primitive for active service, application and agent identities, and an exact-match tenant/identity-scoped role permission check. Credentials use 256 random bits from the platform CSPRNG; only the SHA-256 digest is stored in the immutable credential metadata. SHA-256 here is exclusively for uniformly random machine tokens, never passwords. Tokens expire after at most 30 days, cannot be used before issuance, and can be revoked. Machine scopes are explicit, ordinal and bounded, with no wildcard. The raw bearer secret and its digest are excluded from default JSON serialization; the issuing adapter must intentionally deliver the raw token once to an authorized caller over a secure channel. Never log or expose bearer secrets, their hashes or raw authorization headers.

A credential scope check alone is not an authorization decision. Callers must require the current trusted identity (not request claims), the matching tenant, the current non-revoked record, explicit role permission AND contextual policy evaluation before granting access. The role gate uses a trusted projection of assigned roles, not user-supplied grants. This library is deliberately not wired to any endpoint.

Remaining work: durable credential storage and revocation, tenant-scoped identity/role-permission lookup, human JWT signing/validation with secure key handling, gateway enforcement, ABAC/policy integration, issuance authorization, rate limiting and API/security integration tests. No current API grants access based on these primitives; no production data or credentials are touched.

Run tests with .NET 10:

```bash
dotnet test tests/unit/ChronicleGate.Identity.Tests/ChronicleGate.Identity.Tests.csproj -c Release
```
