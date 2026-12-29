# Registered order fault assertions (CG-14a)

The internal replay module exposes a bounded, reusable declarative suite for one already
observed synthetic order. It checks expected simulated outcomes, never drives a real payment,
modifies inventory or publishes new events. The caller supplies an authorized workspace and
independent expected results; the registered reader loads one consistent read-only snapshot
for every case. Missing or other-workspace orders return no suite result. This module does not
authenticate callers and must be behind scoped authorization and request quotas before exposure.

Each suite contains one to eight distinct nonempty opaque case IDs. Each case declares
initial assumed stock, one supported fault injection per selected observed attempt, and
exactly one ordered expectation for every attempt (maximum three). Supported faults remain
payment outage, payment recovery and duplicate event; see [fault simulation](FAULT_SIMULATION.md).
Assertions compare simulated order state, cumulative attributable consumption, assumed inventory
after the step, whether the planned fault was applied, whether duplicate delivery was ignored,
and whether execution stopped at an earlier terminal state. Expectations are never produced from
the actual simulator. A valid mismatch fails its assertion, case and suite while remaining cases
still run; invalid definitions (including unsupported faults or omitted steps) are rejected,
not silently skipped. A result carries expected/actual values and mismatched fields, observed
event ID and recorded time, current observed state, assumed simulated stock, and suite, simulator
and reducer versions. Observed evidence is not a simulated event or a live effect.

For a three-attempt synthetic order (quantity two, initial stock assumption five; observed
outage, outage, available), example cases are:
- force an outage on attempt three: pending, pending, exhausted; zero consumed and five stock throughout;
- force recovery on attempt one: paid with two consumed and three stock, followed by two explicitly skipped rows;
- duplicate a successful recorded receipt: paid with two consumed, three stock, duplicate ignored, never double-decremented.

The same definitions can be rerun against the same verified evidence. They are not persisted
test suites, executable fixtures or policy-deployment gates yet. No API/UI, arbitrary targets,
unsupported fault classes, generated policy impact, or six-scenario release acceptance is
claimed by this increment. Verification: `dotnet test tests/integration/ChronicleGate.Replay.Tests/ChronicleGate.Replay.Tests.csproj -c Release`
on the existing standard public replay workflow (pure assertions plus disposable PostgreSQL).
