# Relay

Relay is an autonomous SDLC engine for GitHub Copilot. Hand it a work item and it first asks you what is ambiguous, then plans, works each repository with an isolated Copilot agent in its own git worktree, verifies with real checks, has a second agent review the change, publishes a pull request after your approval, keeps CI green, and writes a report of everything it did. Humans answer, approve and merge. Azure DevOps and GitHub are both supported.

## Two commands

```text
relay init --workspace D:\repos --artifacts <folder for run reports> [--config <file>]
relay run  <ADO work item id | GitHub issue URL | file.md> [--profile NAME] [--until STAGE] [--approve STAGE] [--config <file>]
```

Running `relay run` again on the same work item resumes it: finished stages are skipped and nothing is pushed twice.

- `--approve publish` pre-approves publishing; otherwise Relay asks in the terminal.
- `--approve clarify` accepts the clarifying agent's recommended answers when nobody is at the terminal. Otherwise the run stops with the questions at the top of `report.md`, and the next `relay run` asks them.

## One config file

Relay ships its defaults in [config/defaults.yaml](config/defaults.yaml). You have one file, `relay.yaml` (`~/.relay/relay.yaml`, or `--config` / `RELAY_CONFIG`). `relay init` writes the three keys most people need:

```yaml
workspace: D:\repos\relay-workspace     # where repositories are cloned (local disk)
artifacts: C:\...\relay                  # where run folders go
copilot_home: C:\...\relay\copilot-home  # Relay's own Copilot profile, separate from yours
```

Any key from the defaults can be overridden in the same file. Task types (profiles) go there too; see [examples/profile.yaml](examples/profile.yaml). Without a profile, the planning agent picks the repositories and checks itself.

## What a run produces

```text
<artifacts>/runs/<run id>/
  report.md   what happened: open questions, status, time, tokens, stages, targets and PR state, decisions, drafts, assumptions
  run.json    the full state; resume reads it, the report is rendered from it
  plan.md     the agent's plan
  logs/       agent transcripts and command output
```

## Stages

`intake → clarify → plan → provision → implement → verify → review → publish (approval) → ci → wrapup`

Plain commands (git, the checks, and the Azure DevOps and GitHub connectors over `az` and `gh`) do everything that does not need judgment: work items, PRs, CI status and failure logs, pipeline runs. Agents only clarify, plan, implement, review and fix. Agents decide small, reversible choices themselves and record them; irreversible, security or contract decisions come to you. See [docs/DESIGN.md](docs/DESIGN.md) for how and why, and [docs/BACKLOG.md](docs/BACKLOG.md) for what is next.

## Build and test

```text
dotnet build
dotnet test
```

The tests run the full pipeline against a local git repository with a scripted agent, so they are offline and take seconds.
