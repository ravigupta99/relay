using Relay.Core.Runs;

namespace Relay.Core.Agents;

/// <summary>
/// Typed tools Relay gives an agent, so what the agent reports back (questions, assumptions, a verdict, targets) arrives
/// as validated data in <see cref="AgentResult"/> instead of text Relay has to parse.
/// </summary>
[Flags]
public enum AgentTools
{
    None = 0,

    /// <summary>relay_ask_questions: stop and ask a human; ends the agent's turn.</summary>
    AskQuestions = 1,

    /// <summary>relay_record_assumption: a choice the agent made instead of asking.</summary>
    RecordAssumption = 2,

    /// <summary>relay_review_verdict: the reviewer's findings and pass/fail; ends the agent's turn.</summary>
    ReviewVerdict = 4,

    /// <summary>relay_propose_targets: the repositories the work needs, chosen by the planner.</summary>
    ProposeTargets = 8,

    /// <summary>relay_report_plan_problem: the plan itself is wrong; ends the agent's turn and sends the run back to planning.</summary>
    ReportPlanProblem = 16,

    /// <summary>relay_report_pull_request: a target's PR and its state (publish and CI agents); ends the agent's turn.</summary>
    ReportPullRequest = 32,
}

public sealed class AgentRequest
{
    /// <summary>Label for logs and the report, for example "plan" or "implement:net".</summary>
    public required string Label { get; init; }
    public required string Prompt { get; init; }

    /// <summary>Folder the agent works in; a repository's own AGENTS.md and skills load from here.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Folders the agent may read and write besides its working folder (for example the run folder).</summary>
    public IReadOnlyList<string> AdditionalDirectories { get; init; } = [];

    /// <summary>Folders the agent may read but not edit (for example the checkouts of targets this one depends on).</summary>
    public IReadOnlyList<string> ReadOnlyDirectories { get; init; } = [];

    /// <summary>Relay tools this agent gets; asking questions and recording assumptions by default.</summary>
    public AgentTools Tools { get; init; } = AgentTools.AskQuestions | AgentTools.RecordAssumption;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>Extra skill folders for this task, such as the target repositories' own skills.</summary>
    public IReadOnlyList<string> SkillDirectories { get; init; } = [];

    /// <summary>The agent may read and run read-only commands but not edit files (used by the reviewer).</summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// The agent may change code hosts and trackers: MCP tools that are not read-only, and the commands in
    /// policies.external_write_commands. Only the publish agent, which runs after the checks and review passed.
    /// </summary>
    public bool ExternalWrites { get; init; }

    /// <summary>Where the agent's transcript (messages and tool calls) is written.</summary>
    public string? TranscriptFile { get; init; }
}

public sealed record AgentResult
{
    public bool Completed { get; init; }
    public string FinalMessage { get; init; } = "";
    public TimeSpan Duration { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public double AiCredits { get; init; }
    public IReadOnlyList<string> DeniedActions { get; init; } = [];
    public IReadOnlyList<string> Assumptions { get; init; } = [];

    /// <summary>Questions for a human (relay_ask_questions); Stage and Target are filled in by Relay.</summary>
    public IReadOnlyList<Question> Questions { get; init; } = [];

    /// <summary>The reviewer's verdict (relay_review_verdict); null when the agent gave none.</summary>
    public ReviewVerdict? Verdict { get; init; }

    /// <summary>Targets proposed by the planner (relay_propose_targets).</summary>
    public IReadOnlyList<TargetDefinition> ProposedTargets { get; init; } = [];

    /// <summary>Why the plan is wrong, with the evidence (relay_report_plan_problem); null when the agent reported none.</summary>
    public string? PlanProblem { get; init; }

    /// <summary>The target's PR and its state (relay_report_pull_request); null when the agent reported none.</summary>
    public PullRequestReport? PullRequest { get; init; }
    public string? Error { get; init; }
}

/// <summary>What the publish or CI agent reports about a target's pull request.</summary>
/// <param name="Details">For a failed CI run: each failed check with its failed steps, errors and log tail. Otherwise the PR's state.</param>
public sealed record PullRequestReport(string Url, PullRequestStatus Status, string Details);

public enum PullRequestStatus
{
    /// <summary>Publish opened the PR, or commented on the existing one.</summary>
    Updated,
    CiPending,

    /// <summary>Every CI check on the latest commit passed, or the PR has none.</summary>
    CiPassed,
    CiFailed,
    Merged,

    /// <summary>Closed or abandoned without merging.</summary>
    Closed,
}

public sealed class ReviewVerdict
{
    public bool Pass { get; init; }
    public IReadOnlyList<ReviewFinding> Findings { get; init; } = [];

    public override string ToString() => Findings.Count == 0
        ? (Pass ? "no findings" : "failed without findings")
        : string.Join("\n", Findings.Select(f => f.ToString()));
}

/// <summary>Runs one bounded agent task. The only seam between Relay and an agent harness (Copilot SDK today).</summary>
public interface IAgentRunner
{
    Task<AgentResult> RunAsync(AgentRequest request, CancellationToken cancellationToken = default);
}
