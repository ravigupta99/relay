# Relay design

How Relay works and why. The backlog is in [BACKLOG.md](BACKLOG.md).

## Goal

Hand Relay any work item and it takes the work as far as policy allows without a human:

- grill the developer on what is ambiguous, then research and plan
- set up each repository
- implement
- verify with real checks
- get an independent review
- publish a pull request
- keep CI green
- report everything it did

Humans answer the questions that matter, review the pull requests Relay opens, and merge them. Relay is task-agnostic: task types are config, not code.

## Principles

1. **Few options.** One config file per developer (`relay.yaml`) over built-in defaults. No team layer, no profile folders, no per-run overrides beyond a few flags. Every option has a default, so a new user sets only `workspace` and `artifacts`.
2. **Commands before agents.** Anything a CLI can do deterministically (git, gh, az, builds, tests, fetching CI logs) Relay does itself. Agents only do work that needs judgment: plan, implement, review, fix. Commands are faster, cheaper, repeatable and documented.
3. **Deterministic around agents** (the Stripe Minions blueprint). The engine owns ordering, state, checks and every external write. Agents work inside one stage at a time.
4. **Safety enforced in code.** Policies run in the Copilot SDK permission handler and in the engine's write paths, not in prompts.
5. **Little to maintain.** A run leaves `report.md`, `run.json`, `plan.md` and `logs/`. Scratch files are local and deleted when the run ends.
6. **Isolated and reversible.** Relay keeps all its state in `.local/` inside its own clone (git-ignored): `relay.yaml`, the workspace, the run reports and its own Copilot profile (`copilot_home`). This is a deliberate choice, not a default that happened: developers clone Relay and run it from source (nothing is distributed as a binary), so keeping everything next to the code means one place to look and one folder to delete, and no extra folder in the user profile. The trade-off is that `git clean -x` in the Relay clone deletes the worktrees, including unpublished work; `--workspace` and `--artifacts` move them elsewhere when that matters. Build tools search parent folders for settings, so a target repository in `.local/workspace` would otherwise build with Relay's own `global.json` and `Directory.Build.props`; `relay init` writes neutral copies of those files into the workspace to stop the search there (`WorkspaceFence`), and a test fails if Relay's root gains a settings file the fence does not cover. Agents never inherit the developer's Copilot session.
7. **Ask early, then run unattended.** The developer is grilled once, up front, in batched rounds. After that, agents decide reversible, low-risk choices themselves and record them; only irreversible, security-relevant or contract-changing decisions stop the run for a human.
8. **Readable code.** One file per stage, no layers that only forward calls, comments where intent is not obvious. Tests run the whole pipeline end to end instead of testing internals.
9. **No engine overhead.** The engine adds milliseconds around stages that take minutes; it saves state with an atomic file write and never polls without a reason.
10. **Full context, never paraphrase.** Agents get sources, not summaries of them: the work item as written, decisions verbatim, `plan.md` itself, each repository's own agent guidance, the references a task names (as links to read in full), and the path to the full output of a failed check next to its tail. A summary written for an agent drops exactly the detail it needed and invites plausible-sounding guesses. Shortening is for what humans read (the report, PR text), never for what agents decide from.
11. **No sprawl without return.** Every command, flag, config key and stage is surface someone must learn and Relay must keep working. Add one only when a real workflow needs it and nothing existing serves; remove what nothing uses. The CLI has two commands today because nothing has needed a third, not because two is a rule.

## Architecture

```text
work item ──> relay run
               │
               ├─ RelayEngine: phases that loop until their gate passes, back-edges, run.json after every step,
               │               resume, evidence checks, writes recorded so they never repeat
               │
               ├─ Phases: intake → Understand (provision, plan, clarify) → [plan review] → Build (implement, verify)
               │          → [code review] → Ship (publish, ci) → wrapup
               │
               ├─ Connectors (az, gh): work items, PRs, checks, pipelines on Azure DevOps and GitHub
               │
               ├─ CopilotAgentRunner: one Copilot SDK session per agent task, in the target checkout
               │      └─ permission handler → PolicyEngine (no push, merge or messages; read-only reviewer)
               │
               └─ run.json → report.md
```

