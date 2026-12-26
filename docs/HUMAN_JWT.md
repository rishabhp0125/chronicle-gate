# Human access-token foundation (CG-03c)

The identity library validates a narrow first-party compact signed JWT profile using the pinned Microsoft IdentityModel JWT package, not a handwritten signature verifier. The server configures a trusted issuer, exactly one string-valued audience, and a dedicated random key of at least 256 bits from its secret store; the client cannot configure them. Supported tokens have HS256 signatures, `typ=at+jwt`, UUID-format nonempty `sub` and `workspace_id`, and integer NumericDate `iat`, `nbf` and `exp`. Tokens are bounded to 8 KiB, expire in at most 15 minutes, and have zero clock skew. Ambiguous JSON fields, malformed required claims and invalid signatures fail closed; optional role/scope claims do not authorize requests. This intentionally excludes ID tokens and general external OIDC discovery.

Validation yields only a lookup key. The caller must use the trusted server clock, resolve the current identity from tenant-scoped persistence, check the active Human identity and explicit server-side grants, and enforce contextual policy before allowing access. Token role/scope assertions cannot supply trusted grants. Never log bearer headers, keys or raw token contents. No key or token is included in configuration or source.

This is not an issuance endpoint, a login flow, a session-level revocation service, or a gateway integration. Gateway authorization, secure signing/rotation, user authentication, rate limits and end-to-end denial tests remain pending. Test keys are generated at runtime and never reused for production.

Run the existing identity test suite with:

```bash
dotnet test tests/unit/ChronicleGate.Identity.Tests/ChronicleGate.Identity.Tests.csproj -c Release
```
