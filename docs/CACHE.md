# Bounded transient execution hints (CG-06f)

The cache component is intentionally non-authoritative: it stores only an
opaque workspace/execution reference and two nonnegative progress counters,
with a fixed maximum 60-second TTL and 1,024 hash slots per Redis database
(or process-local instance). Reads verify *both* IDs after hashing. Slot
collisions replace hints and can cause misses; neither is an error. No raw
records, terms, secrets, audio, arbitrary strings, policy decisions, role or
credential claims, or authorization results may enter this cache.

The full local profile can supply one server-owned StackExchange.Redis
multiplexer configured with `ExecutionHintCache.BoundedRedisConfiguration`
(short timeouts, fail-fast backlog). Use only a trusted configured Redis
endpoint, network boundary, and a dedicated database/ACL. The cache does
not connect, provision or create credentials. Maximum eight Redis commands
in flight per cache instance; extra commands drop or miss, never queue.
Register one cache instance per process, not one per request. The caller
passes cancellation; in-flight Redis operations obey the configured Redis
timeout even if the caller cancels. Redis key and value sizes and key count
are bounded for writes made by this component; unrelated Redis keys and
other clients remain an operator responsibility.

Without a Redis multiplexer, the consolidated profile uses the same fixed-size
process-local cache. On Redis errors, new hints may be written locally and read
back until expiry. A healthy remote read/write discards matching local hints;
a healthy remote miss never falls back to local data. No local hints are
replicated or replayed on reconnect. This cache is best effort, so ambiguous
outcomes, stale-within-TTL results and eviction are possible; PostgreSQL remains
the source of truth. Never use cached information to authorize a request, to
construct replay state, to decide quotas, or to prove actual progress. Authorize
workspace and execution IDs with current server-side evidence **before** using
the cache and validate any hint against authoritative data before using it for
a consequential operation.

The component and test workflow require no paid resources. A disposable
Redis 7.4 container verifies cross-instance reads, scope isolation, fixed slot
count, malformed values, TTL and outage fallback. Deterministic local tests
check expiry, capacity, collision safety and invalid inputs. Run
`dotnet test tests/integration/ChronicleGate.Cache.Tests/ChronicleGate.Cache.Tests.csproj -c Release`
with .NET 10 and Docker. Service/DI integration into an authorized execution
view remains a separate follow-up; no hosted cache or public endpoint is
created by this change.
