# Relay design

How Relay works and why. The backlog is in [BACKLOG.md](BACKLOG.md).

## Goal

Hand Relay a task file (markdown: what to do, with links to the work items, pages and pipelines that define it) and it takes the work as far as policy allows without a human:

- grill the developer on what is ambiguous, then research and plan
- set up each repository
- implement
- verify with real checks
- get an independent review
- publish a pull request
- keep CI green
- report everything it did

Humans answer the questions that matter, review the pull requests Relay opens, and merge them. Relay is task-agnostic: everything about the task is in the task file and what it links to, never in code or config.

## Principles

1. **Few options.** One config file per developer (`relay.yaml`) over built-in defaults. No team layer, no task profiles, no per-run overrides beyond a few flags. Every option has a default, so a new user sets only `workspace` and `artifacts`.
2. **Exact work in code, the rest through existing tools.** Relay runs what must be exact and repeatable itself: git, the checks, pushes. Reading and writing code hosts, trackers and documentation (work items, pull requests, CI results and logs, pipelines, docs) goes through tools that already exist, MCP servers and the az and gh CLIs, used by agents. The servers cover every host and documentation source, are maintained by their owners, and an agent can follow whatever a task links to, which code written for a fixed set of link types cannot. Relay has its own host code only where it saves real time or tokens or must be exact, and keeps it to reads over the official CLIs: watching a pull request's CI (`Connectors/CodeHost.cs`).
3. **Deterministic around agents** (the Stripe Minions blueprint). The engine owns ordering, state, checks and pushes. Agents work inside one stage at a time, and only the publish agent, after both gates, may change a code host.
4. **Safety enforced in code.** Policies run in the Copilot SDK permission handler and in the engine's write paths, not in prompts.
5. **Little to maintain.** A run leaves `report.md`, `run.json`, `brief.md`, `plan.md` and `logs/`. Scratch files are local and deleted when the run ends.
6. **Isolated and reversible.** Relay keeps all its state in `.local/` inside its own clone (git-ignored): `relay.yaml`, the workspace, the run reports and its own Copilot profile (`copilot_home`). This is a deliberate choice, not a default that happened: developers clone Relay and run it from source (nothing is distributed as a binary), so keeping everything next to the code means one place to look and one folder to delete, and no extra folder in the user profile. The trade-off is that `git clean -x` in the Relay clone deletes the worktrees, including unpublished work; `--workspace` and `--artifacts` move them elsewhere when that matters. Build tools search parent folders for settings, so a target repository in `.local/workspace` would otherwise build with Relay's own `global.json` and `Directory.Build.props`; `relay init` writes neutral copies of those files into the workspace to stop the search there (`WorkspaceFence`), and a test fails if Relay's root gains a settings file the fence does not cover. Agents never inherit the developer's Copilot session.
7. **Ask early, then run unattended.** The developer is grilled once, up front, in batched rounds. After that, agents decide reversible, low-risk choices themselves and record them; only irreversible, security-relevant or contract-changing decisions stop the run for a human.
8. **Readable code.** One file per stage, no layers that only forward calls, comments where intent is not obvious. Tests run the whole pipeline end to end instead of testing internals.
9. **No engine overhead.** The engine adds milliseconds around stages that take minutes; it saves state with an atomic file write and never polls without a reason.
10. **Full context, never paraphrase.** Agents get sources, not summaries of them: the task file as written, what intake fetched for it copied as fetched, decisions verbatim, `plan.md` itself, each repository's own agent guidance, the references a task names (as links to read in full), and the path to the full output of a failed check next to its tail. A summary written for an agent drops exactly the detail it needed and invites plausible-sounding guesses. Shortening is for what humans read (the report, PR text), never for what agents decide from.
11. **No sprawl without return.** Every command, flag, config key and stage is surface someone must learn and Relay must keep working. Add one only when a real workflow needs it and nothing existing serves; remove what nothing uses. The CLI has two commands today because nothing has needed a third, not because two is a rule.