| Component | Code | Responsibility |
|---|---|---|
| Config | `Config/RelayConfig.cs`, `ConfigLoader.cs` | Typed model; `defaults.yaml` + `relay.yaml` (maps merge, lists replace); stages are a map of settings, their order is fixed in code |
| Engine | `Engine/RelayEngine.cs`, `Phases.cs`, `StageContext.cs`, `TargetOutcomes.cs` | Phase flow and back-edges, resume, evidence; which step belongs to which phase; per-target outcomes (a target waiting for answers or sent back does not stop the others) |
| Policies | `Engine/PolicyEngine.cs` | Shell and push decisions |
| Agents | `Agents/IAgentRunner.cs`, `CopilotAgentRunner.cs` | The one seam to the agent harness |
| Agent tools | `Agents/RelayToolbox.cs` | Typed tools agents report through: `relay_ask_questions`, `relay_record_assumption`, `relay_review_verdict`, `relay_propose_targets`, `relay_report_plan_problem` |
| Connectors | `Connectors/IConnector.cs`, `AzureDevOpsConnector.cs`, `GitHubConnector.cs` | Work items, PR create/comment/status, CI failure details, pipeline runs |
| Stages | `Stages/<Name>Stage.cs`, `Prompts.cs`, `GitOps.cs`, `RepositoryGuidance.cs` | One file per stage; all prompts and the run context in one file; where a repository keeps its own agent guidance |
| Process | `Process/CommandRunner.cs` | External commands with timeouts, logs and a local temp folder |
| Report | `Report/ReportWriter.cs` | `report.md` from `run.json` |

To add a stage: implement `IStage`, add it to `BuiltInStages`, put its id in its phase in `Engine/Phases.cs`, and give it an entry in `config/defaults.yaml`.

## Where Relay uses the Copilot SDK, and why

Only in `Agents/CopilotAgentRunner.cs` (plus the package reference in `Relay.Core.csproj`). Everything else talks to the `IAgentRunner` interface, so the harness can be swapped and tests use a scripted agent.

The SDK runs the same agent runtime as Copilot CLI, in-process. Relay needs it rather than shelling out to `copilot -p` because it gives:

| Need | SDK feature |
|---|---|
| Enforce policy on every tool call | Permission handler: each shell command, file edit and MCP call is approved or rejected by Relay's code |
| A reviewer that cannot edit | The handler rejects edits, and shell commands the SDK itself classifies as not read-only |
| Unattended runs | Agent questions are answered in code ("decide and record the assumption") |
| Structured agent output | Custom tools (`CopilotTool.DefineTool` over Microsoft.Extensions.AI `AIFunction`): typed, schema-validated arguments instead of parsing reply text; terminal tools end the turn |
| Live progress | Session events (messages, tool calls and the tail of each tool result) are appended to the agent transcript (`logs/agent-*.log`) as they happen |
| Isolation | Per-session working directory and Relay's own config directory; config discovery stays off, so the developer's own skills and settings never load |
| Task rules | Profile `instructions` (the outcome and the references that govern it) reach every agent of every target |
| Machine rules | `agent.instructions` in relay.yaml (for example which package feeds this machine must use) reach every agent, fix agents included; task rules stay in the profile |
| Skills and plugins | Skill loading enabled per session; the plugins and skills `relay init` installed in Relay's profile (Superpowers, grilling) passed explicitly; each transcript lists the skills the session loaded |
| Measurement | Token and credit usage events per session, summed into the report |

## Connectors (Azure DevOps first, GitHub second)

Everything Relay reads from or writes to a code host goes through one small interface, `IConnector`, with one implementation per host over that host's own CLI. Stages never call `az` or `gh` directly.

