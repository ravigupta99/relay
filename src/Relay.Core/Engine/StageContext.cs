using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Process;
using Relay.Core.Runs;

namespace Relay.Core.Engine;

/// <summary>Outcome of one stage. Evidence files must exist, or the engine fails the stage.</summary>
/// <param name="Pause">Set when the stage stopped for answers from a human; the stage runs again afterwards.</param>
/// <param name="SentBack">
/// Not a failure: a gate found something to redo, or an agent showed the plan is wrong, so the engine returns to an
/// earlier phase (docs/DESIGN.md, "Phases, gates and back-edges").
/// </param>
public sealed record StageResult(bool Succeeded, string Summary, IReadOnlyList<string> Evidence, RunStatus? Pause = null, bool SentBack = false)
{
    public static StageResult Ok(string summary, params string[] evidence) => new(true, summary, evidence);
    public static StageResult Fail(string summary, params string[] evidence) => new(false, summary, evidence);
    public static StageResult WaitForAnswers(string summary) => new(false, summary, [], RunStatus.AwaitingAnswers);
    public static StageResult SendBack(string summary, params string[] evidence) => new(false, summary, evidence, SentBack: true);
}

/// <summary>
/// One step of a phase. To add a stage: implement this, add it to BuiltInStages, put its id in its phase in Phases, and
/// give it an entry in config/defaults.yaml. Stages must be safe to re-run after a crash (check state before doing work again).
/// </summary>
public interface IStage
{
    /// <summary>Matches the stage id in config.</summary>
    string Id { get; }
    Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken);
}

/// <summary>The human in the loop: answers agents' questions. Console today.</summary>
public interface IHuman
{
    /// <summary>One answer per question, in order; null when nobody is there to answer.</summary>
    Task<IReadOnlyList<Decision>?> AnswerAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken);
}

/// <summary>Everything a stage needs for one run.</summary>
public sealed class StageContext
{
    public required RelayConfig Config { get; init; }
    public required RunState State { get; init; }
    public required RunStore Store { get; init; }
    public required string RunDirectory { get; init; }

    /// <summary>Local scratch folder for this invocation; deleted when it ends.</summary>
    public required string TempDirectory { get; init; }
    public required PolicyEngine Policy { get; init; }
    /// <summary>Runs agents within the run's budget; stages run agents only through <see cref="RunAgentAsync"/>.</summary>
    public required Budget Budget { get; init; }
    public required CommandRunner Commands { get; init; }

    /// <summary>The repositories the planner chose; empty until the plan step proposes them.</summary>
    public required IReadOnlyList<TargetDefinition> Targets { get; set; }

    /// <summary>The enabled stages of this run, in the order they run.</summary>
    public required IReadOnlyList<StageDefinition> Pipeline { get; init; }
    public required StageDefinition Stage { get; init; }
    public required Action<string> Log { get; init; }

    public string PlanFile => Path.Combine(RunDirectory, "plan.md");

    /// <summary>The task file plus what intake fetched for it; its text is <see cref="RunState.Brief"/>.</summary>
    public string BriefFile => Path.Combine(RunDirectory, "brief.md");

    /// <summary>What the intake agent found beyond Relay's own fetches; Relay appends it to the brief.</summary>
    public string IntakeNotesFile => Path.Combine(RunDirectory, "intake-notes.md");
    public string LogsDirectory => Path.Combine(RunDirectory, "logs");
    public TimeSpan AgentTimeout => TimeSpan.FromMinutes(Config.Limits.AgentTimeoutMinutes);

    /// <summary>The plan-problem tool, for the agents of steps that can send the run back to Understand.</summary>
    public AgentTools PlanProblemTool => Phases.CanReportPlanProblem(Stage.Id) ? AgentTools.ReportPlanProblem : AgentTools.None;

    /// <summary>Runs one agent call for this stage, counted against the run's budget (<see cref="Engine.Budget"/>).</summary>
    public Task<AgentResult> RunAgentAsync(AgentRequest request, CancellationToken cancellationToken) =>
        Budget.RunAsync(request, Stage.Id, cancellationToken);

    /// <summary>Saves run.json. Holds the state lock so parallel targets cannot change the state mid-write.</summary>
    public void Save()
    {
        lock (State)
        {
            Store.Save(State);
        }
    }

    /// <summary>The targets, dependencies first.</summary>
    public IReadOnlyList<TargetDefinition> ActiveTargets() => TopologicalOrder(Targets);

    /// <summary>
    /// Provisioned, not skipped targets that have not yet passed <paramref name="step"/>. Failed targets are included
    /// and set back to running, so a resumed run retries them.
    /// </summary>
    public IReadOnlyList<(TargetDefinition Target, TargetRecord Record)> PendingTargets(string step)
    {
        var result = new List<(TargetDefinition, TargetRecord)>();
        foreach (var target in ActiveTargets())
        {
            var record = State.GetOrAddTarget(target.Id);
            if (record.Steps.GetValueOrDefault("provision") != StepStatus.Succeeded
                || record.Status == StepStatus.Skipped
                || record.Steps.GetValueOrDefault(step) == StepStatus.Succeeded)
            {
                continue;
            }

            record.Status = StepStatus.Running;
            result.Add((target, record));
        }

        return result;
    }

