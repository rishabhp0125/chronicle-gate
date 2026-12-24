# ChronicleGate agent instructions

## Lock: SETUP_ONLY

Owner Rishabh Prasad approved the 38 product decisions, but explicitly forbade implementation until development setup is complete and verified. Do not implement features, create executable source scaffolds, provision hosting, schedule recurring work that can implement features, or alter the lock absent clear owner authorization after setup verification. Setup-only work includes repository documents, issue backlog, access verification, isolated non-feature test runs and reporting. A scheduled run is not in itself authorization to start implementation.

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

## When implementation is eventually authorized

Use one scoped issue per feature/subtask, naming branches `feature/<issue>-<slug>`; keep PRs small. Lead agent integrates only after verifying appropriate tests, security review, and budget constraints. Review status is written in each PR; never bypass branch protection or force push. Pause for conflicts, unavailable credentials, unclear scope, external dependencies or budget risk. Record measured performance only after reproducible runs. No autonomous changes to production spend settings or access scopes.

## Recurring work instructions

A recurring run should first verify identity/repo, current branch and lock status. While locked, do setup-only verification and return exact status. Once explicitly authorized, select next issue according to docs/ROADMAP.md; claim scope, delegate within available agent limits, implement on isolated branches, test, commit meaningful verified changes, open/update PR, and give a concise progress report with SHA/PR links, tests run, missing checks and blockers. Do not generate commits merely to make a calendar green. Stop when blocked; never store secrets or tokens in source, logs or chat.