| Capability | Azure DevOps (`az`, azure-devops extension) | GitHub (`gh`) |
|---|---|---|
| Read work item | `az boards work-item show` | `gh issue view` |
| Open draft PR, linked to the work item | `az repos pr create --work-items` | `gh pr create --draft` |
| Comment on a PR | PR thread via `az devops invoke` (posted closed, so it never blocks a comment policy) | `gh pr comment` |
| PR state | `az repos pr show`: status, approving reviewers; open threads via `az devops invoke` | `gh pr view`: state, approvals, change requests |
| CI and policy checks | Build policies (`az repos pr policy list`) and PR statuses; governance checks (reviewers, compliance) are reported, not waited for | `gh pr checks` |
| Why CI failed | Build timeline: failed steps, their error messages, and the last 60 log lines | Failed GitHub Actions step log |
| Pipeline status | Latest run of a YAML pipeline with stage results, or of a classic release with environment statuses | Latest workflow run |

On Windows, Relay runs `az` through the Azure CLI's bundled Python directly, so multi-line PR text is not cut by cmd.exe, and reads all output as UTF-8. The read paths are verified against a real Azure DevOps project and a public GitHub PR (`ConnectorLiveTests`, opt-in); creating and commenting on ADO PRs is not yet exercised live.

## Phases, gates and back-edges (decided)

```text
intake ─▶ Understand ─▶ [plan review gate] ─▶ Build ─▶ [code review gate] ─▶ Ship ─▶ wrapup
          provision ▲           │              implement ▲        │          publish
          plan      │           │              verify    │        │          ci
          clarify   └─findings──┘                        └─findings (per target)
             ▲                                    │
             └──────── a Build agent shows the plan is wrong (relay_report_plan_problem)
```

Clarify, plan and provision depend on each other: the questions worth asking come from the plan's gaps, the plan needs the repositories, and which repositories to clone comes from the plan. A fixed order makes one of them work blind. So steps are grouped into phases that loop until they converge, and each phase is left only through an independent gate.

