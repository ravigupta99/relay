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

    /// <summary>
    /// relay_map_decisions: the clarifier's decision map, every decision settled (and by what) or open; Relay asks the
    /// open ones and, in the first round, the confirmation of its understanding. Ends the agent's turn.
    /// </summary>
    MapDecisions = 32,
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

    /// <summary>Where the agent's transcript (messages and tool calls) is written.</summary>
    public string? TranscriptFile { get; init; }
}

public sealed record AgentResult
{
    public bool Completed { get; init; }
    public string FinalMessage { get; init; } = "";
    public IReadOnlyList<string> DeniedActions { get; init; } = [];
    public IReadOnlyList<string> Assumptions { get; init; } = [];

    /// <summary>Questions for a human (relay_ask_questions); Stage and Target are filled in by Relay.</summary>
    public IReadOnlyList<Question> Questions { get; init; } = [];

    /// <summary>The reviewer's verdict (relay_review_verdict); null when the agent gave none.</summary>
    public ReviewVerdict? Verdict { get; init; }

    /// <summary>Targets proposed by the planner (relay_propose_targets).</summary>
    public IReadOnlyList<TargetDefinition> ProposedTargets { get; init; } = [];

    /// <summary>Pipelines the planner wants reported when the run finishes (relay_propose_targets).</summary>
    public IReadOnlyList<string> ProposedPipelines { get; init; } = [];

    /// <summary>The clarifier's decision map (relay_map_decisions); null when the agent gave none.</summary>
    public IReadOnlyList<MappedDecision>? DecisionMap { get; init; }

    /// <summary>Relay's understanding of the task as the clarifier states it for confirmation (relay_map_decisions).</summary>
    public string? Understanding { get; init; }

    /// <summary>Why the plan is wrong, with the evidence (relay_report_plan_problem); null when the agent reported none.</summary>
    public string? PlanProblem { get; init; }
    public string? Error { get; init; }
}

/// <summary>A decision the clarifier mapped: open (asked) or settled, and then by what.</summary>
public sealed record MappedDecision(string Decision, bool Open, string? SettledBy)
{
    public override string ToString() => Open ? $"- [open] {Decision}" : $"- [settled: {SettledBy}] {Decision}";
}

public sealed class ReviewVerdict
{
    public bool Pass { get; init; }
    public IReadOnlyList<ReviewFinding> Findings { get; init; } = [];

    public override string ToString() => Findings.Count == 0
        ? (Pass ? "no findings" : "failed without findings")
        : string.Join("\n", Findings.Select(f => f.ToString()));
}

/// <summary>Usage an agent accrued since its last report; <see cref="Cost"/> is in the runner's <see cref="IAgentRunner.CostUnit"/>.</summary>
public sealed record AgentUsage(long InputTokens, long OutputTokens, double Cost);

/// <summary>Runs one bounded agent task. The only seam between Relay and an agent harness (Copilot SDK today).</summary>
public interface IAgentRunner
{
    /// <summary>The unit the harness reports cost in (for example "ai_credits"), known before anything runs.</summary>
    string CostUnit { get; }

    /// <summary>
    /// Runs the task. Usage goes to <paramref name="onUsage"/> as it accrues, not in the result, so what an agent spent is
    /// counted also when it fails or is cancelled, and the engine can stop it when the run's budget is spent.
    /// </summary>
    Task<AgentResult> RunAsync(AgentRequest request, Action<AgentUsage> onUsage, CancellationToken cancellationToken = default);
}
