# Internal policy scenario controller (CG-09c)

Four registered scenario families complement the [two internal commerce scenarios](DEMO.md).
The controller calls the existing real machine credential, explicit role-grant and
policy evaluation logic using a fixed fictional customer/support-tool fixture.
It takes only a trusted workspace, run ID and enumerated scenario. No credentials,
row values, arbitrary policies, or real external actions are accepted from callers.

- Agent over-permission: a permissive synthetic export baseline, then independently
  denied scoped credential and removed role grant, with a legitimate read control.
- Sensitive field exposure: deliberately permissive baseline, then a narrowed
  candidate excluding the internal field and masking email.
- Cross-tenant attempt: foreign workspace denied at credential/grant; foreign row
  denied at policy, with a local control.
- Policy regression: legitimate synthetic historical input compared against a
  proposed explicit denial, then the unchanged baseline. This is an in-memory
  preview, not activation or persisted historical-event reconstruction.

Each check observes actual decisions; sanitized results contain opaque policy
version IDs, booleans, reasons and approved fixture field names only. The baseline
is not a deployed policy. Fresh ephemeral credential secrets are not returned or
persisted; fixture decisions and result metadata are deterministic by workspace
and run ID. No public endpoint or authenticated session integration yet.
Use the existing persistent review workflow for actual policy changes; never
apply the permissive fixture to real records. These four families plus the two
commerce families still require linked end-to-end traces, session isolation,
authorized UI/API, replay and acceptance verification before release.

Verification: `dotnet test tests/unit/ChronicleGate.PolicyScenarios.Tests/ChronicleGate.PolicyScenarios.Tests.csproj -c Release`.