## Architecture

```text
task.md ───> relay run
               │
               ├─ RelayEngine: phases that loop until their gate passes, back-edges, run.json after every step,
               │               resume, evidence checks, writes recorded so they never repeat
               │
               ├─ Phases: intake → Understand (provision, plan, clarify) → [plan review] → Build (implement, verify)
               │          → [code review] → Ship (publish, ci) → wrapup
               │
               ├─ CopilotAgentRunner: one Copilot SDK session per agent task, in the target checkout
               │      ├─ MCP servers from relay.yaml, plus az and gh: work items, PRs, checks, pipelines, docs
               │      └─ permission handler → PolicyEngine (no push, merge or messages; code-host writes only for
               │                              the publish agent; read-only reviewer)
               │
               └─ run.json → report.md
```

| Component | Code | Responsibility |
|---|---|---|
| Config | `Config/RelayConfig.cs`, `ConfigLoader.cs` | Typed model; `defaults.yaml` + `relay.yaml` (maps merge, lists replace); stages are a map of settings, their order is fixed in code |
| Engine | `Engine/RelayEngine.cs`, `Phases.cs`, `StageContext.cs`, `TargetOutcomes.cs` | Phase flow and back-edges, resume, evidence; which step belongs to which phase; per-target outcomes (a target waiting for answers or sent back does not stop the others) |
| Policies | `Engine/PolicyEngine.cs` | Shell and push decisions, including which shell commands change a code host |
| Agents | `Agents/IAgentRunner.cs`, `CopilotAgentRunner.cs` | The one seam to the agent harness |
| Code host | `Connectors/CodeHost.cs` | Which repository a PR URL belongs to; a PR's state and CI checks over `gh` and `az` (reads only) |
| Agent tools | `Agents/RelayToolbox.cs` | Typed tools agents report through: `relay_ask_questions`, `relay_record_assumption`, `relay_review_verdict`, `relay_propose_targets`, `relay_report_plan_problem`, `relay_report_pull_request` |
| Stages | `Stages/<Name>Stage.cs`, `Prompts.cs`, `GitOps.cs`, `RepositoryGuidance.cs` | One file per stage; all prompts and the run context in one file; where a repository keeps its own agent guidance |
| Process | `Process/CommandRunner.cs` | External commands with timeouts, logs and a local temp folder |
| Report | `Report/ReportWriter.cs` | `report.md` from `run.json` |

To add a stage: implement `IStage`, add it to `BuiltInStages`, put its id in its phase in `Engine/Phases.cs`, and give it an entry in `config/defaults.yaml`.

## Where Relay uses the Copilot SDK, and why

Only in `Agents/CopilotAgentRunner.cs` (plus the package reference in `Relay.Core.csproj`). Everything else talks to the `IAgentRunner` interface, so the harness can be swapped and tests use a scripted agent.

The SDK runs the same agent runtime as Copilot CLI, in-process. Relay needs it rather than shelling out to `copilot -p` because it gives:

| Need | SDK feature |
|---|---|
| Enforce policy on every tool call | Permission handler: each shell command, file edit and MCP call that is not declared read-only is approved or rejected by Relay's code (the runtime approves MCP tools that declare themselves read-only without asking) |
| Code hosts and documentation | `agent.mcp_servers` from relay.yaml passed to every session (`SessionMcpOptions`), next to the runtime's built-in GitHub server; they sign in with the developer's own az and gh sign-in, unattended |
| A reviewer that cannot edit | The handler rejects edits, and shell commands the SDK itself classifies as not read-only |
| Unattended runs | Agent questions are answered in code ("decide and record the assumption") |
| Structured agent output | Custom tools (`CopilotTool.DefineTool` over Microsoft.Extensions.AI `AIFunction`): typed, schema-validated arguments instead of parsing reply text; terminal tools end the turn |
| Live progress | Session events (messages, tool calls and the tail of each tool result) are appended to the agent transcript (`logs/agent-*.log`) as they happen |
| Isolation | Per-session working directory and Relay's own config directory; config discovery stays off, so the developer's own skills and settings never load |
| Task rules | The brief (the task file plus what intake fetched) reaches every agent of every target |
| Machine rules | `agent.instructions` in relay.yaml (for example which package feeds this machine must use) reach every agent, fix agents included; task rules stay in the task file |
| Skills and plugins | Skill loading enabled per session; the plugins and skills `relay init` installed in Relay's profile (Superpowers, grilling) passed explicitly; each transcript lists the skills the session loaded |
| Measurement | Token and credit usage events per session, summed into the report |

