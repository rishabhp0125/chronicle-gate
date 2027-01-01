# Business invariant engine (CG-23)

A deterministic C# library that checks typed business rules against supplied
evidence, explains each violation with a small reproducible counterexample, and
returns a fail-closed hard-constraint result for a future policy optimizer
(CG-24). It has no API, UI, persistence, migration or policy activation yet; those
integrations remain with the development lead.

| Module | Purpose |
|---|---|
| `services/invariant-engine` | Rules, verifier, counterexamples, bounded explorer, hard gate. No project or package references. |
| `services/invariant-evidence` | Read-only conversion of existing replay history, sandbox replay and policy decisions into evidence. |
| `demo/invariant-scenarios` | Fictional refund workflow for S11 and S12, using the real `PolicyEvaluator` for role permissions. |

## Outcomes

- **Pass:** every relevant event was present, understood and compliant.
- **Fail:** a violation that no missing detail could excuse.
- **Inconclusive:** missing, withheld, mistyped or foreign evidence, unverified order, or a reached limit.
- **Unsupported:** a well-formed rule kind this version does not implement. It is kept and reported, never skipped.

A result covers only the supplied evidence. Evidence states its own completeness
and ordering. Partial evidence never passes, and timestamps never establish order.
The engine trusts the producer's `Complete` and `RecordedSequence` statements; it
cannot verify them. Digests identify content and are not signatures.

## Rules

Rules are C# types or a strict versioned JSON document (`RuleDocument`). Unknown or
duplicate properties, invalid names, contradictions and oversized input reject the
whole document. See `SyntheticInvariantScenarios.RulesJson` for a complete example.

| Kind | Checks |
|---|---|
| `field-bound` | Exact integer or same-currency comparison with a constant or field |
| `aggregate-bound` | Running or final sum/count per group against a constant or another event type's sum |
| `membership` | Symbol in an allow set or outside a deny set, such as disclosed field names |
| `state-transition` | Declared transitions per subject, from a known initial state |
| `uniqueness` | No repeated key in a subject or the workspace |
| `subject-consistency` | Same field value across event types for one subject |
| `tenant-boundary` | No foreign events; declared owner references equal the workspace |
| `actor-constraint` | Known actor, permitted role, true authorization flag |
| `precedence` | Prior qualifying event, with optional condition, distinct actors, coverage, single use, revocation and expiry |

Money is integer minor units plus a currency. There is no conversion, floating point,
free text, embedded expression or executable rule.

## Counterexamples

The first violation of each rule carries a synthetic trace on which the same rule
fails with the same code. Identifiers become ordinals, undeclared symbols become
tokens, unused fields are dropped, and times are kept only as offsets when the rule
needs them. **Compared quantities are kept**, because the violation depends on them;
evidence producers must not place sensitive numbers in compared fields.

A foreign-workspace event is reduced to the fact that it was present: its type, fields,
actor and time are never copied.

Reduction removes events that contributed to the violation one at a time. Events
that could have excused it, such as captures or approvals, are never removed.
`IsMinimal` is false when the work limit ended the reduction early. The trace is a
witness, not a full history.

## Bounded exploration

`BoundedExplorer` tries every action sequence of a registered pure model up to a
depth and path bound, checking hard rules at each step, and returns a shortest
violating sequence. It is explicit enumeration, **not a proof or symbolic solver**:
`NoViolationWithinBounds` says nothing about longer sequences, other actions or
behavior missing from the model. `CompletedDepth` and `AllPathsTerminated` state the
actual coverage. Reaching the path, event, total work or retained-event bound returns
Inconclusive with the reason in `Limit`. Cancellation throws and returns no result; it
is checked before each action and during rule evaluation, but cannot interrupt a
model's own code.

## Hard gate

`HardConstraintGate` is admissible only if every hard rule passes in every required
scenario, each was exercised at least once, and any exploration found nothing.
The scenario and candidate are stated by the producer inside the evidence, so a caller
cannot relabel a report. Unidentified scenarios, observed rather than simulated
evidence, and the same events under two scenarios block it, as do missing scenarios, evidence for another workspace, candidate or rule set, and every
inconclusive or unsupported hard result. Advisory rules never block.
Exploration is optional, so a consumer that requires it must check `ExploredDepth`.
Admissible is not approval: manual review and activation are unchanged.

`CandidateId` must identify everything that affects behavior. A policy version
alone does not cover workflow controls outside the policy language, so use
`CandidateIdentity.Derive` with the policy version and every such setting. This binding
relies on a trusted producer: the engine cannot detect a false or omitted statement.
The gate contract is provisional and not approved for optimizer use.

## Limits

Defaults: 256 events (maximum 1,024), 64 rules, 200,000 evaluation steps per rule,
1,000,000 counterexample steps, 16 recorded details per rule, exploration depth 5
(maximum 12), 20,000 paths, 50,000,000 total exploration steps and 250,000 retained
event references. Work is counted in steps, not time, so repeated runs
stop at the same point. Cancellation throws and returns no partial report.

## Policy decision evidence

A policy decision does not record which fields it masked, and a raw value can equal the
mask text. The adapter therefore reports `masked` as false or unknown, never true.
Proving that masking was applied needs explicit metadata from the policy engine.

## Verification

`dotnet test tests/unit/ChronicleGate.Invariants.Tests/ChronicleGate.Invariants.Tests.csproj -c Release`

Tests cover S11 and S12 failing and corrected candidates, a self-approval policy
defect that only exploration finds, malformed rules, evidence gaps, tenant mismatch,
limits, cancellation and repeatability. Property tests use seeded in-repository
generators and independently written oracles.

Not implemented: FsCheck, Z3 or other symbolic solving, liveness ("eventually")
rules, cross-subject precedence, currency conversion, persisted rules or results,
visual authoring, API/console integration, and use by an optimizer. No performance
measurement or formal verification claim is made.
