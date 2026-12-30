# Lineage metadata foundation (CG-08a)

The lineage module provides internal, typed, append-only PostgreSQL metadata with seven node kinds:
source, dataset, logical record, field, transformation, destination and derived output. Directed
edges describe containment, read, transformation, write or derivation. IDs are opaque workspace-local
references, not names, field values, raw payloads, SQL or arbitrary text. No public endpoint exists.

The trusted server caller supplies the authorized workspace and transaction. Register both endpoints
before writing an edge. Exact ID retries are idempotent; divergent metadata is rejected. Observed
edges require the same workspace's existing audit event from direct instrumentation; the foreign key
establishes existence, not the truth of the asserted relationship. An inferred edge has no direct
audit evidence and remains explicitly inferred. Missing relationships are unknown, not automatically
inferred; chronology alone does not establish lineage. Instrumentation and downstream authorization
must enforce those semantics before exposing graph data. The component is not a proof of causality.

ReadNeighborhoodAsync returns a one-hop incoming/outgoing graph of typed endpoints and edges,
ordered deterministically by opaque edge ID, at most 128 edges with explicit truncation and null
for absent/foreign roots. No recursive or unbounded reads. Do not present truncated graphs as
complete. Database constraints protect cross-workspace node and event references; these complement
server authorization, not RLS or public access controls. The append-only triggers are not protection
against a privileged database administrator.

Apply tenant and audit migrations before LineageMigrationContext (independent migration history).
Reverse in opposite order in disposable environments only. The CI integration tests use synthetic
metadata on a disposable PostgreSQL container, not the hosted database. No resources are provisioned.
Remaining CG-08 work includes integration with instrumented execution, authorized API/UI, and
verified end-to-end field provenance. This module alone does not complete CG-08 acceptance.

## Observed synthetic projection (CG-08b)

Opt in using `ChronicleGate:Demo:EnableCustomerLineage=true` after applying tenant, policy,
audit and lineage migrations. Default off; an invalid flag disables the synthetic customer route.
An allowed fixed synthetic projection registers an opaque root and a per-emitted-field transformation
linked to the source metadata and same observed access audit event. Neither values nor client-supplied
identifiers are stored. No edge is recorded for denied projections. The audit and lineage writes share
one transaction: a failure returns 503 without a projection or root header. Successful instrumented
reads return `cg-lineage-root-id`; this is a reference, not authorization or a public graph API.
This describes policy output generation, not proof of network delivery or external causation.

## Scoped metadata inspection (CG-08c)

Enable `ChronicleGate:Demo:EnableLineageRead=true` in addition to the synthetic customer and
lineage capture flags, and apply all required migrations. Only a human bearer in the configured
fictional workspace with the explicit persisted `demo:lineage:read` role permission may access
`GET /api/workspaces/{workspaceId}/demo/lineage/{nodeId}?limit=128`. No implicit permission is
granted by having a node ID, customer access, policy management, or a machine credential.
The gateway rechecks and locks live identity/grants/session for each read. The output contains
opaque node/edge IDs, typed relationships and confidence, evidence event ID and truncation flag.
Unknown nodes return 404 after authorization; foreign workspace requests return 403.
No raw values or arbitrary query/filter are exposed. This endpoint is not a public anonymous
service or general-purpose production graph inspector.

## Directional graph exploration (CG-08/22)

The same authorized operator route and console now support upstream or downstream
exploration: `?direction=upstream&depth=2` (or `downstream`). Both parameters
are required together, depth is 1–4 and optional limit is 1–128 (default 128).
The original no-direction request and response remain unchanged. The directional
response adds `direction` and `depth` to the existing root, edges and truncation.
Breadth-first traversal follows only the selected direction, visits each node at
most once, and uses workspace-indexed edge-ID ordering. Cycles and alternate edges
are shown once; confidence and audit evidence are preserved, not promoted to
observed causality. At most 129 indexed edge scans and 129 edge rows (128 plus
one overflow probe) are used; the gateway has a five-second graph-read deadline.
Truncation describes an edge cap within the requested horizon; the depth itself
is an explicit scope, not proof that no further consequences exist. Concurrent
append-only writes can change later reads; this is not a complete causal or
cost/blast-radius model. The human grant, session and identity rechecks are unchanged.
