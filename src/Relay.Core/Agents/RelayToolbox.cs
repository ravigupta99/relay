using System.ComponentModel;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;
using Relay.Core.Runs;

namespace Relay.Core.Agents;

/// <summary>
/// The Relay tools of one agent session (<see cref="AgentTools"/>). Arguments are typed, so the model gets a schema and
/// Relay gets validated data instead of parsing text. Each tool's description carries its procedure (when to ask, what a
/// verdict needs), which keeps the prompts to the task itself.
/// </summary>
internal sealed class RelayToolbox
{
    public const string AskQuestionsName = "relay_ask_questions";
    public const string RecordAssumptionName = "relay_record_assumption";
    public const string ReviewVerdictName = "relay_review_verdict";
    public const string ProposeTargetsName = "relay_propose_targets";
    public const string ReportPlanProblemName = "relay_report_plan_problem";
    public const string MapDecisionsName = "relay_map_decisions";

    public static string Shell => OperatingSystem.IsWindows() ? "PowerShell 7 (pwsh -NoProfile -Command <command>)" : "bash -lc <command>";

    private readonly Lock _gate = new();
    private readonly List<Question> _questions = [];
    private readonly List<string> _assumptions = [];
    private readonly List<TargetDefinition> _targets = [];
    private ReviewVerdict? _verdict;
    private readonly List<string> _pipelines = [];
    private List<MappedDecision>? _decisionMap;
    private string? _understanding;
    private string? _planProblem;

    public IReadOnlyList<Question> Questions { get { lock (_gate) { return [.. _questions]; } } }
    public IReadOnlyList<string> Assumptions { get { lock (_gate) { return [.. _assumptions]; } } }
    public IReadOnlyList<TargetDefinition> Targets { get { lock (_gate) { return [.. _targets]; } } }
    public ReviewVerdict? Verdict { get { lock (_gate) { return _verdict; } } }
    public IReadOnlyList<string> Pipelines { get { lock (_gate) { return [.. _pipelines]; } } }
    public IReadOnlyList<MappedDecision>? DecisionMap { get { lock (_gate) { return _decisionMap is null ? null : [.. _decisionMap]; } } }
    public string? Understanding { get { lock (_gate) { return _understanding; } } }
    public string? PlanProblem { get { lock (_gate) { return _planProblem; } } }

    /// <summary>Adds an assumption that did not come through a tool (the SDK's own ask-the-user tool, answered unattended).</summary>
    public void AddAssumption(string text)
    {
        lock (_gate) { _assumptions.Add(text); }
    }

