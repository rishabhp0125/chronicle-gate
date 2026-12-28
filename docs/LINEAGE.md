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
