using System.Text.Json.Serialization;
using Relay.Core.Config;

namespace Relay.Core.Runs;

/// <summary>
/// Everything about one run, persisted as run.json after every step. It is both the resume state
/// and the record that report.md is rendered from; there is no other state file.
/// </summary>
public sealed class RunState
{
    public string RunId { get; set; } = "";

    /// <summary>Full path of the task file: the developer's markdown description of the work. One file is one run.</summary>
    public string TaskFile { get; set; } = "";

    /// <summary>The task file's first heading, or its file name.</summary>
    public string Title { get; set; } = "";

    /// <summary>
    /// brief.md as intake wrote it: the task file plus what intake fetched from the work items, pages and pipelines it
    /// references. Every agent gets it.
    /// </summary>
    public string? Brief { get; set; }

    /// <summary>What Relay fetched itself for the brief (work items, issues, pull requests the task file links), with hashes.</summary>
    public List<SourceRecord> Sources { get; set; } = [];

    /// <summary>Hash of the task file and every fetched source the accepted brief was made from; intake reruns its agent when it changes.</summary>
    public string? IntakeHash { get; set; }

    /// <summary>Azure DevOps work item links in the task file; Relay links the pull requests it opens to them.</summary>
    public List<string> WorkItems { get; set; } = [];

    /// <summary>Pipelines the planner named for the status update; it also reports those the task file links.</summary>
    public List<string> Pipelines { get; set; } = [];
    public RunStatus Status { get; set; } = RunStatus.Running;
    public string? Message { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>One entry per 'relay run' invocation, so resumes are visible.</summary>
    public List<Invocation> Invocations { get; set; } = [];
    public List<StageRecord> Stages { get; set; } = [];

    /// <summary>The repositories the planner chose (relay_propose_targets).</summary>
    public List<TargetDefinition> PlannedTargets { get; set; } = [];
    public List<TargetRecord> Targets { get; set; } = [];
    public List<HumanTouch> HumanTouches { get; set; } = [];

    /// <summary>The journal of writes outside the run folder and the checkouts (<see cref="Engine.OutboundWrites"/>).</summary>
    public List<WriteRecord> Writes { get; set; } = [];
    public List<string> Assumptions { get; set; } = [];

    /// <summary>
    /// Questions waiting for a human. A question about a target holds back only that target; one about the run as a
    /// whole (Target null) stops the run until it is answered.
    /// </summary>
    public List<Question> OpenQuestions { get; set; } = [];

    /// <summary>Questions given an id so far; the next one is Q{QuestionsAsked + 1}.</summary>
    public int QuestionsAsked { get; set; }

    /// <summary>Answered questions. Every later agent sees them with the brief.</summary>
    public List<Decision> Decisions { get; set; } = [];

    /// <summary>Clarifier passes so far, one per plan draft; the first asks the developer to confirm Relay's understanding.</summary>
    public int ClarifyRounds { get; set; }

    /// <summary>Clarifier passes that asked something; 'max_rounds' limits these.</summary>
    public int ClarifyQuestionRounds { get; set; }

    /// <summary>
    /// Why the plan must change before the run goes on: answers that affect it, plan review findings, or a Build agent's
    /// report that the plan is wrong. While any is pending the run is back in the Understand phase; the planner clears them.
    /// </summary>
    public List<string> PlanRevisions { get; set; } = [];

    /// <summary>
    /// Times the plan review gate sent the current plan back since it last passed; after 'review_cycles' its findings go
    /// to a human.
    /// </summary>
    public int PlanReviews { get; set; }

    /// <summary>Times a Build agent sent the run back to Understand; after two the next report goes to a human.</summary>
    public int PlanProblems { get; set; }

    /// <summary>Every agent call (unit) of the run, with what it spent; a resumed run never reuses an attempt number.</summary>
    public List<UnitRecord> Units { get; set; } = [];

    /// <summary>Messages for people, kept as drafts (shown in the report) unless policy allows sending.</summary>
    public Dictionary<string, string> Drafts { get; set; } = [];
    public UsageTotals Usage { get; set; } = new();

    public StageRecord GetOrAddStage(string id)
    {
        var record = Stages.FirstOrDefault(s => s.Id == id);
        if (record is null)
        {
            record = new StageRecord { Id = id };
            Stages.Add(record);
        }

        return record;
    }

    public TargetRecord GetOrAddTarget(string id)
    {
        var record = Targets.FirstOrDefault(t => t.Id == id);
        if (record is null)
        {
            record = new TargetRecord { Id = id };
            Targets.Add(record);
        }

        return record;
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<RunStatus>))]
public enum RunStatus
{
    Running,

