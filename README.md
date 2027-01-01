# Relay

Relay is an autonomous SDLC engine for GitHub Copilot. Hand it a task file (markdown: what to do, with links to the work items, pages and pipelines that define it) and it reads what the file links to, asks you what is ambiguous, plans against the repositories themselves, works each repository with an isolated Copilot agent in its own git worktree, verifies with real checks, has a second agent review the change, opens a draft pull request, keeps CI green, and writes a report of everything it did. Humans answer questions, review the pull requests and merge them. Azure DevOps and GitHub are both supported.

## Install

Prerequisites, on your PATH: [.NET 10 SDK](https://dotnet.microsoft.com/download), git, [GitHub CLI](https://cli.github.com/) (`gh`, signed in), [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) (`az`, with the `azure-devops` extension for Azure DevOps work), PowerShell 7 (`pwsh`), and the [GitHub Copilot CLI](https://docs.github.com/copilot/how-tos/copilot-cli/set-up-copilot-cli/install-copilot-cli) (`copilot`, signed in).

```text
git clone https://github.com/ravigupta99/relay
cd relay
dotnet run --project src/Relay.Cli -- init
```

`relay init` checks the prerequisites, writes `.local/relay.yaml`, and installs the process skills Relay's agents use into Relay's own Copilot profile: the [Superpowers](https://github.com/obra/superpowers) plugin and the [grilling](https://github.com/mattpocock/skills) skill, listed under `agent:` in [config/defaults.yaml](config/defaults.yaml). Nothing third-party ships with Relay. Run `relay init` again at any time to update them to the latest upstream versions.

Relay keeps all its state in `.local/` inside this clone (git-ignored): `relay.yaml`, `workspace/` (repository clones and per-run worktrees), `runs/` (run reports) and `copilot-home/` (Relay's Copilot profile, separate from yours). This is deliberate: you run Relay from your clone, so everything it creates sits in one place next to the code rather than in another folder in your user profile, and deleting `.local/` removes it all. The same choice means `git clean -x` in this clone deletes Relay's worktrees, including unpublished work. Put the workspace on a larger disk with `--workspace DIR`; `--artifacts DIR` moves the run reports.

## Commands

```text
relay init [--workspace DIR] [--artifacts DIR] [--config FILE]
relay run  <task.md> [--until STAGE] [--accept-recommendations] [--config FILE]
```

Running `relay run` again on the same file resumes it: finished stages are skipped and nothing is pushed twice. Relay reads the file and what it links to again each time, and revises the plan when something that matters changed. See [examples/task.md](examples/task.md).

- Open the **Live dashboard** URL printed by `relay run` on the same machine to see the current stage, open questions, target dependencies, agent timeline and usage. The URL includes a private key for this invocation. The dashboard is read-only; answer questions in the terminal or `questions.md`. The listener stops when the command exits. Each resume prints a new URL.
- Relay opens a draft PR per repository once its checks and review pass, with no approval step in Relay: you review the PR, your team approves it, and branch policies gate the merge. The PR links are printed at the end and listed under **Next steps for you** at the top of `report.md`.
- `--accept-recommendations` accepts the clarifying agent's recommended answers when nobody is at the terminal. Otherwise the run stops and writes its questions to `questions.md` in the run folder: answer each in place, then `relay run` again (run in a terminal, it also asks them there).

## One config file

Relay ships its defaults in [config/defaults.yaml](config/defaults.yaml). You have one file, `relay.yaml` (`.local/relay.yaml`, or `--config` / `RELAY_CONFIG`); any key from the defaults can be overridden there. For example, to skip the clarifying questions for fully unattended runs:

```yaml
stages:
  clarify: { enabled: false }
```

Agents read work items, pull requests, pipelines and documentation through MCP servers you list there, falling back to `az` and `gh`; the planning agent picks the repositories and checks itself. For example:

```yaml
agent:
  mcp_servers:
    Microsoft-Docs: { url: https://learn.microsoft.com/api/mcp }
    ado: { command: npx, args: [-y, "@azure-devops/mcp@2.11.0", contoso, --authentication, azcli] }
    docs: { command: docs-mcp, args: [start], read_only: true }   # its read tools do not declare themselves read-only
```

Agents only read through these servers: no agent may change a code host or tracker. Relay itself pushes and opens or updates the draft pull request, after the checks and both reviews pass.

## What a run produces

```text
<artifacts>/runs/<run id>/
  report.md   what happened: open questions, status, time, tokens, stages, targets and PR state, decisions, drafts, assumptions
  report.html interactive dashboard for the last invocation, including previous attempts; opens offline in a browser
  run.json    the full state; resume reads it, the report is rendered from it
  run.lock    held by the one `relay run` driving the run; a second one exits saying which process holds it
  questions.md  while the run waits for you: its questions, each with an Answer: line to fill in
  brief.md    the task file plus what Relay and the intake agent fetched for it, as every agent sees it
  sources/    the work items, issues and pull requests the task file links, fetched verbatim by Relay
  plan.md     the agent's plan
  logs/       agent transcripts and command output
```

## Phases

```text
intake → Understand (provision, plan, clarify) → [plan review gate] → Build (implement, verify) → [code review gate] → Ship (publish, ci) → wrapup
```

Each phase loops until its gate passes. Relay drafts a plan against the repositories first, then asks you what the plan leaves open (starting with whether it understood the task at all); your answers revise the plan, and the loop repeats until nothing material is open. After that it runs unattended. The two gates are independent read-only reviewers whose findings send the work back; they always run. An agent that finds the plan itself is wrong sends the run back to planning (at most twice; then you decide).

Agents propose; code decides and acts. Agents do the work that needs judgment: understand the task and fetch what else it depends on, clarify, plan, implement, review and fix. Relay's own code does everything with a fixed procedure or a governance consequence: fetching the work items, issues and pull requests the task file links, checking the planner's proposal, git and the checks, the change guards (tests, planned paths, package-manager files, secrets), pushing (to your fork when the repository's documentation or your permissions call for it), opening or updating the draft pull request, watching CI and reading its failure logs, and the status update. Agents decide small, reversible choices themselves and record them; irreversible, security or contract decisions come to you. See [docs/DESIGN.md](docs/DESIGN.md) for how and why, and [docs/BACKLOG.md](docs/BACKLOG.md) for what is next.

## Build and test

```text
dotnet build
dotnet test
```

The first build downloads a pinned Apache ECharts distribution from Maven Central and verifies its SHA-256 before embedding the chart library and license notices. No Java or Node.js installation is needed. Tests run the pipeline against a local git repository with a scripted agent and exercise the dashboard over loopback.