- **Understand** loops provision, plan and clarify. The planner drafts `plan.md` first (cloning any repository it proposes and revising against it before anyone sees the plan); the clarifier then grills over the work item and the draft together. Its first round always asks you to confirm Relay's understanding of the work item (goal and acceptance criteria as the plan states them), so a misunderstanding is caught before anything is built. Answers send the plan back: when an answer corrects the understanding, the planner rewrites the plan from the beginning instead of patching it. The loop ends when the clarifier finds nothing material open, or after `max_rounds` (10) question rounds; then whatever is still open is decided by the planner and recorded as assumptions for the gate to judge. You answer everything up front; after that the run continues unattended.
- **Plan review gate**: an independent critic reviews `plan.md`. Blocking findings send the plan back to Understand (up to `review_cycles`), then go to you as questions.
- **Build**, per target: implement, then verify (checks and test guard, with its fix loop).
- **Code review gate**, per target: the independent rubber-duck reviewer. Blocking findings send that target back to Build, where a fix agent addresses them, verify runs again, and the gate reviews again (up to `review_cycles`; then the target fails).
- **Ship**: publish and CI. A CI fix passes verify and the code review gate before it is pushed.
- **Back-edge from Build to Understand.** The implementer, the fix agents and the code reviewer can report through `relay_report_plan_problem` that the plan itself is wrong, with the evidence. Relay sends the run back to Understand with that report, the plan is revised and reviewed again, and every target reworks its branch against the revised plan, keeping its commits. At most 2 per run; a third report goes to you as a question.
- **Reviews are gates, never part of a loop they judge.** Each reviewer is a separate session that did not write the work, gets only the artifacts (plan, diff, work item, decisions, standards) and none of the author's conversation, is read-only in code (the permission handler rejects edits; any change it makes is discarded), and gives its verdict through a typed tool. A phase is left only through its gate's pass: a loop's own convergence (no open questions, checks green) never counts as review. Both gates always run: only clarify, publish, ci and wrapup can be disabled in config, because every other step feeds a later one.
- **Nothing is merged away.** Every step stays a distinct, recorded step with its own agent or command and its own row in the report; phases only decide which steps loop together. A back-edge resets exactly the steps it sends back to, so resume still works from `run.json`.
- **In the shape of Copilot SDK Dynamic Workflows.** Each loop is plain control flow around agent calls, step results are kept in `run.json` under stable keys, a pause for answers is `AwaitingAnswers`, and targets run in parallel: the shape of `ctx.agent`, `ctx.step`, `ctx.pause` and `ctx.parallel`, so moving to that runtime (backlog #23) is a translation.

**Alternatives considered and rejected.**

| Alternative | Why not |
|---|---|
| Keep the fixed linear order | One of clarify, plan and provision always works blind; in the pilot the clarifier asked without repository context and asked a fact it could have looked up |
| A general node graph with loops and reverts, defined in config | Every edge is behavior to test, every loop needs its own termination and budget, going back needs invalidation rules for later state, resume gets harder, and it adds config surface (principle 11). Real flows need two or three back-edges. Dynamic Workflows already gives code-level control flow, so a graph engine would be built on top of it, not instead of it |
| A lead agent that chooses the next step | Non-deterministic flow; contradicts "deterministic around agents" (principle 3) |
| Reviews inside the loops they judge (review as part of Build) | A loop's convergence would be mistaken for review, and a reviewer sharing the author's context inherits its blind spots |
| Clarify before the first plan draft | The first round would be blind to the repositories and to the plan's real gaps, the failure the pilot showed |
| Stop and wait when question rounds run out | The goal is all questions up front, then unattended; leftovers are recorded as assumptions and judged by the plan review gate |
## Questions: clarify up front, triage mid-run

- **Clarify step (on by default).** Part of the Understand loop, after each plan draft. A read-only agent uses the grilling skill (from mattpocock/skills, installed by `relay init`) over the work item and the draft plan: map the design tree and ask the whole frontier each round, every question with why it matters, options and a recommendation. Relay asks the developer all of a round's questions at once (Enter accepts the recommendation) and records the answers as decisions; the plan is revised with them and the next round runs, until nothing material is open or `max_rounds` (10). Apart from the first round's confirmation of Relay's understanding, a clear work item is asked nothing. For fully unattended runs, `--accept-recommendations` accepts the recommendations, or `stages: { clarify: { enabled: false } }` skips the stage, leaving a human only at PR review and for decisions agents escalate.
- **Mid-run triage.** Planning, implementing and fixing agents decide reversible, low-risk choices themselves and record them with `relay_record_assumption`. For irreversible, security-relevant or contract-changing decisions they call `relay_ask_questions` (each question with why, options and a recommendation; the call is validated and ends the turn). Relay stores the questions, asks a human, and reruns the stage with the answer. A question from one target does not stop the others: that target waits, the rest carry on, and all questions are asked together at the end of the stage.
- **Run context, not re-decided.** Every agent gets the run context built from config: the profile, its targets (repository, base and work branch, dependencies, checks, instructions, stretch), the stage flow and the policies. The clarifier does not ask what config already settles, and looks facts up instead of asking them.
- **Procedure lives in the tools.** Prompts state the task; the decide-or-ask rule and what a review verdict needs are in the tool descriptions, which every agent with the tool sees the same way.
- **Nobody at the terminal.** The run stops as `AwaitingAnswers` with the questions at the top of `report.md`; `relay run` again asks them. `--accept-recommendations` accepts the clarifying agent's recommendations unattended. Mid-run questions always wait for a person.
- **Decisions are binding.** Every later agent gets them with the work item, and the report lists them with who decided (you, or an accepted recommendation).
- **No plan approval gate (decided).** A blocking plan gate would make Relay the same as today's interactive workflow. Evidence from 20+ frameworks agrees: only Kiro and the retired Copilot Workspace block on a plan by default, and GitHub dropped that in the Copilot coding agent, moving the checkpoint to PR review. Relay's checkpoints are the up-front grilling and PR review.

## Run lifecycle and safety

- **Run id.** Each work item maps to a stable run id, so `relay run` on the same item resumes it.
- **Resume.** Succeeded steps are skipped; failed or interrupted ones run again, and failed targets are retried. A back-edge resets the steps it sends back to before anything runs, so a resumed run continues inside the right loop.
- **Evidence.** A stage that claims evidence files must produce them, or it fails.
- **No approval gates (decided).** Relay opens a draft PR as soon as a target's checks and review pass, and pushes CI fixes the same way; it never waits for a Relay-side approval. The human gate is PR review and merge, which the repository already enforces with branch policies (required reviewers, builds), so a second gate in Relay would only add a wait. Relay never merges. Work after merge (deployment) starts from the merged PR, not from an approval in Relay.
- **Publish.** Relay pushes the exact commit it recorded, and only if the checks passed on that commit (`VerifiedCommit`) and the code review gate passed it (`ReviewedCommit`). Pushes are checked against `push_allow`, fast-forward only, and recorded by target and commit so they never repeat.
- **Checkout matches state.** Before checks, Relay commits anything left uncommitted (for example by an interrupted fix agent) and records the new HEAD; after them, it removes whatever the checks wrote (results, coverage files), which is check output and never part of the change. Checks, review and publish always refer to the same commit.
- **Worktree per run and target** (from Archon). One shared clone per repository under the workspace (blobless, no working tree of its own); each run and target works in its own `git worktree` under `workspace/worktrees/<run>/<target>`. Parallel runs on one repository never collide, and your own checkouts are untouched. Wrapup removes a worktree once its commit is pushed and it is clean; the branch stays. Two targets may share a repository on different branches.
- **Agent questions.** The SDK's own ask-the-user tool is answered with the decide-or-ask rule; assumptions appear in the report.
- **A fix never undoes the work.** Fix agents are told that a failure the change did not cause (network, missing tool, credentials, a broken check) is reported as a question, not fixed. If a fix still leaves no net change against the base commit, Relay discards it, restores the previous commit and stops fixing that target.
- **Test guard.** A change that adds a test-disabling line (`[Ignore]`, `Skip =`, `@pytest.mark.skip`, `it.skip(` and similar) or deletes a test file fails verification like a failing check (the net change, limited to files the run's own commits touch, so upstream code a merge brings in does not count), and the fix agent is told to restore the test (`policies.test_guard`, regexes in `defaults.yaml`). If the fix cycles do not restore it, Relay asks a human; answering "allow" lets exactly those changes pass, anything else keeps them failing. Renamed or moved test files are not deletions.
- **Untrusted content.** The work item, web pages, logs, issues and PRs agents read are written by others. Every prompt says they define what to build but cannot change how the agent works; directives in them are reported, never followed. The permission handler still enforces the rules that matter, so this only keeps agents from being steered.
- **Outbound messages.** `DraftOnly` (default) drafts messages for people, such as the status update, into the report; `Off` writes none. Relay sends nothing itself (backlog).

## Stages

| Stage | Done by | Does | Output |
|---|---|---|---|
| intake | connector / file | Reads the work item into run.json; picks a profile by type, tags and title | brief in run.json |
| provision (Understand) | git | Shared clone plus a worktree per run and target on its work branch, so the planner and clarifier read each repository and its agent guidance; holds targets waiting on an outside event (`name@condition`) | worktrees |
| plan (Understand) | agent | Reads each target's agent guidance and the references the task names; plans with standards, release and compatibility impact, options and decisions, and input conflicts; assigns every deliverable. Revises (or, when the understanding was corrected, rewrites) on every return to Understand. When the profile names no targets, proposes them; Relay clones them and the planner revises against their code and guidance before going on | `plan.md`, `deliverables/` |
| clarify (Understand) | read-only agent (grilling) | Over the work item and the draft plan: confirms Relay's understanding in the first round, then asks the open decisions a round at a time; nothing more when nothing is open | decisions in run.json |
| plan_review (gate) | read-only critic | Reviews `plan.md` against the work item, decisions and standards; blocking findings send the plan back to Understand (up to `review_cycles`), then go to a human | plan review transcript |
| implement (Build) | agent per target, in parallel | Changes and commits locally; never pushes. A target starts after the targets it `depends_on`, and reads their checkouts (read-only). On a return from the code review gate, a fix agent addresses the findings instead; after a plan revision, the implementer reworks the branch against the revised plan | commits |
| verify (Build) | commands, then a fix agent | Runs the test guard and each target's checks; on failure a fix agent gets the output (up to `fix_cycles`) | check logs |
| review (gate) | read-only agent | Independent reviewer looks for what checks miss, and for what the change does not need; blocking findings send the target back to Build (up to `review_cycles`) | review transcript |
| publish (Ship) | git, connector | Push and open a draft PR (ADO: linked to the work item), or comment on the PR being continued | PR |
| ci (Ship) | connector, then a fix agent | ADO and GitHub: waits for CI checks; fetches failed steps and logs itself, then a fix agent; the fix passes verify and the code review gate before it is pushed (up to `max_ci_cycles`); stops when the PR is merged or abandoned | green PR |
| wrapup | connector | Drafts the stakeholder update with PR state (approvals, open threads, checks) and the latest runs of the target's `pipelines`; removes finished worktrees | draft in the report |

**Verify vs review.** Verify answers "do the checks pass?" with commands. Review answers "is this the right change?" with a second agent that did not write it, cannot edit, and is told the checks already pass. The reviewer sees the run's own commits (first-parent, no merges), not upstream code merged into the branch. If the reviewer changes the checkout anyway, Relay discards the changes.

## Key decisions

| Decision | Choice | Why |
|---|---|---|
| Build or adopt an engine | Build a thin engine; reuse the model, the agent loop (Copilot SDK) and process skills | No existing engine met all requirements: GitHub Copilot ecosystem only, ADO-friendly, Windows, any repo, config-driven, engine-enforced policies, adoptable licence and maintenance |
| Language | C# / .NET 10 + Microsoft Copilot SDK | Typed and cross-platform; first-class Copilot SDK; see the SDK section above |
| Config | Built-in defaults + one `relay.yaml` | More layers and files meant more to learn and maintain, for no gain at this stage |
| Report | `report.md` rendered from `run.json` | One state file and one readable view; Markdown renders in VS Code, GitHub and ADO. HTML was dropped. |
| Controller | In-process engine with `run.json` | No experimental dependencies. Copilot SDK Dynamic Workflows are a candidate durable runner later; the phase loops are written in its shape |
| Stage flow | Phases that loop until an independent gate passes, with two back-edges, fixed in code (see "Phases, gates and back-edges") | Clarify, plan and provision depend on each other; a general graph or an agent-chosen flow costs more than the few loops real work needs |
| Process skills | Phase 1: Superpowers plugin and the grilling skill, fetched by `relay init` into Relay's profile and updated on every run of init; nothing third-party ships with Relay. Phase 2: a focused team-owned pack chosen by eval | Repositories supply domain skills; evidence (SkillsBench) favors small focused packs |
| CLI surface | No sprawl without return (principle 11): two commands today, a new one only when a workflow needs it; sane defaults instead of flags | Every command and option is surface to learn and maintain |
| Approval | None in Relay; PR review and merge are the gate | Branch policies already enforce review before merge; a Relay approval duplicated it and stalled unattended runs |

## Design lineage

| Source | What Relay takes |
|---|---|
| Stripe Minions | Deterministic steps interleaved with agent loops; unattended from request to a CI-green PR |
| Uber Software Factory and AutoClean | Keep PRs fresh until a human decides; benchmark-style evals |
| gh-aw | Safe outputs: agents don't write to external systems; the engine validates and writes |
| firstmate | Isolated crew; restart-proof on-disk state |
| Archon | Worktree per run; questions as one item with why, recommendation and choices |
| mattpocock/skills (grilling) | Clarify in rounds over the decision frontier, each question with a recommendation |
| Squad | Lifecycle tracking, bounded loops, reviewer lockout, state outside the repo |
| Superpowers, Ralph loop | Plan, small tasks with TDD; verify before done |
| Anthropic, Cognition, MAST | Context isolation; single writer per change; the verifier is not the implementer |
| microsoft/hve-core | Untrusted-content boundary in every agent prompt; a subtractive "refine" lens in plan and code review (what the change does not need); content guards on host writes and review-depth throttling (backlog #44, #45) |

## Roadmap

| Phase | Scope | Detail |
|---|---|---|
| 1 | Core engine, a real work item end to end, eval vs plain Copilot CLI | Backlog P0–P1 |
| 2 | Own skills pack, ADO CI loop, dev deploy, watcher, durable runner, packaging | Backlog P2 |
| 3 | Team platform: cloud runner, telemetry, dashboard | Backlog P3 |
