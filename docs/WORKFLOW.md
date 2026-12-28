# Engineering, subagent and scheduled-run workflow

## Repository ownership and handoff

Rishabh Prasad is project owner and product direction decision maker. Lead agent tracks the roadmap, issue scope, shared contracts, budget, and architectural integration. Child agents are specialized contributors, not permanent concurrent processes. Avoid misleading human authorship: commit accurately with configured identity and disclose AI assistance in README and reports. Keep each run's work attributable and reviewable.

## Before feature work

Read AGENTS.md and verify that the setup unlock PR is merged, both independent scheduled preflights remain passed, and the owner's December 24 conditional authorization applies. If any gate is missing or invalidated, do setup-only verification; no hidden implementation on branches. Record evidence in the setup issue.

## Work session (after unlock)

1. Inspect latest remote main/HEAD, open PRs/assigned issues and roadmap/acceptance.
2. Select one bounded backlog item; assign and document files/modules to avoid conflicts. Make a feature branch from observed base; isolated worktrees/extensions as supported.
3. Lead delegates to backend/infra, frontend, systems/replay/policy, or quality agent depending on scope and available concurrency. Independent workers must not edit same files simultaneously.
4. Implement the bounded scope, update tests and docs. Run targeted unit/integration checks and broader tests if supported. Agent returns paths, tests, actual results, blockers.
5. Lead reviews diffs, checks permissions, verifies tests, integration and cost; do not claim passing checks absent evidence. Commit genuine coherent changes; open/update PR; merge only after required checks and available permissions pass.
6. Report issue, branch, commit SHA/PR URL, changed behavior, checks performed, unresolved problems and next task. Stop instead of generating useless/fake contributions.
7. For conflicts/unavailable runner/network/auth/credits, pause and note what user must do. Never attempt to evade provider quotas or security restrictions.

## Scheduled development requirements

One dedicated ChronicleGate context and one distinct EchoGraph context; no cross-project edits. Schedule approximately daily for roughly one month only after verifying actual runner repository access; allow manual runs/pausing. Each run independently reads repository instructions and latest issues, respects verified unlock, rechecks both preflights and the combined $0 constraint, and performs the session procedure after explicit unlock. Scheduled runs are discrete; no promise of continuous coding, exact commit cadence or successful unattended execution. If local executor must remain online, tell owner and test while available; prefer authenticated managed execution with actual verified tool access. Never reuse user credentials from secrets/logs.

## Quality and budget

CI quality gate: compile/lint, appropriate tests, dependency/container scan, review, merge, deployment health/smoke only after authorization. Standard free-runner workflows for public repository subject to actual available entitlement. Keep secrets in approved provider secret stores, use least privileges, disable unnecessary exposure. Do not start hosting or register billing during setup. Any $0 violation, plan uncertainty, privacy/authorization issue or unresolved test failure blocks release.

## 2.0 development handoff

At each session read current main, open PRs/issues, previous checkpoint, ROADMAP active 2.0 section and acceptance. Finish or safely checkpoint existing work before opening more. Assign non-overlapping subagents product slices, test or review; lead owns shared contracts, migrations, integration/security review and final CI. Use actual run results and PR links; report incomplete, unsupported or blocked work honestly. No artificial activity or unverified completion claims. If usage interrupts, resume from last durable issue/branch/commit, not presumed in-memory state. Keep combined hosting $0 and no paid credits. Eight ChronicleGate slots daily, four EchoGraph; no overlapping writes. Feb 5 full target, Feb 19 contingency; stop early only after observed release acceptance.
