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
2. **Agents propose; code decides and acts.** Agents do the work that needs judgment: understanding a task and what its sources mean, planning, writing and fixing code, reviewing. Everything with a fixed procedure or a governance consequence is Relay's own code: git, the checks and the change guards, checking the planner's proposal, fetching the tracker items a task file links, pushing and forking, opening and commenting on pull requests, watching CI and reading its logs, and the status update. Code is exact, repeatable and costs no tokens, and a rule enforced in code cannot be talked out of or misread. Every agent output that drives a decision arrives through a typed tool and is checked in code before Relay acts on it: a proposed repository must answer, a cited contribution file must exist, a plan problem needs its evidence. The mechanics reuse what exists: the official `az` and `gh` CLIs with the developer's own sign-in for Relay's host calls, Microsoft's secret scanner (`Microsoft.Security.Utilities.Core`) for secrets, and MCP servers through which agents read whatever else a task links (documentation, wiki pages), which code written for a fixed set of link types cannot.
3. **Deterministic around agents** (the Stripe Minions blueprint). The engine owns ordering, state, checks and every write outside the checkouts. Agents work inside one stage at a time and only read code hosts and trackers; Relay alone writes to them, after both gates.
4. **Safety enforced in code.** Policies run in the Copilot SDK permission handler and in the engine's write paths, not in prompts.
5. **Little to maintain.** A run leaves `report.md`, `run.json`, `brief.md`, `plan.md` and `logs/`. Scratch files are local and deleted when the run ends.
6. **Isolated and reversible.** Relay keeps all its state in `.local/` inside its own clone (git-ignored): `relay.yaml`, the workspace, the run reports and its own Copilot profile (`copilot_home`). This is a deliberate choice, not a default that happened: developers clone Relay and run it from source (nothing is distributed as a binary), so keeping everything next to the code means one place to look and one folder to delete, and no extra folder in the user profile. The trade-off is that `git clean -x` in the Relay clone deletes the worktrees, including unpublished work; `--workspace` and `--artifacts` move them elsewhere when that matters. Build tools search parent folders for settings, so a target repository in `.local/workspace` would otherwise build with Relay's own `global.json` and `Directory.Build.props`; `relay init` writes neutral copies of those files into the workspace to stop the search there (`WorkspaceFence`), and a test fails if Relay's root gains a settings file the fence does not cover. Agents never inherit the developer's Copilot session.
7. **Ask early, then run unattended.** The developer is grilled once, up front, in batched rounds. After that, agents decide reversible, low-risk choices themselves and record them; only irreversible, security-relevant or contract-changing decisions stop the run for a human.
8. **Readable code.** One file per stage, no layers that only forward calls, comments where intent is not obvious. Tests run the whole pipeline end to end instead of testing internals.
9. **No engine overhead.** The engine adds milliseconds around stages that take minutes; it saves state with an atomic file write and never polls without a reason.
10. **Full evidence, never a cut of it.** Agents get sources, not summaries of them: the task file as written, what intake fetched for it copied as fetched, decisions verbatim, `plan.md` itself, each repository's own agent guidance, the references a task names (as links to read in full), and the path to the full output of a failed check or CI run, never a tail of it. A summary or excerpt written for an agent drops exactly the detail it needed (the first error usually sits far from the end of a log) and invites plausible-sounding guesses; an agent given the whole file searches it. The same holds for lists: no cap on findings, files or failed steps. A source too large to inline is given by path, never as a slice. Shortening is for what humans read (the report, PR text), never for what agents decide from; AGENTS.md makes it a review rule for every change to a prompt, tool result or stage output.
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
               │      └─ permission handler → PolicyEngine (no push, no code-host or tracker writes, no messages;
               │                              read-only reviewer)
               │
               ├─ Relay's own host code over az and gh: tracker items for the brief, fork and push, draft PRs and
               │      comments, CI checks and failure logs, latest pipeline runs
               │
               └─ run.json → report.md
