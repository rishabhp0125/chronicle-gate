# ChronicleGate agent instructions

## Development: AUTHORIZED

Rishabh Prasad conditionally authorized autonomous development on December 24, 2026, once both projects passed independent scheduled preflight. Both passes and their CI were verified; see [setup evidence](docs/SETUP_STATUS.md). This lock change takes effect only upon verified merge of the unlock PR. Recheck both preflight statuses each run; if either fails or evidence is invalidated, suspend feature work. This authorization covers approved roadmap implementation only, never unauthorized spending, deployment or access changes.

## Source of truth

Read README.md, docs/PRODUCT_SPEC.md, docs/ARCHITECTURE.md, docs/ROADMAP.md, docs/ACCEPTANCE.md, docs/WORKFLOW.md and the selected issue. Preserve all approved decisions; escalate conflicts and describe alternatives rather than changing product decisions silently.

## Constraints

- Combined hosting budget across ChronicleGate and EchoGraph is $0; no paid plan, trial requiring a card, auto-upgrade, credit consumption or Azure student enrollment without owner approval. Verify provider terms, usage caps and account entitlement before any provisioning. Stop at quota.
- Public demo uses synthetic data and isolated bounded simulation; no real transactions, unapproved external calls or real sensitive records.
- Default deny, tenant isolation, credential redaction, backend enforcement. Never log secrets/raw payment or personal confidential values; do not expose private traces/records to AI retrieval.
- Replay only registered deterministic/sandboxed workloads; simulate external side effects. Label inferred lineage/causality and unverified outcomes accurately.
- Ensure a functional non-LLM path; any LLM integration is conditional on authorized free usage, scoped context, and safety checks.
- Preserve genuine commit history; no fabricated progress, backdating or activity filler. Report actual author/AI contributions honestly; no invented benchmarks or tests.
- Use separate repo/project context, branches and per-task ownership. Only work on assigned scope, avoid overlapping writes, never overwrite another worker's changes. Read current HEAD and issue state before working.
- Prefer reproducible small changes, tests, explicit docs, and branch/PR workflows; never claim success if build/test/deployment was not verified.

## Implementation workflow

Use one scoped issue per feature/subtask, naming branches `feature/<issue>-<slug>`; keep PRs small. Lead agent integrates only after verifying appropriate tests, security review, and budget constraints. Review status is written in each PR; never bypass branch protection or force push. Pause for conflicts, unavailable credentials, unclear scope, external dependencies or budget risk. Record measured performance only after reproducible runs. No autonomous changes to production spend settings or access scopes.

## Recurring work instructions

A recurring run should first verify identity/repo, current branch and lock status. If verification becomes blocked, do setup-only verification and return exact status. Otherwise select next issue according to docs/ROADMAP.md; claim scope, delegate within available agent limits, implement on isolated branches, test, commit meaningful verified changes, open/update PR, and give a concise progress report with SHA/PR links, tests run, missing checks and blockers. Do not generate commits merely to make a calendar green. Stop when blocked; never store secrets or tokens in source, logs or chat.

## Owner-approved 2.0 transition (Dec 28)

Preserve existing setup gates and all original CG-01–20 obligations. Issue #87 / CG2-00 authorizes additive 2.0 scope, **only after the documentation transition PR is merged with actual required checks green**. Follow current ROADMAP active 2.0 dates; do not reset completed work. One lead chooses shared contracts/migrations, allocates non-overlapping agent tasks, reviews results, checks current HEAD, merges only checked matching PR heads. Use meaningful issue-linked diffs, test evidence and durable checkpoints. No intentional duplicate or overlapping work. Six-engine flagship and original acceptance required; no paid hosting or AI, no purchased credits; preserve $0 combined budget. Existing EchoGraph scope unchanged.

## Owner-approved dual-agent coordination (Jan 1, 2027)

Claude Code is a separate implementation team, with the existing Codex lead as integrator and owner of shared contracts, migrations, authorization, deployment readiness and release. Current Claude reservation: [#147](https://github.com/rishabhp0125/chronicle-gate/issues/147). This is not a roadmap or cadence change. Read CLAUDE.md for the shared collaboration protocol. Both teams must check open issue/PR ownership and exact path claims at start and before writes; do not duplicate or overwrite reserved work or other branches. Use issue-linked isolated branches, explicit handoffs, truthful test evidence and required CI at matching head. Codex reviews and integrates only safe verified changes under existing protection; Claude leaves PRs for review, no self-merge. Do not take over a stalled Claude reservation without owner approval. The first 48 hours are a trial starting at first documented implementation session; report actual throughput and only observed limits. No extra paid usage, no credits, $0 combined hosting, no new live/cloud permissions. All existing setup, security, release and acceptance safeguards remain.
