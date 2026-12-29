# Contributing to Relay

Rules for everyone changing Relay, people and coding agents alike. Design: [docs/DESIGN.md](docs/DESIGN.md).
Backlog: [docs/BACKLOG.md](docs/BACKLOG.md).

## Relay is an engine, not a task

- Relay must work for any task. Task knowledge (repositories, branches, checks, standards, instructions) belongs in
  the user's task file and what it links to, never in engine code, prompts, defaults or `relay.yaml`.
- When a run goes wrong, fix the generic behavior that let it go wrong. Never fix the task's output by hand, and never
  add a rule that only one task needs.
- Keep everything in this repository public-safe: no names, ids, URLs or details of anyone's internal work items,
  repositories, products or teams. Examples use placeholders such as `contoso` and `octo-org`.

## Keep Relay small

- Every config key, CLI option, `run.json` field, stage and agent tool is surface someone must learn and Relay must
  keep working (docs/DESIGN.md, principle 11). A change that adds one names the workflow that needs it, and removes
  whatever it supersedes in the same change.
- Agents propose; code decides and acts (docs/DESIGN.md, principle 2). A step with a fixed procedure or a governance
  consequence (where a branch goes, what a guard allows, what Relay writes to a code host) is code, not a prompt.
  Every agent output that drives a decision arrives through a typed tool and is checked in code before Relay acts.
- Everything Relay writes outside the run folder and the checkouts (forks, pushes, pull requests, comments, tracker
  updates) goes through `Engine/OutboundWrites`, which journals and reconciles it. A new kind of write is added there,
  never beside it.
- Reuse what exists before writing code: the Copilot SDK, MCP servers, official CLIs and libraries, git. Relay's own
  host code calls the official `az` and `gh` CLIs and stays thin.
- Every backlog item says what it removes or replaces, not only what it adds.

## Agents get full evidence

- Never hand an agent a reduced form of evidence: no tails or heads of a log, no truncated text, no caps on a list
  (findings, files, steps), no samples, excerpts or summaries Relay writes for it (docs/DESIGN.md, principle 10).
  Give the whole artifact, or its path when it is too large to inline, and let the agent search it. The line that
  explains a failure is usually far from where a cut lands; tails were the most common reason agents misdiagnosed.
- Shortening is only for what people read (the report, PR text). A review of any change that touches a prompt, a
  tool result or a stage's output checks for cuts.

## Code quality

- Write code a maintainer would accept without comment: one responsibility per class, each type where a new
  contributor would look for it, no layers that only forward calls.
- Add a field, parameter, type or abstraction only when the behavior needs it now. Keep data structured; do not
  format data into strings and parse it back.
- Comment intent that the code cannot show; do not narrate what it does.
- Prefer the platform and framework over custom code.
- Relay has no released versions. Do not add backward-compatibility code (migration messages, legacy enum values,
  readers for old `relay.yaml` or `run.json` shapes, deprecated flags): break config, `run.json` and CLI contracts
  whenever that makes Relay better, and update the docs in the same change.

## Tests

- Tests run the real pipeline end to end (`tests/Relay.Core.Tests/EndToEndTests.cs`: real git, a local remote, a
  scripted agent and human). Add a focused case there for behavior you add or fix.
- Do not add unit tests that restate the implementation or test accessors, constants or framework behavior.

## Build and test

```powershell
dotnet build
dotnet test
```

Update docs/DESIGN.md and docs/BACKLOG.md in the same change when behavior or scope changes.