    /// <summary>Stopped on request (--until or cancellation); the next run continues.</summary>
    Paused,

    /// <summary>Waiting for a human to answer the open questions; the next run asks them.</summary>
    AwaitingAnswers,
    Succeeded,
    Failed,
}

[JsonConverter(typeof(JsonStringEnumConverter<StepStatus>))]
public enum StepStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Skipped,
}

public sealed class Invocation
{
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public RunStatus? Outcome { get; set; }

    /// <summary>The machine and process of the invocation, to say who holds the run's lock while it runs.</summary>
    public string Machine { get; set; } = "";
    public int ProcessId { get; set; }
}

public sealed class StageRecord
{
    public string Id { get; set; } = "";
    public StepStatus Status { get; set; } = StepStatus.Pending;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public int Attempts { get; set; }
    public string? Summary { get; set; }
    public string? Error { get; set; }

    /// <summary>Files that prove the stage's work, relative to the run folder.</summary>
    public List<string> Evidence { get; set; } = [];
    public long AgentMilliseconds { get; set; }
}

public sealed class TargetRecord
{
    public string Id { get; set; } = "";
    public StepStatus Status { get; set; } = StepStatus.Pending;
    /// <summary>The shared clone of the repository; the target works in its own worktree (<see cref="Checkout"/>).</summary>
    public string? Source { get; set; }

    /// <summary>This run's worktree for the target.</summary>
    public string? Checkout { get; set; }
    public string? Branch { get; set; }

    /// <summary>HEAD when Relay started on the branch; the review covers BaseCommit..HeadCommit.</summary>
    public string? BaseCommit { get; set; }
    public string? HeadCommit { get; set; }

    /// <summary>Last commit the checks passed on. Publish requires it to equal HeadCommit.</summary>
    public string? VerifiedCommit { get; set; }

    /// <summary>Last commit the reviewer passed. Publish requires it to equal HeadCommit when review is configured.</summary>
    public string? ReviewedCommit { get; set; }
    public string? PullRequest { get; set; }

    /// <summary>The PR's state when Relay last read it: open, merged or closed, its CI checks, and what waits on people.</summary>
    public string? PullRequestState { get; set; }
    public string? Note { get; set; }

    /// <summary>Per-stage progress for this target (provision, implement, verify, review, publish, ci).</summary>
    public Dictionary<string, StepStatus> Steps { get; set; } = [];

    /// <summary>Blocking findings of the last failed review; the next reviewer must confirm each is resolved.</summary>
    public List<ReviewFinding> OpenFindings { get; set; } = [];

    /// <summary>The base commit and check commands the check sanity baseline last ran for (CheckBaseline).</summary>
    public string? BaselineKey { get; set; }

    /// <summary>Checks that failed on the unchanged code at that baseline, by name, with the path of their full output.</summary>
    public Dictionary<string, string> BaseFailures { get; set; } = [];

    /// <summary>True when a check declared to fail before the work did fail at that baseline, so the checks can show the work is done.</summary>
    public bool BaselineProves { get; set; }

    /// <summary>
    /// The branch holding work done on a base the revised plan no longer uses (ProvisionStage.MoveToPlannedBaseAsync),
    /// named &lt;branch&gt;-previous-&lt;commit&gt;; the implementer reads it and keeps what still applies. Null when there is none.
    /// </summary>
    public string? PreviousWork { get; set; }

    /// <summary>Times the code review gate sent this target back to Build; after 'review_cycles' the target fails.</summary>
    public int ReviewRounds { get; set; }
}

/// <summary>A reviewer's finding. Blocking findings must be fixed before a human reviews the change.</summary>
public sealed record ReviewFinding(bool Blocking, string Location, string Problem, string? Fix, FindingKind Kind = FindingKind.Other)
{
    public override string ToString() =>
        $"- [{(Blocking ? "blocking" : "minor")}, {Kind.ToString().ToLowerInvariant()}] {Location}: {Problem}" + (string.IsNullOrWhiteSpace(Fix) ? "" : $" Fix: {Fix}");
}

/// <summary>What a review finding is about. The reviewer classifies; code decides which kinds must block.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FindingKind>))]
public enum FindingKind
{
    /// <summary>A requirement or acceptance criterion the work does not meet. Always blocking.</summary>
    Requirement,

    /// <summary>The work contradicts the brief or a decision already made. Always blocking.</summary>
    Conflict,

    /// <summary>A security problem. Always blocking.</summary>
    Security,