    public List<AIFunction> Create(AgentTools tools)
    {
        var result = new List<AIFunction>();
        if (tools.HasFlag(AgentTools.AskQuestions))
        {
            result.Add(Define(AskQuestions, AskQuestionsName, terminal: true, """
                Ask a human for decisions you must not make alone, then end your turn. Relay asks them all at once and runs
                you again with the answers as binding decisions. Ask only for decisions that are irreversible,
                security-relevant, change a contract (public API, schema, data or message format, config other teams
                use), or that the brief and run context leave genuinely open. Never ask for a fact you can look up
                (code, git history, documentation, read-only CLI calls), and never ask what the run context already
                settles. Put every open question in this one call, each with your recommendation.
                """));
        }

        if (tools.HasFlag(AgentTools.RecordAssumption))
        {
            result.Add(Define(RecordAssumption, RecordAssumptionName, terminal: false, """
                Record a reversible, low-risk choice you made yourself instead of asking (a default, an interpretation of
                an ambiguous detail, a scope boundary). Call it when you decide. Relay lists every assumption in the run
                report for a human to check.
                """));
        }

        if (tools.HasFlag(AgentTools.ReviewVerdict))
        {
            result.Add(Define(ReviewVerdictTool, ReviewVerdictName, terminal: true, """
                Give your review result and end your turn. List each finding once, most severe first. A finding is
                blocking when it must be fixed before a human reviews the change: an unmet requirement, a logic error, a
                missing edge case, a weakened or skipped test, a hand-edited generated file, a security problem, or a
                change outside the task's scope. Give each finding its kind: Requirement, Conflict (with the brief or a
                decision) and Security findings are always blocking. A claim you could not verify (a command was denied, a
                file could not be read) is a blocking finding, never a pass. Style and naming are not findings. pass is
                true only when nothing is blocking.
                """));
        }

        if (tools.HasFlag(AgentTools.ProposeTargets))
        {
            result.Add(Define(ProposeTargets, ProposeTargetsName, terminal: false, $"""
                Name the repositories (targets) this work needs, and the pipelines people need to see when Relay finishes.
                Relay clones each target, gives it its own branch, worktree and agent, runs its checks, has it reviewed,
                pushes it and opens a draft pull request for people to review. Relay runs each check command as-is with
                {Shell} in the target checkout, so write it for that shell. Prefer the repository's own build and test
                commands; for criteria tests cannot cover, write a short deterministic check. Every target needs at least
                one check that proves the work is done (failsBeforeWork: true): it fails on the unchanged code, which
                Relay confirms by running it there. Read how each repository
                takes contributions (CONTRIBUTING, README, its agent guidance) and set contribution and
                contributionSource from it. Relay checks every field before it clones and again against the checkout,
                and gives you anything wrong to correct.
                """));
        }

        if (tools.HasFlag(AgentTools.MapDecisions))
        {
            result.Add(Define(MapDecisions, MapDecisionsName, terminal: true, """
                Give your decision map and end your turn: every decision the task and the plan involve, each settled (and
                by what: the run context, the brief, a decision already made, or what you looked up, with its source) or
                open. Relay asks a human every open decision, all at once, and the plan is revised with the answers. A
                decision is open only when it changes the result and nothing settles it; a fact you can look up is never
                open. Give understanding when the prompt asks for it.
                """));
        }

        if (tools.HasFlag(AgentTools.ReportPlanProblem))
        {
            result.Add(Define(ReportPlanProblem, ReportPlanProblemName, terminal: true, """
                Report that the plan itself is wrong, then end your turn: following it would produce the wrong result
                (a requirement or standard it misreads, a repository or component it misses, an approach the code shows
                cannot work). Relay sends the run back to planning with your report, and the work is redone against the
                revised plan. Do not use it for problems you can fix within the plan, or for decisions a human must make
                (ask those). Give the evidence: files, lines, documentation, command output.
                """));
        }

        return result;
    }

    private static AIFunction Define(Delegate method, string name, bool terminal, string description) =>
        CopilotTool.DefineTool(method,
            new CopilotToolOptions { SkipPermission = true, IsTerminal = terminal, Defer = CopilotToolDefer.Never },
            new AIFunctionFactoryOptions { Name = name, Description = description.ReplaceLineEndings(" ") });

    private string AskQuestions([Description("Every open decision, in the order a human should answer them.")] AskedQuestion[] questions)
    {
        var valid = (questions ?? []).Where(q => !string.IsNullOrWhiteSpace(q.Question)).ToList();
        if (valid.Count == 0)
        {
            throw new ArgumentException("Give at least one question with its text. If nothing is open, do not call this tool.");
        }

        if (valid.FirstOrDefault(q => string.IsNullOrWhiteSpace(q.Recommendation)) is { } missing)
        {
            throw new ArgumentException($"Give a recommendation for: {missing.Question}");
        }

        lock (_gate)
        {
            _questions.AddRange(valid.Select(q => new Question
            {
                Text = q.Question.Trim(), Why = q.Why, Recommendation = q.Recommendation, Options = [.. q.Options ?? []], ChangesPlan = q.ChangesPlan ?? false,
            }));
        }

        return $"Recorded {valid.Count} question(s). Relay will ask a human and run you again with the answers. End your turn now.";
    }

    private string RecordAssumption(
        [Description("The choice you made, stated so a reader can check it.")] string assumption,
        [Description("Why this choice is safe to make without asking.")] string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(assumption))
        {
            throw new ArgumentException("State the assumption.");
        }

