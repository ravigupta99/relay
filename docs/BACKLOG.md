# Relay backlog

Status: 2026-11-30. Design: [DESIGN.md](DESIGN.md). Priorities: **P0** (first release), **P1** (first release if time allows), **P2** (Phase 2, own the stack), **P3** (Phase 3, team platform).

Ordered by return on investment within each phase; numbers are stable ids, not ranks. "Source" names the engine whose idea the item borrows.

## Done (Phase 1 core)

| Capability | Notes |
|---|---|
| Two-command CLI | `relay init` (setup and health check), `relay run` (start or resume) |
| One config file | Built-in `config/defaults.yaml` + the developer's `relay.yaml`; task profiles inline |
| Any task | Profiles name repositories, or the plan agent proposes targets and checks in `plan.md` |
| Stage runner | `run.json` after every step, resume, evidence checks, `Paused` for `--until`, one entry per invocation; stage order fixed in code, each stage enabled or disabled in config |
| Clarify stage | On by default (disable it, or `--approve clarify`, for fully unattended runs). Read-only agent grills you in rounds (mattpocock grilling skill); lists the decisions it mapped as settled or open; asks nothing when the item is clear; `--approve clarify` accepts recommendations unattended |
| Mid-run question triage | Agents decide reversible, low-risk choices and record them (`relay_record_assumption`); irreversible, security or contract decisions go through `relay_ask_questions` and rerun the stage with the answer. A question from one target does not stop the others |
| Typed agent tools | Questions, assumptions, review verdicts and proposed targets arrive as schema-validated tool calls, not parsed text |
| Run context | Every agent gets the profile's targets, stage flow and policies from config, so nothing config settles is asked or re-decided |
| Target dependencies | A target is implemented after the targets it depends on, and reads their checkouts |
| Test guard | A change that disables, skips or deletes tests fails verification (`policies.test_guard`) |
| Live transcripts | Agent transcripts (messages, tool calls, tool result tails) are appended as the session runs |
| Fix never undoes the work | A fix that leaves no net change is discarded; failures the change did not cause go to a human |
| ADO and GitHub connectors | Work items; PR create (linked to the ADO work item), comment, state, approvals, open threads; CI and policy checks; failed build steps with errors and log tail; latest YAML pipeline or classic release run. Read paths verified live against a real Azure DevOps project |
| ADO CI loop | CI stage waits for build checks, reports governance checks waiting on people, fetches failure details, fixes, re-checks, reviews, asks approval, pushes |
| Worktree per run and target | Shared clone per repository; parallel runs never collide; clean, pushed worktrees removed at wrapup |
| Approval | Bound to stage and commits (`publish`), including CI fixes; inline prompt or `--approve` |
| Code-enforced policies | Copilot SDK permission handler: no agent push or merge, no outbound messages, denied commands, push allowlist |
| Writes never repeat | Push and PR keyed by target and commit; fast-forward only; only a commit that passed checks and review is pushed |
| Crew | One Copilot SDK session per target in its worktree (repo `AGENTS.md` and skills apply); parallel up to a limit |
| Rubber-duck review | Separate read-only reviewer after verify (edits and non-read-only commands rejected; any change discarded); bounded fix loop |
| Commands before agents | Work items, git, PRs, checks and CI failure logs are fetched by commands; agents get the results |
| Isolated Copilot profile | Inherited `COPILOT_*` variables cleared; config discovery off; `relay init` installs and updates the Superpowers plugin and the grilling skill there, nothing third-party ships with Relay |
| Relay home | All state in `.local/` in the Relay clone (git-ignored): relay.yaml, workspace, runs, copilot-home; a deliberate choice, documented in DESIGN principle 6; the workspace is fenced from Relay's own build settings |
| Small footprint | Run folder holds `report.md`, `run.json`, `plan.md`, `logs/`; scratch files are local and deleted per invocation |
| Tests | End-to-end pipeline tests (real git, local remote, scripted agent and human): questions, approval, resume, worktrees; a review fix that breaks checks is never published. Policy test. Opt-in live connector tests |

## P0: needed for the first release

