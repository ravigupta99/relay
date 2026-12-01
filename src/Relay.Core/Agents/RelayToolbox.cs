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
    public const string ReportPullRequestName = "relay_report_pull_request";

    public static string Shell => OperatingSystem.IsWindows() ? "PowerShell 7 (pwsh -NoProfile -Command <command>)" : "bash -lc <command>";

    private readonly Lock _gate = new();
    private readonly List<Question> _questions = [];
    private readonly List<string> _assumptions = [];
    private readonly List<TargetDefinition> _targets = [];
    private ReviewVerdict? _verdict;
    private string? _planProblem;
    private PullRequestReport? _pullRequest;

    public IReadOnlyList<Question> Questions { get { lock (_gate) { return [.. _questions]; } } }
    public IReadOnlyList<string> Assumptions { get { lock (_gate) { return [.. _assumptions]; } } }
    public IReadOnlyList<TargetDefinition> Targets { get { lock (_gate) { return [.. _targets]; } } }
    public ReviewVerdict? Verdict { get { lock (_gate) { return _verdict; } } }
    public string? PlanProblem { get { lock (_gate) { return _planProblem; } } }
    public PullRequestReport? PullRequest { get { lock (_gate) { return _pullRequest; } } }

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
                change outside the task's scope. Style and naming are not findings. pass is true only when nothing is blocking.
                """));
        }

        if (tools.HasFlag(AgentTools.ProposeTargets))
        {
            result.Add(Define(ProposeTargets, ProposeTargetsName, terminal: false, $"""
                Name the repositories (targets) this work needs. Relay clones each one, gives it its own branch, worktree
                and agent, runs its checks, has it reviewed, and opens a draft pull request for people to review. Relay
                runs each check command as-is with {Shell} in the target checkout, so write it for that shell. Prefer the
                repository's own build and test commands; for criteria tests cannot cover, write a short deterministic check.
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

        if (tools.HasFlag(AgentTools.ReportPullRequest))
        {
            result.Add(Define(ReportPullRequest, ReportPullRequestName, terminal: true, """
                Report the target's pull request and its state, then end your turn. Relay records the URL, and for a CI
                result decides what happens next: waits and asks again while CI is pending, or gives a failure to a fix
                agent. For a failure, the details must let that agent fix it without looking again: each failed check,
                its failed steps, their error messages and the end of their logs.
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
                Text = q.Question.Trim(), Why = q.Why, Recommendation = q.Recommendation, Options = [.. q.Options ?? []],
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
                Findings = [.. list.Select(f => new ReviewFinding(f.Blocking, f.Location ?? "", f.Problem.Trim(), f.Fix))],
            };
        }

        return "Verdict recorded. End your turn now.";
    }

    private string ProposeTargets([Description("The targets, dependencies before the targets that need them.")] ProposedTarget[] targets)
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
                    TimeoutMinutes = c.TimeoutMinutes is > 0 ? c.TimeoutMinutes.Value : 30,
                })],
            }));
        }

        return $"Recorded {valid.Count} target(s).";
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

    private string ReportPullRequest(
        [Description("The pull request's web URL.")] string url,
        [Description("Its state.")] PullRequestStatus status,
        [Description("For CiFailed: each failed check with its failed steps, error messages and log tail. Otherwise: approvals, open threads and checks waiting on people.")] string details)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out _))
        {
            throw new ArgumentException("Give the pull request's full web URL.");
        }

        if (status == PullRequestStatus.CiFailed && string.IsNullOrWhiteSpace(details))
        {
            throw new ArgumentException("Give the failed checks, their failed steps, errors and log tails.");
        }

        lock (_gate) { _pullRequest = new PullRequestReport(url.Trim(), status, details?.Trim() ?? ""); }
        return "Reported. End your turn now.";
    }

    internal sealed record AskedQuestion(
        [property: Description("The decision needed, as one question.")] string Question,
        [property: Description("What changes depending on the answer.")] string? Why,
        [property: Description("The answer you recommend.")] string Recommendation,
        [property: Description("Short answer options, the recommendation first.")] string[]? Options = null);

    internal sealed record Finding(
        [property: Description("True when this must be fixed before a human reviews the change.")] bool Blocking,
        [property: Description("file:line, or the area when no single line applies.")] string? Location,
        [property: Description("What is wrong and why it matters.")] string Problem,
        [property: Description("The fix you suggest.")] string? Fix = null);

    internal sealed record ProposedTarget(
        [property: Description("Short name, for example 'api' or 'net'.")] string Id,
        [property: Description("Clone URL.")] string Repo,
        [property: Description("Branch to start from; the repository's default branch when omitted.")] string? BaseBranch = null,
        [property: Description("Target ids that must be done first.")] string[]? DependsOn = null,
        [property: Description("Commands that must exit 0 in the checkout before the work can be published.")] ProposedCheck[]? Checks = null,
        [property: Description("What the agent working this target must do.")] string? Instructions = null);

    internal sealed record ProposedCheck(
        [property: Description("Short name.")] string Name,
        [property: Description("Command line.")] string Command,
        [property: Description("Folder relative to the checkout.")] string? WorkingDirectory = null,
        [property: Description("Time limit in minutes (default 30).")] int? TimeoutMinutes = null);
}