        lock (_gate) { _assumptions.Add(string.IsNullOrWhiteSpace(reason) ? assumption.Trim() : $"{assumption.Trim()} ({reason.Trim()})"); }
        return "Recorded.";
    }

    private string ReviewVerdictTool(
        [Description("True only when no finding is blocking.")] bool pass,
        [Description("Findings, most severe first; empty when there are none.")] Finding[]? findings = null)
    {
        var list = (findings ?? []).Where(f => !string.IsNullOrWhiteSpace(f.Problem)).ToList();
        if (list.FirstOrDefault(f => f.Kind is null) is { } unclassified)
        {
            throw new ArgumentException($"Give the kind of every finding: {unclassified.Problem}");
        }

        if (list.FirstOrDefault(f => !f.Blocking && f.Kind is FindingKind.Requirement or FindingKind.Conflict or FindingKind.Security) is { } minor)
        {
            throw new ArgumentException($"A {minor.Kind} finding is always blocking: {minor.Problem}");
        }

        var blocking = list.Where(f => f.Blocking).ToList();
        if (pass && blocking.Count > 0)
        {
            throw new ArgumentException($"pass is true but {blocking.Count} finding(s) are blocking. Set pass to false or mark them not blocking.");
        }

        if (!pass && blocking.Count == 0)
        {
            throw new ArgumentException("pass is false but no finding is blocking. Mark the finding that must be fixed as blocking, or pass.");
        }

        lock (_gate)
        {
            _verdict = new ReviewVerdict
            {
                Pass = pass,
                Findings = [.. list.Select(f => new ReviewFinding(f.Blocking, f.Location ?? "", f.Problem.Trim(), f.Fix, f.Kind!.Value))],
            };
        }

        return "Verdict recorded. End your turn now.";
    }

    private string ProposeTargets(
        [Description("The targets, dependencies before the targets that need them.")] ProposedTarget[] targets,
        [Description("Links to the pipelines, beyond each pull request's own CI, whose latest run people need to see when Relay finishes "
            + "(a release pipeline the work affects, for example); empty when there are none.")] string[]? pipelines = null)
    {
        var valid = (targets ?? []).Where(t => !string.IsNullOrWhiteSpace(t.Id) && !string.IsNullOrWhiteSpace(t.Repo)).ToList();
        if (valid.Count == 0)
        {
            throw new ArgumentException("Give at least one target with an id and a repo clone URL.");
        }

        lock (_gate)
        {
            _targets.Clear();
            _targets.AddRange(valid.Select(t => new TargetDefinition
            {
                Id = t.Id.Trim(),
                Repo = t.Repo.Trim(),
                BaseBranch = t.BaseBranch,
                DependsOn = [.. t.DependsOn ?? []],
                Instructions = t.Instructions,
                Checks = [.. (t.Checks ?? []).Where(c => !string.IsNullOrWhiteSpace(c.Command)).Select(c => new Check
                {
                    Name = string.IsNullOrWhiteSpace(c.Name) ? "check" : c.Name, Command = c.Command, WorkingDirectory = c.WorkingDirectory,
                    TimeoutMinutes = c.TimeoutMinutes is > 0 ? c.TimeoutMinutes.Value : 30, FailsBeforeWork = c.FailsBeforeWork ?? false,
                })],
                Contribution = t.Contribution,
                ContributionSource = t.ContributionSource?.Trim(),
                PullRequest = t.PullRequest ?? true,
                Paths = [.. (t.Paths ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim())],
            }));
            _pipelines.Clear();
            _pipelines.AddRange((pipelines ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));
        }

        return $"Recorded {valid.Count} target(s).";
    }

    private string MapDecisions(
        [Description("Every decision you mapped, settled and open, in the order a human should read them.")] DecisionEntry[] decisions,
        [Description("Only when the prompt asks for it: Relay's understanding of the task as the plan has it (goal and "
            + "acceptance criteria, in a few lines), which Relay asks the developer to confirm.")] string? understanding = null)
    {
        var valid = (decisions ?? []).Where(d => !string.IsNullOrWhiteSpace(d.Decision)).ToList();
        if (valid.Count == 0)
        {
            throw new ArgumentException("Map at least one decision. When the task leaves nothing open, list what you checked as settled, with what settles each.");
        }

        if (valid.FirstOrDefault(d => !d.Open && string.IsNullOrWhiteSpace(d.SettledBy)) is { } unsettled)
        {
            throw new ArgumentException($"Say what settles: {unsettled.Decision}");
        }

        if (valid.FirstOrDefault(d => d.Open && string.IsNullOrWhiteSpace(d.Recommendation)) is { } open)
        {
            throw new ArgumentException($"Give a recommendation for the open decision: {open.Decision}");
        }

        lock (_gate)
        {
            _decisionMap = [.. valid.Select(d => new MappedDecision(d.Decision.Trim(), d.Open, d.SettledBy?.Trim()))];
            _understanding = string.IsNullOrWhiteSpace(understanding) ? null : understanding.Trim();
            _questions.AddRange(valid.Where(d => d.Open).Select(d => new Question
            {
                Text = d.Decision.Trim(), Why = d.Why, Recommendation = d.Recommendation, Options = [.. d.Options ?? []],
            }));
        }

        return "Recorded. Relay asks the open decisions. End your turn now.";
    }

    private string ReportPlanProblem(
        [Description("What in the plan is wrong and what it should say instead.")] string problem,
        [Description("The evidence: files and lines, documentation, command output.")] string evidence)
    {
        if (string.IsNullOrWhiteSpace(problem) || string.IsNullOrWhiteSpace(evidence))
        {
            throw new ArgumentException("Give both the problem and the evidence for it.");
        }

        lock (_gate) { _planProblem = $"{problem.Trim()}\nEvidence: {evidence.Trim()}"; }
        return "Reported. Relay will revise the plan. End your turn now.";
    }

    internal sealed record AskedQuestion(
        [property: Description("The decision needed, as one question.")] string Question,
        [property: Description("What changes depending on the answer.")] string? Why,
        [property: Description("The answer you recommend.")] string Recommendation,
        [property: Description("Short answer options, the recommendation first.")] string[]? Options = null,
        [property: Description("True when an answer would change the plan (a check, a target, a target's scope), which you may not change yourself; "
            + "Relay then gives the answer to the planner.")] bool? ChangesPlan = null);

    internal sealed record Finding(
        [property: Description("True when this must be fixed before a human reviews the change.")] bool Blocking,
        [property: Description("What the finding is about: Requirement, Conflict (with the brief or a decision), Security, Standard, Logic, Tests, Scope or Other.")] FindingKind? Kind,
        [property: Description("file:line, or the area when no single line applies.")] string? Location,
        [property: Description("What is wrong and why it matters.")] string Problem,
        [property: Description("The fix you suggest.")] string? Fix = null);

    internal sealed record DecisionEntry(
        [property: Description("The decision, as one question.")] string Decision,
        [property: Description("True when nothing settles it and it changes the result: Relay asks a human.")] bool Open,
        [property: Description("Settled decisions: what settles it (run context, brief, a decision already made, or what you looked up, with its source).")] string? SettledBy = null,
        [property: Description("Open decisions: what changes depending on the answer.")] string? Why = null,
        [property: Description("Open decisions: the answer you recommend.")] string? Recommendation = null,
        [property: Description("Open decisions: short answer options, the recommendation first.")] string[]? Options = null);

    internal sealed record ProposedTarget(
        [property: Description("Short name of letters, digits, '-' and '_', for example 'api' or 'net-beta'.")] string Id,
        [property: Description("Clone URL.")] string Repo,
        [property: Description("How the repository's own documentation says to contribute: Branch (a branch in the repository) "
            + "or Fork (a branch in the developer's fork, pull request against the repository). Relay uses a fork anyway "
            + "when the developer cannot push to the repository. Azure DevOps repositories take Branch only.")] Contribution Contribution,
        [property: Description("Path in the checkout of the file that states the contribution model (for example CONTRIBUTING.md), "
            + "or 'none' when the repository documents none.")] string ContributionSource,
        [property: Description("Globs relative to the checkout for every file the change may touch (for example 'sdk/advisor/**'). "
            + "Name a lockfile or package-manager config (package-lock.json, nuget.config, global.json) exactly when the plan changes it.")] string[] Paths,
        [property: Description("Commands that must exit 0 in the checkout before the work can be published; at least one.")] ProposedCheck[] Checks,
        [property: Description("Branch to start from; the repository's default branch when omitted.")] string? BaseBranch = null,
        [property: Description("Target ids that must be done first.")] string[]? DependsOn = null,
        [property: Description("What the agent working this target must do.")] string? Instructions = null,
        [property: Description("False when the task asks for the branch only, with no pull request; true when omitted.")] bool? PullRequest = null);

    internal sealed record ProposedCheck(
        [property: Description("Short name.")] string Name,
        [property: Description("Command line.")] string Command,
        [property: Description("Folder relative to the checkout.")] string? WorkingDirectory = null,
        [property: Description("Time limit in minutes (default 30).")] int? TimeoutMinutes = null,
        [property: Description("True for a check that shows the work is done, so it fails before the work (a new test, a check for the changed line); "
            + "false (default) for one that must pass before and after (build, existing tests, lint). Relay runs every check on the unchanged code "
            + "and returns any that does not behave as declared.")] bool? FailsBeforeWork = null);
}