## Task input and code hosts (decided)

**One input: a task file.** `relay run <task.md>` takes a markdown file in free text: what to do, with links to the work items, issues, pull requests, pipelines and documentation that define it. The file's full path is the run's identity, so running it again resumes the run. There is no front matter, no other input mode, and no task profile in config: everything about the task is in the file and what it links to.

**Intake is an agent.** It reads the task file, decides which references bear on the work (following links inside them when they do, and recording what it followed and skipped), fetches them read-only, and writes `brief.md`: the task file, each source copied as fetched, the Azure DevOps work items the work implements, and the pipelines to report at the end. Every later agent gets the brief, and may fetch more itself (the planner reads sister documentation pages, the CI agent reads failure logs). A reference intake cannot fetch is a question only when the requirement itself lives there; otherwise it is an assumption.

**Fetched again on every run.** Each `relay run` of the same file runs intake again, with the previous brief beside it (`brief.previous.md`). When a change affects the plan (requirement, acceptance criteria, a standard, a decision), intake reports a plan problem and the run goes back to Understand, through the same back-edge Build agents use.

**Code hosts through MCP servers and the CLIs, not Relay code.** Agents reach Azure DevOps, GitHub, Microsoft Learn, Engineering Hub and any other source through the MCP servers in `agent.mcp_servers`, falling back to `az` and `gh`. Relay itself pushes with git. The publish agent opens the draft PR (linked to the brief's work items on Azure Repos) or comments on it, and reports its URL through `relay_report_pull_request`; Relay checks the URL belongs to the target's repository. The wrap-up agent drafts the status update with each PR's state and the latest run of every pipeline the brief and plan list. A remote that is neither GitHub nor Azure DevOps gets the push only.

**Watching CI is code (decided).** A pipeline takes minutes to hours, and an agent session per poll cost tokens every time and left the model to guess which checks were CI. Relay reads the PR itself every `poll_seconds` (60): `gh pr view --json state,statusCheckRollup` on GitHub, where every check counts as CI; `az repos pr show` and `az repos pr policy list` on Azure DevOps, where blocking Build policies are CI and every other policy, Status policies included, waits on people (on real repositories Status policies are mostly governance gates such as code review compliance and ownership). Results count only for the commit Relay pushed (GitHub's head commit, ADO's last merge source), since a host shows the previous push's checks for a moment. A GitHub run waiting for someone to approve it or release an environment waits on people. Only when CI fails does an agent run, once, to read the failed steps and logs for the fix agent.

**Who may write.** Only the publish agent, which runs after both gates, may change a code host: MCP tools that do not declare themselves read-only, and the shell commands in `policies.external_write_commands`. Approving, voting, merging, auto-completing and taking a PR out of draft stay denied for every agent, the publish agent included, by a rule built into Relay that covers both shell commands and MCP calls (`PolicyEngine`); so is opening a PR without an explicit draft flag, since both CLIs and both MCP servers open a ready PR by default. The runtime approves MCP tools that declare themselves read-only; a server whose read tools do not say so (Engineering Hub, at the time of writing) is marked `read_only: true` in relay.yaml, otherwise its tools are publish-only.

```yaml
agent:
  mcp_servers:
    Microsoft-Docs: { url: https://learn.microsoft.com/api/mcp }
    ado: { command: npx, args: [-y, "@azure-devops/mcp@2.11.0", contoso, --authentication, azcli] }
    enghub: { command: enghub-mcp, args: [start], read_only: true }
```

Pin a server's version (as above), so a new release cannot change its tools under a run.

**Alternatives considered and rejected.**

| Alternative | Why not |
|---|---|
| Relay's own connectors for everything (Relay's first design) | Per-host parsing code for work items, PR writes and pipelines, a fixed set of link types, and no reach into documentation sources; the MCP servers already do this. Only CI watching came back as code, for cost and accuracy |
| Agents watching CI | One agent session per poll (up to about 96 per target in the worst case) and a model's guess at which checks are CI; replaced by `CodeHost` |
| Relay code calling MCP servers directly (MCP C# SDK) | Ties Relay's code to each server's tool names and shapes, which differ between servers and versions; still per-host code |
| Task profiles in relay.yaml (types, matching rules, fixed targets) | Task knowledge in config, a second place to describe a task, and fixed targets the planner could not question |
| An ADO id or GitHub URL as the input | Only one reference per run, and Relay code had to know how to read each kind |
| Relay saving raw tool results and diffing them on resume | Extra machinery for an exact copy; the brief keeps the links, so any agent can fetch the original |
| Agents writing anywhere they like | A planner or implementer posting before the gates would publish unreviewed work, and a resumed run could post twice |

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

- **Understand** loops provision, plan and clarify. The planner drafts `plan.md` first (cloning any repository it proposes and revising against it before anyone sees the plan); the clarifier then grills over the brief and the draft together. Its first round always asks you to confirm Relay's understanding of the task (goal and acceptance criteria as the plan states them), so a misunderstanding is caught before anything is built. Answers send the plan back: when an answer corrects the understanding, the planner rewrites the plan from the beginning instead of patching it. The loop ends when the clarifier finds nothing material open, or after `max_rounds` (10) question rounds; then whatever is still open is decided by the planner and recorded as assumptions for the gate to judge. You answer everything up front; after that the run continues unattended.
- **Plan review gate**: an independent critic reviews `plan.md`. Blocking findings send the plan back to Understand (up to `review_cycles`), then go to you as questions.
- **Build**, per target: implement, then verify (checks and test guard, with its fix loop).
- **Code review gate**, per target: the independent rubber-duck reviewer. Blocking findings send that target back to Build, where a fix agent addresses them, verify runs again, and the gate reviews again (up to `review_cycles`; then the target fails).
- **Ship**: publish and CI. A CI fix passes verify and the code review gate before it is pushed.
- **Back-edges to Understand.** On a later `relay run`, intake reports a change in the task or its sources that affects the plan; a run that had already shipped then reworks, republishes, checks CI and wraps up again, and these reports do not count against the agents' limit below. The implementer, the fix agents and the code reviewer can report through `relay_report_plan_problem` that the plan itself is wrong, with the evidence. Relay sends the run back to Understand with that report, the plan is revised and reviewed again, and every target reworks its branch against the revised plan, keeping its commits. At most 2 per run; a third report goes to you as a question.
- **Reviews are gates, never part of a loop they judge.** Each reviewer is a separate session that did not write the work, gets only the artifacts (plan, diff, brief, decisions, standards) and none of the author's conversation, is read-only in code (the permission handler rejects edits; any change it makes is discarded), and gives its verdict through a typed tool. A phase is left only through its gate's pass: a loop's own convergence (no open questions, checks green) never counts as review. Both gates always run: only clarify, publish, ci and wrapup can be disabled in config, because every other step feeds a later one.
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

- **Clarify step (on by default).** Part of the Understand loop, after each plan draft. A read-only agent uses the grilling skill (from mattpocock/skills, installed by `relay init`) over the brief and the draft plan: map the design tree and ask the whole frontier each round, every question with why it matters, options and a recommendation. Relay asks the developer all of a round's questions at once (Enter accepts the recommendation) and records the answers as decisions; the plan is revised with them and the next round runs, until nothing material is open or `max_rounds` (10). Apart from the first round's confirmation of Relay's understanding, a clear task is asked nothing. For fully unattended runs, `--accept-recommendations` accepts the recommendations, or `stages: { clarify: { enabled: false } }` skips the stage, leaving a human only at PR review and for decisions agents escalate.
- **Mid-run triage.** Planning, implementing and fixing agents decide reversible, low-risk choices themselves and record them with `relay_record_assumption`. For irreversible, security-relevant or contract-changing decisions they call `relay_ask_questions` (each question with why, options and a recommendation; the call is validated and ends the turn). Relay stores the questions, asks a human, and reruns the stage with the answer. A question from one target does not stop the others: that target waits, the rest carry on, and all questions are asked together at the end of the stage.
- **Run context, not re-decided.** Every agent gets the run context: the targets the planner chose (repository, base branch, dependencies, checks, instructions), the stage flow and the policies. The clarifier does not ask what the run context already settles, and looks facts up instead of asking them.
- **Procedure lives in the tools.** Prompts state the task; the decide-or-ask rule and what a review verdict needs are in the tool descriptions, which every agent with the tool sees the same way.
- **Nobody at the terminal.** The run stops as `AwaitingAnswers` with the questions at the top of `report.md`; `relay run` again asks them. `--accept-recommendations` accepts the clarifying agent's recommendations unattended. Mid-run questions always wait for a person.
- **Decisions are binding.** Every later agent gets them with the brief, and the report lists them with who decided (you, or an accepted recommendation).
- **No plan approval gate (decided).** A blocking plan gate would make Relay the same as today's interactive workflow. Evidence from 20+ frameworks agrees: only Kiro and the retired Copilot Workspace block on a plan by default, and GitHub dropped that in the Copilot coding agent, moving the checkpoint to PR review. Relay's checkpoints are the up-front grilling and PR review.

## Run lifecycle and safety

- **Run id.** Each task file (by full path) maps to a stable run id, so `relay run` on the same file resumes it; intake reads the file and its sources again each time.
- **Resume.** Succeeded steps are skipped; failed or interrupted ones run again, and failed targets are retried. A back-edge resets the steps it sends back to before anything runs, so a resumed run continues inside the right loop.
- **Evidence.** A stage that claims evidence files must produce them, or it fails.
- **No approval gates (decided).** Relay opens a draft PR as soon as a target's checks and review pass, and pushes CI fixes the same way; it never waits for a Relay-side approval. The human gate is PR review and merge, which the repository already enforces with branch policies (required reviewers, builds), so a second gate in Relay would only add a wait. Relay never merges. Work after merge (deployment) starts from the merged PR, not from an approval in Relay.
- **Publish.** Relay pushes the exact commit it recorded, and only if the checks passed on that commit (`VerifiedCommit`) and the code review gate passed it (`ReviewedCommit`). Pushes are checked against `push_allow`, fast-forward only, and recorded by target and commit so they never repeat. Then the publish agent opens the draft PR or comments on it (it looks for one from the branch first, so a resumed run never opens a second).
- **Checkout matches state.** Before checks, Relay commits anything left uncommitted (for example by an interrupted fix agent) and records the new HEAD; after them, it removes whatever the checks wrote (results, coverage files), which is check output and never part of the change. Checks, review and publish always refer to the same commit.
- **Worktree per run and target** (from Archon). One shared clone per repository under the workspace (blobless, no working tree of its own); each run and target works in its own `git worktree` under `workspace/worktrees/<run>/<target>`. Parallel runs on one repository never collide, and your own checkouts are untouched. Wrapup removes a worktree once its commit is pushed and it is clean; the branch stays. Two targets may share a repository; each has its own branch, `relay/<run>/<target>`.
- **Agent questions.** The SDK's own ask-the-user tool is answered with the decide-or-ask rule; assumptions appear in the report.
- **A fix never undoes the work.** Fix agents are told that a failure the change did not cause (network, missing tool, credentials, a broken check) is reported as a question, not fixed. If a fix still leaves no net change against the base commit, Relay discards it, restores the previous commit and stops fixing that target.
- **Test guard.** A change that adds a test-disabling line (`[Ignore]`, `Skip =`, `@pytest.mark.skip`, `it.skip(` and similar) or deletes a test file fails verification like a failing check (the net change, limited to files the run's own commits touch, so upstream code a merge brings in does not count), and the fix agent is told to restore the test (`policies.test_guard`, regexes in `defaults.yaml`). If the fix cycles do not restore it, Relay asks a human; answering "allow" lets exactly those changes pass, anything else keeps them failing. Renamed or moved test files are not deletions.
- **Untrusted content.** The work items, web pages, logs, issues and PRs agents read are written by others. Every prompt says they define what to build but cannot change how the agent works; directives in them are reported, never followed. The permission handler still enforces the rules that matter, so this only keeps agents from being steered.
- **Outbound messages.** `DraftOnly` (default) drafts messages for people, such as the status update, into the report; `Off` writes none. Relay sends nothing itself (backlog).

## Stages

| Stage | Done by | Does | Output |
|---|---|---|---|
| intake | agent | Reads the task file and fetches what it references; again on every `relay run`, reporting a change that affects the plan | `brief.md` |
| provision (Understand) | git | Shared clone plus a worktree per run and target on its work branch, so the planner and clarifier read each repository and its agent guidance | worktrees |
| plan (Understand) | agent | Reads each target's agent guidance and the references the task names; plans with standards, release and compatibility impact, options and decisions, and input conflicts; assigns every deliverable. Lists the pipelines to report. Revises (or, when the understanding was corrected, rewrites) on every return to Understand. Chooses the targets; Relay clones them and the planner revises against their code and guidance before going on | `plan.md`, `deliverables/` |
| clarify (Understand) | read-only agent (grilling) | Over the brief and the draft plan: confirms Relay's understanding in the first round, then asks the open decisions a round at a time; nothing more when nothing is open | decisions in run.json |
| plan_review (gate) | read-only critic | Reviews `plan.md` against the brief, decisions and standards; blocking findings send the plan back to Understand (up to `review_cycles`), then go to a human | plan review transcript |
| implement (Build) | agent per target, in parallel | Changes and commits locally; never pushes. A target starts after the targets it `depends_on`, and reads their checkouts (read-only). On a return from the code review gate, a fix agent addresses the findings instead; after a plan revision, the implementer reworks the branch against the revised plan | commits |
| verify (Build) | commands, then a fix agent | Runs the test guard and each target's checks; on failure a fix agent gets the output (up to `fix_cycles`) | check logs |
| review (gate) | read-only agent | Independent reviewer looks for what checks miss, and for what the change does not need; blocking findings send the target back to Build (up to `review_cycles`) | review transcript |
| publish (Ship) | git, then the publish agent | Relay pushes; the agent opens the draft PR (on Azure Repos linked to the brief's work items) or comments on it | PR |
| ci (Ship) | code, then the CI and fix agents | Relay reads the PR's CI checks every `poll_seconds` until they finish (checks waiting on people are reported, not waited for); on a failure the CI agent reads its steps and logs once and a fix agent acts on them, and the fix passes verify and the code review gate before it is pushed (up to `max_ci_cycles`); stops when the PR is merged or abandoned | green PR |
| wrapup | git, then an agent | Removes finished worktrees; the agent drafts the stakeholder update with each PR's state and the latest run of every pipeline the brief and plan list | draft in the report |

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