    /// <summary>True when an external write with this key already happened (so a resume does not repeat it).</summary>
    public bool AlreadyWritten(string key)
    {
        lock (State)
        {
            return State.Writes.Any(w => w.Key == key);
        }
    }

    public void RecordWrite(string key, string detail)
    {
        lock (State)
        {
            State.Writes.Add(new WriteRecord { Key = key, At = DateTimeOffset.UtcNow, Detail = detail });
        }

        Save();
    }

    /// <summary>
    /// Adds an agent session's assumptions to the run (its time and usage are counted as it runs, by <see cref="Engine.Budget"/>). When the agent asked questions,
    /// stores them and throws <see cref="AwaitingAnswersException"/>, so the engine asks a human and reruns the stage.
    /// When it reported the plan wrong, stores that as a plan revision and throws <see cref="PlanProblemException"/>, so
    /// the engine returns to Understand. Stages that work several targets handle both per target (<see cref="TargetOutcomes"/>).
    /// </summary>
    public void RecordAgent(AgentResult result, string? target = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        var source = target is null ? Stage.Id : $"{Stage.Id}:{target}";
        lock (State)
        {
            State.Assumptions.AddRange(result.Assumptions.Select(a => $"[{source}] {a}"));
        }

        Save();
        if (result.Questions.Count > 0)
        {
            lock (State)
            {
                foreach (var question in result.Questions)
                {
                    question.Stage = Stage.Id;
                    question.Target = target;
                    State.OpenQuestions.Add(question);
                }
            }

            Save();
            throw new AwaitingAnswersException($"[{source}] the agent asked {result.Questions.Count} question(s).");
        }

        if (result.PlanProblem is { } problem)
        {
            bool askHuman;
            lock (State)
            {
                // Targets working in parallel often hit the same root cause in one round. A report that arrives while an
                // earlier agent report still waits for the planner joins that revision: it neither uses up the budget
                // again nor asks a human again (found in the pilot: two targets' reports of one problem used it all).
                var joins = State.PlanRevisions.Any(r => r.StartsWith(AgentReport, StringComparison.Ordinal));
                State.PlanRevisions.Add($"{AgentReport}{source}) reports that the plan is wrong:\n{problem}");

                // Intake reports once per 'relay run' at most, so its reports cannot loop and do not count.
                var counted = Stage.Id != Phases.Intake && !joins;
                askHuman = counted && State.PlanProblems >= Phases.MaxPlanProblems;
                if (askHuman)
                {
                    State.OpenQuestions.Add(new Question
                    {
                        Stage = Stage.Id,
                        Target = target,
                        Text = $"Agents have reported the plan wrong {State.PlanProblems} times already, and {source} reports it again:\n{problem}\nHow should the plan change?",
                        Why = "Relay revises the plan on an agent's report only twice per run, so repeated reports cannot loop forever.",
                        Recommendation = "Revise the plan as the agent describes.",
                    });
                }
                else if (counted)
                {
                    State.PlanProblems++;
                }
            }

            Save();
            throw askHuman
                ? new AwaitingAnswersException($"[{source}] reports the plan wrong again; a human decides how it changes.")
                : new PlanProblemException($"[{source}] reports that the plan is wrong.");
        }
    }

    /// <summary>How an agent's plan-problem report starts in <see cref="RunState.PlanRevisions"/>.</summary>
    private const string AgentReport = "An agent (";

    /// <summary>Checkouts of the targets <paramref name="target"/> depends on that this run has provisioned.</summary>
    public IReadOnlyList<(string Id, TargetRecord Record)> Dependencies(TargetDefinition target)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (State)
        {
            return target.DependsOn
                .Select(d => State.Targets.FirstOrDefault(t => string.Equals(t.Id, d, StringComparison.OrdinalIgnoreCase)))
                .Where(r => r?.Checkout is not null)
                .Select(r => (r!.Id, r))
                .ToList();
        }
    }

    /// <summary>Orders targets so dependencies come first.</summary>
    public static IReadOnlyList<TargetDefinition> TopologicalOrder(IReadOnlyList<TargetDefinition> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var byId = targets.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        var result = new List<TargetDefinition>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(TargetDefinition target)
        {
            if (done.Contains(target.Id))
            {
                return;
            }

            if (!visiting.Add(target.Id))
            {
                throw new InvalidOperationException($"Dependency cycle at target '{target.Id}'.");
            }

            foreach (var dependency in target.DependsOn)
            {
                if (byId.TryGetValue(dependency, out var other))
                {
                    Visit(other);
                }
            }

            visiting.Remove(target.Id);
            done.Add(target.Id);
            result.Add(target);
        }

        foreach (var target in targets)
        {
            Visit(target);
        }

        return result;
    }
}