| # | Item | Why | Source |
|---|---|---|---|
| 35 | **Task file instead of profiles; the developer gives only the requirement.** `relay run <task>` takes an ADO work item, a GitHub issue, or a task file (markdown with optional front matter: requirements, references, repository hints). Remove profiles and their matching (`profiles`, `match`, `--profile`); `relay.yaml` keeps only machine settings. Targets become the planner's output, never config: the planner decides repositories, base branches, checks and order (see #36), and records them in `plan.md` and `run.json`. | Today a developer must hand-write repositories, branches, PR numbers and checks per task type, which is the work Relay exists to do; the pilot needed exactly that hand-written config | — |
| 39 | **Simplify the data model.** Remove what only hand-written pilot config needed: `TargetDefinition.Branch`, `PullRequest`, `Pipelines` and `Stretch`, the `name@condition` holds and the `Held` status. An existing branch or PR to continue is discovered from the work item's links; later work becomes a follow-up in the plan. Audit `RelayConfig`, `RunState` and `TargetState` for anything else no stage reads, and keep `run.json` readable for runs started before the change (or fail them with a clear message). Independent of #35 and can land first. | Every field is surface the planner, the prompts and the report must handle; fields nothing needs make the run context noisier and the code harder to read | — |
| 36 | **Repository discovery and cross-repo planning.** Execution is already cross-repo (a worktree, agent, checks and PR per repository; dependency order; dependents read their dependencies' checkouts). Add discovery: the planner finds the repositories a task touches from work item links, linked branches and PRs, organization code search (ADO and GitHub connectors), and each repository's own docs and agent guidance; it proposes targets with checks taken from the repository's build and test instructions, and a check sanity run (#8) rejects checks that fail on the unchanged code. | Most tasks span several repositories; discovering them is part of the SDLC Relay should own | — |
| 1 | Run a real work item end to end up to verify on a pilot profile; then publish with approval | Proves the engine on real work | — |
| 2 | **ADO write paths live:** create a draft PR linked to a work item and post a comment on a scratch ADO repo; confirm branch policies (work item linking, comment resolution) are satisfied | Read paths are verified live; writes are not yet | — |
| 3 | **ADO work item updates:** set state and post a Relay comment on the work item at intake, publish and wrapup (idempotent) | Teams that track work on boards see progress without updating it | — |
| 4 | Eval harness: Relay vs plain Copilot CLI on 2 frozen tasks (pass/fail, human time, agent time, tokens) | Evidence that the engine adds value | Uber uReview benchmarks |
| 5 | **Approval prompt shows what is being approved:** plan summary, diff stat per target, check and review results; the plan is also posted (non-blocking) when ready | A human cannot approve blind; plan visibility without a blocking plan gate | gh-aw safe outputs; Google Jules, HumanLayer |
| 6 | Target status reflects the last completed step (Verified, Reviewed, Published) instead of "Running" | Report readability | — |

## P1: first release if time allows

| # | Item | Why | Source |
|---|---|---|---|
| 37 | **Drive the PR to completion.** After publish, the CI stage keeps checks green; extend it to everything a merge needs: human review threads go to the fix agent and get replies (#13), required reviewers and policies are tracked and reported, the branch stays current with its base (rebase or merge, conflicts resolved, re-verified and re-reviewed), and when approvals and policies pass Relay completes the PR if policy allows (ADO auto-complete, GitHub auto-merge) or reports it ready. Post-merge: worktree and branch cleanup, work item state. | A PR that waits on people or drifts behind its base is where unattended work stalls; finishing it is part of the SDLC | Uber AutoClean |
| 20 | **`deploy_dev` stage:** deploy the feature branch to a dev environment through the repository's own pipeline (buddy build or release), watch it through the connector, then run post-deploy checks (health, telemetry queries); offered only when the repository has them. | Verification against a running environment, not only unit and playback tests | Stripe Minions; Factory.ai readiness |
| 7 | **Review verdict as a PR status/check** ("Relay Review") on ADO and GitHub, so branch policies can require it | Makes Relay's review enforceable by the code host, not only by Relay | CodeRabbit |
| 8 | **Check sanity gate:** before implementation, run checks against the unchanged code and reject broken ones; on a later failure, re-run the check on the base commit to tell "caused by the change" from "environment or broken check" before any fix agent runs | A planner can write a broken check that no fix cycle can repair; in a pilot run a fix agent reverted the whole change to chase a network failure | MAST verification failures |
| 9 | **Frozen-check guard:** deny agent edits to check scripts and to Relay itself while it is the target (the test guard already blocks disabling or deleting tests) | A fix agent edited the harness to pass a check | SpecBench / EvilGenie reward-hacking findings |
| 10 | **Separate leftover changes from agent changes:** before implement, commit anything already uncommitted in its own, distinctly labelled commit | Clear audit of who changed what | Aider |
| 11 | **Worktree setup commands:** per-target `setup` commands (restore, generate) run once when a worktree is created | Fresh worktrees start cold | Archon `worktree.postCreate` |
| 12 | **Decompose stage:** create or update ADO child tasks per target; parent and child exchange only instructions and a structured summary | Progress visible on the board without context blow-up | Roo Code boomerang |
| 13 | **PR review comments to the fix agent:** open human review threads (already fetched by the connector) become fix input, and Relay replies on the thread | Closes the review loop without a human relaying comments | Principle 2 |
| 14 | Budget limits: stop a run at `max_ai_credits` or `max_active_minutes` | Unattended runs must not run away | Squad bounded loops; Dynamic Workflows limits |
| 15 | Fork-based publish when the user has no push rights | Many upstream repositories accept pull requests only from forks | — |

## P2: Phase 2, own the stack (2–4 weeks)

| # | Item | Why | Source |
|---|---|---|---|
| 16 | **Relay skills pack:** own TDD, systematic debugging, verification-before-completion, plus a team's own skills (PR etiquette, deployment safety, domain tests), installed as a plugin | Replace Superpowers with team-owned, focused skills | Superpowers; SkillsBench (focused packs win) |
| 17 | Review stage uses the repository's own critic and security agents when present | Domain-aware review | Squad reviewer lockout; Every compound engineering |
| 18 | **Several candidate fixes, kept by test result:** a fix cycle generates 2–3 patches in parallel and keeps the one whose checks pass (within the credit budget) | Raises fix-loop success, Relay's weakest link | Agentless |
| 19 | **Scoped plan:** the plan lists files and functions per target; implement starts from that list; contradictions with the code become questions | Tighter, verifiable plans | Agentless, ChatDev |
| 21 | Environment discovery stage: dev subscription, owners, required gates | No human supplies environment details | — |
| 22 | Watcher: scheduled trigger for version drift and stuck PRs | Continuous operation | Squad Ralph; Uber AutoClean |
| 23 | Durable runner on Copilot SDK Dynamic Workflows (journal, resume, per-agent credits), keeping today's runner as fallback | Stronger durability and accounting | Copilot SDK |
| 24 | Clear errors in `relay init` for invalid `relay.yaml` keys and values | Safe config authoring | — |
| 25 | Learnings step: write run learnings back into team skills and decisions | Each run improves the next | Every compound engineering; Squad decisions log |
| 26 | **Send messages.** Today Relay only drafts messages for people into the report (`outbound_messages: DraftOnly`); add sending by mail or Teams after a human approves each message, with an audit trail, and only then an option to send | Coordination at run time | — |
| 27 | Packaging: `dotnet tool` and Copilot CLI plugin; `relay init` installs everything | One-step onboarding for any developer | — |
| 28 | Confirm `AGENTS.md` precedence (root to leaf, size cap) matches Copilot CLI and VS Code | Same repo guidance in every harness | OpenAI Codex `AGENTS.md` spec |

## P3: Phase 3, team platform

| # | Item | Source |
|---|---|---|
| 38 | **Local end-to-end sandbox:** verify a change against a running system before any shared environment: start the service and its dependencies locally (Azurite, Cosmos DB, Event Hubs and Kusto emulators, RabbitMQ, Azure Functions Core Tools, a local Service Fabric cluster) from the repository's own setup, run its integration and end-to-end tests, and fall back to a dev environment in Azure (#20) where no local emulator exists. Completes the SDLC loop: the change is proven running, not only built and unit-tested | — |
| 29 | Cloud runner: Relay runs in ADO pipelines with a service identity | Stripe devboxes |
| 30 | OpenTelemetry export and a central dashboard across runs and teams; one card per run and target | Uber Software Factory; Vibe Kanban |
| 31 | Richer state machine (loop, race, choice) | — |
| 32 | Eval suite as a regression benchmark gating Relay releases | Uber uReview |
| 33 | Internal policy model of phase x blast radius (implementation only, no new config) | Factory.ai Droids, Goose |
| 34 | **Low priority.** Optional Squad runtime as the per-repo executor, kept only if it beats the built-in crew in the eval | Squad |

## Known limitations today

- The test guard matches common skip markers by regex and has no per-target exception; a human answers "allow" when a change legitimately disables a test.
- The test guard and the reviewer skip merge commits, so conflict resolutions inside a merge are neither guarded nor reviewed.
- Clarify output varies between runs on the same input (observed 5/3/0, 1/4/2 and 0 questions); the run context and the decision map narrow this but do not remove it.
- A check that fails for reasons outside the change (network, registry, credentials) still sends a fix agent first (it then reports the blocker); backlog #8 would detect this before any fix runs.
- ADO PR creation and comments are implemented but not yet exercised live (P0 #2).
- Mutating live tests are never run without approval.
- Windows is the only tested platform. The shell layer supports bash, but it is untested.