```

| Component | Code | Responsibility |
|---|---|---|
| Config | `Config/RelayConfig.cs`, `ConfigLoader.cs` | Typed model; `defaults.yaml` + `relay.yaml` (maps merge, lists replace); stages are a map of settings, their order is fixed in code |
| Engine | `Engine/RelayEngine.cs`, `Phases.cs`, `StageContext.cs`, `TargetOutcomes.cs` | Phase flow and back-edges, resume, evidence; which step belongs to which phase; per-target outcomes (a target waiting for answers or sent back does not stop the others) |
| Policies | `Engine/PolicyEngine.cs` | Shell and push decisions; the built-in rule that no agent changes a code host or tracker |
| Agents | `Agents/IAgentRunner.cs`, `CopilotAgentRunner.cs` | The one seam to the agent harness |
| Code host | `Connectors/CodeHost.cs`, `CodeHost.Publish.cs` | Which repository a PR URL belongs to; a PR's state and CI checks; push rights, the developer's fork, finding, opening (always draft) and commenting on the target's PR; over `gh` and `az` |
| Links, sources, pipelines | `Connectors/Links.cs`, `Sources.cs`, `Pipelines.cs`, `Cli.cs` | The links Relay follows itself, recognized by shape; work items, issues and PRs fetched verbatim for the brief; a failed CI run's steps and logs; a pipeline's latest run |
| Agent tools | `Agents/RelayToolbox.cs` | Typed tools agents report through: `relay_ask_questions`, `relay_record_assumption`, `relay_review_verdict`, `relay_propose_targets`, `relay_report_plan_problem`, `relay_map_decisions` (the clarifier's decision map) |
| Stages | `Stages/<Name>Stage.cs`, `Prompts.cs`, `GitOps.cs`, `PlanChecks.cs`, `PathGlob.cs`, `RepositoryGuidance.cs` | One file per stage; all prompts and the run context in one file; the code checks on the planner's proposal; target path globs; where a repository keeps its own agent guidance |
| Process | `Process/CommandRunner.cs` | External commands with timeouts, logs and a local temp folder |
| Report | `Report/ReportWriter.cs` | `report.md` from `run.json` |

To add a stage: implement `IStage`, add it to `BuiltInStages`, put its id in its phase in `Engine/Phases.cs`, and give it an entry in `config/defaults.yaml`.

## Where Relay uses the Copilot SDK, and why

Only in `Agents/CopilotAgentRunner.cs` (plus the package reference in `Relay.Core.csproj`). Everything else talks to the `IAgentRunner` interface, so the harness can be swapped and tests use a scripted agent.

The SDK runs the same agent runtime as Copilot CLI, in-process. Relay needs it rather than shelling out to `copilot -p` because it gives:

| Need | SDK feature |
|---|---|
| Enforce policy on every tool call | Permission handler: each shell command, file edit and MCP call that is not declared read-only is approved or rejected by Relay's code (the runtime approves MCP tools that declare themselves read-only without asking) |
| Reading code hosts and documentation | `agent.mcp_servers` from relay.yaml passed to every session (`SessionMcpOptions`), next to the runtime's built-in GitHub server; they sign in with the developer's own az and gh sign-in, unattended. Tools that may change external state are denied |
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

**Intake is code plus an agent (decided).** Relay reads the task file and recognizes the links it follows itself by their shape (`Links`): Azure DevOps work items (on either host name) and GitHub issues and pull requests. It fetches each verbatim over `az` and `gh` into `sources/` (`Sources`: the text fields as stored, the links between items with web URLs, and the comments; bookkeeping fields such as revision and change dates are left out, so an item's content changes only when people change it), and records the work items its pull requests link to. The intake agent reads those, fetches what else bears on the work (documentation and wiki pages, items the sources link to, any link Relay could not fetch) through MCP servers, `az`, `gh` or a web fetch, and writes `intake-notes.md`: what it fetched, copied as fetched, and what it followed and skipped. Relay assembles `brief.md` from the task file, its own fetches and the notes, so the requirement reaches every agent exactly as people wrote it, and the agent spends no output tokens copying it. A reference nobody can fetch is a question only when the requirement itself lives there; otherwise it is an assumption.

**Fetched again on every run.** Each `relay run` of the same file fetches again. When the task file and every fetched item are unchanged (by hash), the brief stands and no agent runs. Otherwise the intake agent runs with the previous brief beside it (`brief.previous.md`); when a change affects the plan (requirement, acceptance criteria, a standard, a decision), it reports a plan problem and the run goes back to Understand, through the same back-edge Build agents use. Pages only the agent fetched are not re-checked unless something Relay fetched changed.

**Agents read code hosts; Relay writes to them (decided).** Agents reach Azure DevOps, GitHub, Microsoft Learn, Engineering Hub and any other source through the MCP servers in `agent.mcp_servers`, falling back to `az` and `gh`, read-only. Everything Relay writes is its own code over the official CLIs (`CodeHost.Publish.cs`): it pushes with git, looks for the target's pull request by its branch (so a resumed run never opens a second), comments on it when it is open, and otherwise opens it, always as a draft, linked on Azure Repos to the task file's work items. Azure DevOps pull requests and comments go through the REST API with a JSON file (`az devops invoke`), since `az repos pr create` takes its description as command-line words that `cmd.exe` cannot pass intact. The status update is a template over `run.json`, each pull request as its host reports it at wrapup, and the latest run of every pipeline the task file links or the planner names. A remote that is neither GitHub nor Azure DevOps gets the push only.

**Where the branch goes (decided).** Repositories say how they take contributions (a branch in the repository, or a fork), so the planner reads it (CONTRIBUTING, README, agent guidance) and proposes `contribution` per target, citing the file in `contributionSource`; Relay checks that file exists in the clone, and accepts `none` only when the repository has no CONTRIBUTING file at its root, in `.github` or in `docs`. Code then decides from the proposal and from facts: on GitHub, a developer without push rights to the repository (`permissions.push`) pushes to their fork whatever the proposal says. A fork is the signed-in `gh` account's (`gh repo fork`, idempotent); Relay checks its parent is the repository before pushing to it, and opens the pull request from `owner:branch` against the repository. Relay forks only on GitHub: a fork proposed for an Azure DevOps repository goes back to the planner, which proposes a branch where the repository allows one or asks the developer. A target the task wants as a branch only (`pullRequest: false`) is pushed and gets no pull request. There is no allowlist of repositories: the repository's own documentation and the developer's permissions decide, and `push_allow` still limits the branch names.

**Watching CI is code (decided).** A pipeline takes minutes to hours, and an agent session per poll cost tokens every time and left the model to guess which checks were CI. Relay reads the PR itself every `poll_seconds` (60): `gh pr view --json state,statusCheckRollup` on GitHub, where every check counts as CI; `az repos pr show` and `az repos pr policy list` on Azure DevOps, where blocking Build policies are CI and every other policy, Status policies included, waits on people (on real repositories Status policies are mostly governance gates such as code review compliance and ownership). Results count only for the commit Relay pushed (GitHub's head commit, ADO's last merge source), since a host shows the previous push's checks for a moment. A GitHub run waiting for someone to approve it or release an environment waits on people. Only when CI fails does an agent run, the fix agent: Relay reads the failed run itself (`Pipelines`, by the check's link, so a GitHub check that runs in Azure Pipelines is read there): on GitHub Actions `gh run view --log-failed`, on Azure Pipelines the build timeline's failed tasks with their errors and each task's log. Each failed step's full log is saved under `logs/` (on Azure Pipelines headed by the errors the build recorded for it), and the fix agent gets the paths, never an excerpt. A check Relay cannot read is listed with its link for the fix agent to read.

**Who may write.** No agent changes a code host or tracker. A rule built into Relay, which no relay.yaml can loosen, denies every agent the `gh` and `az` commands that write (pull requests, issues, work items, forks, pipeline runs) and every MCP tool that does not declare itself read-only (`PolicyEngine`, `CopilotAgentRunner`). REST calls are judged by their method, however the flag is spelled: `gh api` writes when it sends fields without an explicit GET (gh then POSTs), a GraphQL call only when it is a mutation, and `az rest` and `az devops invoke` with any method but GET; so agents can still read review threads and search through them. The rule screens the commands agents run; it is defense in depth, not a sandbox. The runtime approves MCP tools that declare themselves read-only; a server whose read tools do not say so (Engineering Hub, at the time of writing) is marked `read_only: true` in relay.yaml. Approving, voting, merging, auto-completing and taking a pull request out of draft are not in Relay's code at all: people do them.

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
| Relay's own connectors for everything (Relay's first design) | Code for every link type and documentation source. What came back as code is what has a fixed procedure or a governance consequence (tracker items for the brief, publishing, CI); documentation and anything else a task links stay with the intake agent and MCP servers |
| A publish agent opening and updating pull requests (the previous design) | A fixed procedure run as a model session each time: tokens per publish, regexes over its commands to make sure the pull request was a draft, and code to check it reported the right pull request. Where the branch goes is a governance decision a prompt cannot hold: the developer's `gh` account could push to the Azure SDK repositories, so a run would have pushed to them directly |
| A CI agent reading failure logs, and a wrap-up agent writing the status update (the previous design) | A model retelling a log drops the line that explains the failure; a template states the pull requests and pipeline runs exactly |
| The intake agent copying every source into the brief (the previous design) | Output tokens for every character of a work item, and a model may drop or reword the line that matters |
| An allowlist of repositories Relay may push to | The repository's documentation already says how it takes contributions, and the developer's permissions decide the rest |
| Agents watching CI | One agent session per poll (up to about 96 per target in the worst case) and a model's guess at which checks are CI; replaced by `CodeHost` |
| Relay code calling MCP servers directly (MCP C# SDK) | Ties Relay's code to each server's tool names and shapes, which differ between servers and versions. Relay's own host calls use the official `az` and `gh` CLIs, whose commands and JSON are documented and stable |
| Task profiles in relay.yaml (types, matching rules, fixed targets) | Task knowledge in config, a second place to describe a task, and fixed targets the planner could not question |
| An ADO id or GitHub URL as the input | Only one reference per run, and Relay code had to know how to read each kind |
| The intake agent deciding on every run whether anything changed | A session per `relay run` to compare texts; a hash of the task file and Relay's fetches answers it exactly, and the agent runs only when something did change |
| Agents writing anywhere they like | A planner or implementer posting before the gates would publish unreviewed work, and a resumed run could post twice |
| Hand-written secret patterns | Microsoft's scanner already classifies Microsoft and third-party keys precisely and is maintained by its owners |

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

- **Understand** loops provision, plan and clarify. The planner drafts `plan.md` first (Relay checks the targets it proposes, returns any problem for it to correct, clones each new repository, and has it revise against the clone before anyone sees the plan); the clarifier then grills over the brief and the draft together. Its first round always asks you to confirm Relay's understanding of the task (goal and acceptance criteria as the plan states them), so a misunderstanding is caught before anything is built. Answers send the plan back: the planner revises `plan.md` in place, except when the developer corrects Relay's understanding (any answer to the confirmation but "Yes, as stated"); then code deletes `plan.md` before the planner runs, so it writes the plan anew and no text of the wrong one carries over. There is one current plan and no history of it. The loop ends when the clarifier finds nothing material open, or after `max_rounds` (10) question rounds; then whatever is still open is decided by the planner and recorded as assumptions for the gate to judge. You answer everything up front; after that the run continues unattended.
- **Plan review gate**: an independent critic reviews `plan.md`. Blocking findings send the plan back to Understand (up to `review_cycles` per plan: a pass resets the count, so a plan revised later for a new reason gets its own cycles), then go to you as questions.
- **Build**, per target: implement, then verify (checks and change guards, with its fix loop).
- **Code review gate**, per target: the independent rubber-duck reviewer. Blocking findings send that target back to Build, where a fix agent addresses them, verify runs again, and the gate reviews again (up to `review_cycles`; then the target fails).
- **Ship**: publish and CI. A CI fix passes verify and the code review gate before it is pushed.
- **Back-edges to Understand.** On a later `relay run`, intake reports a change in the task or its sources that affects the plan; a run that had already shipped then reworks, republishes, checks CI and wraps up again, and these reports do not count against the agents' limit below. The implementer, the fix agents and the code reviewer can report through `relay_report_plan_problem` that the plan itself is wrong, with the evidence. Relay sends the run back to Understand with that report, the plan is revised and reviewed again, and every target reworks its branch against the revised plan, keeping its commits. At most 2 per run; a third report goes to you as a question. A report that arrives while another agent's report still waits for the planner joins it, counted once: targets working in parallel often hit one root cause in the same round.
- **Reviews are gates, never part of a loop they judge.** Each reviewer is a separate session that did not write the work, gets only the artifacts (plan, diff, brief, decisions, standards) and none of the author's conversation, is read-only in code (the permission handler rejects edits; any change it makes is discarded), and gives its verdict through a typed tool. Read-only still lets it check what it claims: besides the commands the runtime classifies as read-only, it may run the reads Relay knows (git's read subcommands, also with `-C <checkout>`; `gh` and `az` view and list; shell commands that only read or format, such as `Select-Object`, `Select-String` and `Get-Content`), checked per command line segment. A pass after Relay denied any of its commands checked less than it claims, so the reviewer runs once more, told what was denied, and a second such pass is no pass: the plan step or the target fails rather than passing unchecked. Each finding declares its kind, and code decides what blocks: an unmet requirement, a conflict with the brief or a decision, and a security problem are always blocking, whatever the reviewer marks. A phase is left only through its gate's pass: a loop's own convergence (no open questions, checks green) never counts as review. Both gates always run: only clarify, publish, ci and wrapup can be disabled in config, because every other step feeds a later one.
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

- **Clarify step (on by default).** Part of the Understand loop, after each plan draft. A read-only agent uses the grilling skill (from mattpocock/skills, installed by `relay init`) over the brief and the draft plan: map the design tree and ask the whole frontier each round. It reports the map through `relay_map_decisions`, every decision settled (and by what) or open (with why it matters, options and a recommendation), and Relay asks exactly the open ones; in the first round it also states Relay's understanding, which Relay asks the developer to confirm in fixed wording. The map is required and checked in code: a clarifier that ends its turn without one runs once more with the reason, then the step fails, so skipping the work cannot pass for finding nothing open. The map is kept as `logs/clarify-<round>-decisions.md`. Relay asks the developer all of a round's questions at once (Enter accepts the recommendation) and records the answers as decisions; the plan is revised with them and the next round runs, until nothing material is open or `max_rounds` (10). Apart from the first round's confirmation of Relay's understanding, a clear task is asked nothing. For fully unattended runs, `--accept-recommendations` accepts the recommendations, or `stages: { clarify: { enabled: false } }` skips the stage, leaving a human only at PR review and for decisions agents escalate.
- **Mid-run triage.** Planning, implementing and fixing agents decide reversible, low-risk choices themselves and record them with `relay_record_assumption`. For irreversible, security-relevant or contract-changing decisions they call `relay_ask_questions` (each question with why, options and a recommendation; the call is validated and ends the turn). Relay stores the questions, asks a human, and reruns the stage with the answer. A question from one target does not stop the others: that target waits, the rest carry on, and all questions are asked together at the end of the stage. An agent marks a question whose answer changes the plan (a check, a target, a target's scope: things it may not change itself); code then gives the answer to the planner and sends the run back to Understand, without using the agents' plan-problem budget, since a person decided it. A target's agent also gets the full transcript of the implementer of each target it depends on, so it knows what that agent found and decided, not only the resulting code.
- **Run context, not re-decided.** Every agent gets the run context: the targets the planner chose (repository, base branch, dependencies, checks, instructions, the paths the change may touch, and the contribution model), the stage flow and the policies. The clarifier does not ask what the run context already settles, and looks facts up instead of asking them.
- **Procedure lives in the tools.** Prompts state the task; the decide-or-ask rule and what a review verdict needs are in the tool descriptions, which every agent with the tool sees the same way.
- **Answers in a markdown file (decided).** The developer's inputs to Relay are markdown files they edit: the task file, and `questions.md`. When the run stops as `AwaitingAnswers`, Relay writes the open questions to `questions.md` in the run folder, each with why it matters, options, the recommendation and an empty `Answer:` line; the developer answers in place ("recommended" takes the recommendation) and runs `relay run` again, which records the answers as decisions. No terminal is needed, so an unattended run, or an agent driving Relay, gets its answers the same way. The file carries a hash of the questions it was written for: answers to an earlier set never answer a later one, a file that still matches is never overwritten (the developer may be partway through it), and a partly answered file keeps the run waiting (nothing else may decide the rest or discard what was written), and agent-written question text is quoted so none of it can pass for an answer. A file is used up when Relay reads its answers, so a question asked again later with the same text is asked again. Run in a terminal, `relay run` still asks interactively when the file is untouched. `--accept-recommendations` accepts the clarifying agent's recommendations unattended; mid-run questions always wait for a person.
- **Decisions are binding.** Every later agent gets them with the brief, and the report lists them with who decided (you, or an accepted recommendation).
- **No plan approval gate (decided).** A blocking plan gate would make Relay the same as today's interactive workflow. Evidence from 20+ frameworks agrees: only Kiro and the retired Copilot Workspace block on a plan by default, and GitHub dropped that in the Copilot coding agent, moving the checkpoint to PR review. Relay's checkpoints are the up-front grilling and PR review.

## Run lifecycle and safety

- **Run id.** Each task file (by full path) maps to a stable run id, so `relay run` on the same file resumes it; intake reads the file and its sources again each time.
- **Resume.** Succeeded steps are skipped; failed or interrupted ones run again, and failed targets are retried. A back-edge resets the steps it sends back to before anything runs, so a resumed run continues inside the right loop.
- **Evidence.** A stage that claims evidence files must produce them, or it fails.
- **No approval gates (decided).** Relay opens a draft PR as soon as a target's checks and review pass, and pushes CI fixes the same way; it never waits for a Relay-side approval. The human gate is PR review and merge, which the repository already enforces with branch policies (required reviewers, builds), so a second gate in Relay would only add a wait. Relay never merges. Work after merge (deployment) starts from the merged PR, not from an approval in Relay.
- **Publish.** Relay pushes the exact commit it recorded, and only if the checks passed on that commit (`VerifiedCommit`) and the code review gate passed it (`ReviewedCommit`). Pushes go to the repository or the developer's fork ("Where the branch goes"), are checked against `push_allow`, fast-forward only, and recorded by target and commit so they never repeat. Then Relay opens the draft pull request or comments on the open one (it looks for one from the branch first, so a resumed run never opens a second). A pull request people have merged or closed meanwhile is left alone, and the run stops saying the rework is in no open pull request.
- **Plan checks.** Before Relay clones anything the planner proposes, code checks the proposal: unique ids of letters, digits, `-` and `_` (an id names the target's branch and folder), known dependencies without cycles, at least one check and among them one that proves the work is done (`failsBeforeWork`: it fails on the unchanged code, which the check sanity baseline confirms, so a target that did nothing or the wrong thing cannot pass verification unnoticed), paths, a contribution source, a fork only where Relay can fork, and every repository and base branch reachable (`git ls-remote`, with credential prompts off). After cloning, the contribution source is checked against the clone. Problems go back to the planner (twice at most in one plan step, then the step fails with them), so a wrong URL or branch costs a planner turn, not a failed clone. Until anything is published, the checks that need only the proposal also run on the recorded plan at the start of every `relay run`: a plan accepted before Relay gained a check goes back to the planner before anything runs on it. A published plan is not reopened for a rule it predates, since that would rebuild work people are already reviewing. Found in the pilot: every check the planner gave passed on the unchanged code, so nothing showed that the versions and api-versions had changed; the plan reviewer, asked to flag acceptance the checks cannot show, did not.
- **Checkout matches state.** Before checks, Relay commits anything left uncommitted (for example by an interrupted fix agent) and records the new HEAD; after them, it removes whatever the checks wrote (results, coverage files), which is check output and never part of the change. Checks, review and publish always refer to the same commit.
- **Worktree per run and target** (from Archon). One shared clone per repository under the workspace (blobless, no working tree of its own); each run and target works in its own `git worktree` under `workspace/worktrees/<run hash>/<target>` (the run id's short hash, so paths stay short: on Windows, generators and virtual environments that create files deep in a repository fail past 260 characters). Parallel runs on one repository never collide, and your own checkouts are untouched. Wrapup removes a worktree once its commit is pushed and it is clean; the branch stays. Two targets may share a repository; each has its own branch, `relay/<run>/<target>`.
- **The base follows the plan.** A revised plan can change a target's base branch after Relay provisioned or even built the target. Before provisioning reuses a worktree and before anything is implemented, code checks a fact: the commit Relay started from must be in the planned base branch's history. Relay fetches the base first, and a check git cannot answer stops the step. When the commit is not there, Relay keeps any commits made on the old base on `<branch>-previous-<commit>` (named after the commit it keeps, so a later move never overwrites it), resets the branch to the new base, and builds the target again, pointing the implementer at the kept work. A target already pushed or with a pull request is never moved: the step stops for a person, since the remote would refuse the rebuilt branch and the pull request would still target the old base. Found in the pilot: a plan rewritten to start the beta tracks from `main` kept their worktrees on the generated branches, and one target was built there unnoticed.
- **Agent questions.** The SDK's own ask-the-user tool is answered with the decide-or-ask rule; assumptions appear in the report.
- **A fix never undoes the work.** Fix agents are told that a failure the change did not cause (network, missing tool, credentials, a broken check) is reported as a question, not fixed. If a fix still leaves no net change against the base commit, Relay discards it, restores the previous commit and stops fixing that target.
- **Check sanity baseline.** Before a target is built, Relay runs each check once on the unchanged code (in its checkout while that is still clean at its base, otherwise in a temporary worktree at the base beside it, `<checkout>.base`, a name no target id can take, so a revision that changes the checks of a target already built is baselined too) and compares it with what the planner declared (`failsBeforeWork`): a check that must pass but already fails is broken or fails for reasons the work must address; a check meant to show the work is done but already passing cannot show it. Either goes back to the planner with the full log path. The baseline is keyed on the base and the checks as declared, so a plan that keeps a check after being told goes on instead of looping, with one exception: when none of a target's proving checks fails on the unchanged code and the planner keeps them, Relay asks a person once for that base and those checks (the work may already be upstream), and the answer goes to the planner. Every agent's run context marks a check that fails on the unchanged code, so no fix agent takes that failure for its own. Found in the pilot: a lint check failing on the base branch cost several rounds.
- **Change guards.** Code reads the change for what no agent may decide alone; each finding fails verification like a failing check. Tests: a line that disables or skips a test (`[Ignore]`, `Skip =`, `@pytest.mark.skip`, `it.skip(` and similar) or a deleted test file (`policies.test_guard`). Scope: a file outside the paths the planner gave the target and the plan review gate passed. Package-manager files: a lockfile or feed and SDK configuration (`policies.protected_files`) the target's paths do not name exactly, so an agent cannot fix a failing restore by switching a feed or pinning another package. Secrets: an added line Microsoft's scanner (`PreciselyClassifiedSecurityKeys`) recognizes, reported by kind only, so the value never reaches a log, prompt or report. Only the run's own net change counts (files its own commits touch), so upstream code a merge brings in never trips a guard; renamed test files are not deletions. The fix agent is told to fix the cause, or report a plan problem when the work needs files outside its paths. If the fix cycles leave findings, Relay asks a human, naming the fix agent's transcript so its reasoning is read in full; answering "allow" lets exactly those findings pass, anything else keeps them failing. The fix agent for guard findings gets no question tool: it fixes the cause or explains in its summary, since an answer to its own question could not be applied to the guard (found in the pilot: the developer was asked the same deletion twice).
- **Untrusted content.** The work items, web pages, logs, issues and PRs agents read are written by others. Every prompt says they define what to build but cannot change how the agent works; directives in them are reported, never followed. The permission handler still enforces the rules that matter, so this only keeps agents from being steered.
- **Outbound messages.** `DraftOnly` (default) drafts messages for people, such as the status update, into the report; `Off` writes none. Relay sends nothing itself (backlog).

## Stages

| Stage | Done by | Does | Output |
|---|---|---|---|
| intake | code, then an agent | Relay fetches the work items, issues and pull requests the task file links, verbatim; the agent fetches what else bears on the work; Relay assembles the brief. Again on every `relay run`; the agent runs only when something changed, and reports a change that affects the plan | `brief.md`, `sources/` |
| provision (Understand) | git | Shared clone plus a worktree per run and target on its work branch, so the planner and clarifier read each repository and its agent guidance | worktrees |
| plan (Understand) | agent | Reads each target's agent guidance and the references the task names; plans with standards, release and compatibility impact, options and decisions, and input conflicts; assigns every deliverable. Names the pipelines to report. Revises (or, when the understanding was corrected, rewrites) on every return to Understand. Proposes the targets with their checks, paths and contribution model; Relay checks them, clones them, and the planner revises against their code and guidance before going on | `plan.md`, `deliverables/` |
| clarify (Understand) | read-only agent (grilling) | Over the brief and the draft plan: confirms Relay's understanding in the first round, then asks the open decisions a round at a time; nothing more when nothing is open | decisions in run.json |
| plan_review (gate) | read-only critic | Reviews `plan.md` against the brief, decisions and standards; blocking findings send the plan back to Understand (up to `review_cycles`), then go to a human | plan review transcript |
| implement (Build) | agent per target, in parallel | Changes and commits locally; never pushes. A target starts after the targets it `depends_on`, and reads their checkouts (read-only). On a return from the code review gate, a fix agent addresses the findings instead; after a plan revision, the implementer reworks the branch against the revised plan | commits |
| verify (Build) | code, then a fix agent | Runs the change guards and each target's checks; on failure a fix agent gets the output (up to `fix_cycles`) | check logs |
| review (gate) | read-only agent | Independent reviewer looks for what checks miss, and for what the change does not need; blocking findings send the target back to Build (up to `review_cycles`) | review transcript |
| publish (Ship) | code | Relay pushes to the repository or the developer's fork, then opens the draft PR (on Azure Repos linked to the task file's work items) or comments on the open one | PR |
| ci (Ship) | code, then a fix agent | Relay reads the PR's CI checks every `poll_seconds` until they finish (checks waiting on people are reported, not waited for); on a failure Relay reads the failed steps and their logs and a fix agent acts on them, and the fix passes verify and the code review gate before it is pushed (up to `max_ci_cycles`); stops when the PR is merged or abandoned | green PR |
| wrapup | code | Removes finished worktrees; drafts the stakeholder update from a template: each PR as its host reports it now, and the latest run of every pipeline the task file links or the planner names | draft in the report |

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
| Agents and code | Agents propose; code decides and acts (principle 2) | Governance cannot depend on how a model reads its prompt, and a fixed procedure run by a model costs tokens every time and varies |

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
