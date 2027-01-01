# Registered synthetic order fault simulation (CG-13a)

The replay engine can simulate a closed, bounded plan over one already observed synthetic order history. A trusted caller supplies an authorized workspace and reads committed history through a read-only transaction. No payment service, live stock mutation, extra outbox receipt or external dependency is invoked.

Each plan contains one or more registered injections, no more than the observed attempt count (maximum three), with at most one per attempt. Stock is an explicit bounded assumption, not a measurement of production stock. Supported kinds in simulator version 1:

- `PaymentOutage`: replace the fake payment input at that attempt with outage.
- `PaymentRecovery`: replace the fake payment input with available.
- `DuplicateEvent`: model redelivery of the same registered receipt identity as an idempotent no-op; it never creates another attempt or consumes inventory twice.

Delay, timeout, dropped/misordered events, invalid schema, downstream failure and policy conflict have no registered simulation semantics yet and are rejected. Arbitrary targets, unobserved attempts and conflicting injections are rejected. Payment overrides affect only the explicitly selected attempt. If the simulated state terminates early, later observed rows remain as comparison evidence with execution and any planned injections explicitly skipped. If the observed window ends while the simulated state is pending, the simulation stops there without inventing retries.

Every comparison includes the observed receipt ID/time and payment mode, observed versus simulated state and attributable consumption, assumed stock before/after, the selected injection and whether it was applied. Simulated consumption is cumulative for this one order; stock is only hypothetical. The result is not an observed event, a durable replay branch or a live workflow action.

The workspace scope is mandatory, but the registered entry point is not itself an authorization service. The gateway must enforce authorization and request limits before invoking it. The private gateway and operator console now expose one supported injection per request with the same scoped read and bounded comparison; see [private operator order comparison](REPLAY.md#private-operator-order-comparison-cg-111213-slice). The remaining fault classes, multi-injection UI, public scenario acceptance and full CG-13 integration remain pending.