    /// <summary>A governing standard (versioning, release type, compatibility, generated code) misread or ignored.</summary>
    Standard,

    /// <summary>A logic error or a missed edge case.</summary>
    Logic,

    /// <summary>A missing, weakened or skipped test, or acceptance the checks cannot show.</summary>
    Tests,

    /// <summary>Work outside the task's scope, or that nothing requires.</summary>
    Scope,

    Other,
}

/// <summary>A decision an agent needs from a human: what, why it matters, its recommendation, and the choices.</summary>
public sealed class Question
{
    /// <summary>Stable within the run (Q1, Q2, ...): questions.md matches answers to questions by it.</summary>
    public string Id { get; set; } = "";
    public string Stage { get; set; } = "";

    /// <summary>The target whose agent asked, or that Relay asks about; its question holds back only that target.</summary>
    public string? Target { get; set; }

    /// <summary>Set when Relay itself asks, so it can find the decision that answers this question.</summary>
    public string? Key { get; set; }

    /// <summary>The exact items the question is about (for example the test changes Relay asks to allow).</summary>
    public List<string> Items { get; set; } = [];
    public string Text { get; set; } = "";
    public string? Why { get; set; }
    public string? Recommendation { get; set; }
    public List<string> Options { get; set; } = [];

    /// <summary>
    /// The asking agent marked that an answer changes the plan (a check, a target, its scope): the answer goes to the
    /// planner as a revision, since the agent itself may not act on it.
    /// </summary>
    public bool ChangesPlan { get; set; }
}

public sealed class Decision
{
    public string Stage { get; set; } = "";

    /// <summary>The answered question's <see cref="Runs.Question.Key"/> and <see cref="Runs.Question.Items"/>.</summary>
    public string? Key { get; set; }
    public List<string> Items { get; set; } = [];
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";

    /// <summary>"human", or "recommendation" when accepted unattended (--accept-recommendations).</summary>
    public string By { get; set; } = "";
}

public sealed class HumanTouch
{
    public DateTimeOffset At { get; set; }

    /// <summary>requirement or answers.</summary>
    public string Kind { get; set; } = "";
    public string Detail { get; set; } = "";
    public double Minutes { get; set; }
}

/// <summary>A link from the task file that Relay fetched itself.</summary>
public sealed class SourceRecord
{
    public string Url { get; set; } = "";

    /// <summary>The fetched content, relative to the run folder (sources/...); null when the fetch failed.</summary>
    public string? File { get; set; }
    public string? Hash { get; set; }

    /// <summary>Why the fetch failed; the intake agent tries the link another way.</summary>
    public string? Error { get; set; }
}

/// <summary>One write outside the run folder and the checkouts, journaled by <see cref="Engine.OutboundWrites"/>.</summary>
public sealed class WriteRecord
{
    /// <summary>What the write is for, for example push:&lt;target&gt;:&lt;commit&gt;; a resumed run that comes to the same key reconciles it.</summary>
    public string Key { get; set; } = "";
    public WriteStatus Status { get; set; }

    /// <summary>When the status last changed.</summary>
    public DateTimeOffset At { get; set; }
    public string Detail { get; set; } = "";

    /// <summary>Why the outcome is unknown: the error of the attempt.</summary>
    public string? Error { get; set; }

    /// <summary>Times Relay made the write; a question about an unproven outcome is asked once per attempt.</summary>
    public int Attempts { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<WriteStatus>))]
public enum WriteStatus
{
    /// <summary>Journaled before Relay made it; still so after a crash during the write.</summary>
    Intended,

    /// <summary>The host confirmed it, or a read of the host showed it happened.</summary>
    Done,

    /// <summary>The attempt failed or timed out, so the host may or may not have done it.</summary>
    Unknown,
}

/// <summary>What the run spent across invocations, and the budget it ran under (Budget).</summary>
public sealed class UsageTotals
{
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }

    /// <summary>Cost by unit (for example "ai_credits"); amounts in different units are never added.</summary>
    public Dictionary<string, double> Cost { get; set; } = [];
    public long AgentMilliseconds { get; set; }

    /// <summary>The budget of the latest invocation, recorded so the report can show what was spent of it.</summary>
    public double MaxAgentMinutes { get; set; }
    public CostBudget? MaxCost { get; set; }
}

/// <summary>One agent call: which step and target (the label), its attempt number, and what it spent.</summary>
public sealed class UnitRecord
{
    public string Label { get; set; } = "";
    public int Attempt { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public long AgentMilliseconds { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public double Cost { get; set; }
    public string CostUnit { get; set; } = "";
}
