using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Connectors;
using Relay.Core.Process;
using Relay.Core.Runs;

namespace Relay.Core.Engine;

/// <summary>Outcome of one stage. Evidence files must exist, or the engine fails the stage.</summary>
/// <param name="Pause">Set when the stage stopped for a human (approval or answers); the stage runs again afterwards.</param>
public sealed record StageResult(bool Succeeded, string Summary, IReadOnlyList<string> Evidence, RunStatus? Pause = null)
{
    public static StageResult Ok(string summary, params string[] evidence) => new(true, summary, evidence);
    public static StageResult Fail(string summary, params string[] evidence) => new(false, summary, evidence);
    public static StageResult WaitForApproval(string summary) => new(false, summary, [], RunStatus.AwaitingApproval);
    public static StageResult WaitForAnswers(string summary) => new(false, summary, [], RunStatus.AwaitingAnswers);
}

/// <summary>
/// One step of the pipeline. To add a stage: implement this, add it to BuiltInStages at its place in the order, and
/// give it an entry in config/defaults.yaml. Stages must be safe to re-run after a crash (check state before doing work again).
/// </summary>
public interface IStage
{
    /// <summary>Matches the stage id in config.</summary>
    string Id { get; }
    Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken);
}

/// <summary>The human in the loop: approves publishing and answers agents' questions. Console today.</summary>
public interface IHuman
{
    /// <summary>True to approve; false when declined or nobody is there.</summary>
    Task<bool> ApproveAsync(string stage, string description, CancellationToken cancellationToken);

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
    public required IAgentRunner Agent { get; init; }
    public required CommandRunner Commands { get; init; }

    /// <summary>Targets from the profile, or from the plan when the profile names none.</summary>
    public required IReadOnlyList<TargetDefinition> Targets { get; init; }

    /// <summary>The enabled stages of this run, in the order they run.</summary>
    public required IReadOnlyList<StageDefinition> Pipeline { get; init; }
    public required StageDefinition Stage { get; init; }
    public required Action<string> Log { get; init; }

    /// <summary>Asks a human to approve the current commits of every target for the named approval (for example "publish").</summary>
    public required Func<string, CancellationToken, Task<bool>> ApproveAsync { get; init; }

    public string PlanFile => Path.Combine(RunDirectory, "plan.md");
    public string LogsDirectory => Path.Combine(RunDirectory, "logs");
    public TimeSpan AgentTimeout => TimeSpan.FromMinutes(Config.Limits.AgentTimeoutMinutes);
    public bool ReviewConfigured => Pipeline.Any(s => s.Id == "review");

    /// <summary>Saves run.json. Holds the state lock so parallel targets cannot change the state mid-write.</summary>
    public void Save()
    {
        lock (State)
        {
            Store.Save(State);
        }
    }

    /// <summary>The connector (ADO or GitHub) for a target's repository, or null for plain git hosts.</summary>
    public IConnector? ConnectorFor(TargetDefinition target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Connector.For(RepoRef.Parse(target.Repo), Commands, TempDirectory, LogsDirectory);
    }

    /// <summary>The connector that reads this run's work item.</summary>
    public IConnector WorkItemConnector() => Connector.ForWorkItem(State.WorkItem, Config, Commands, TempDirectory, LogsDirectory);

    /// <summary>Targets worked in this run (not stretch), dependencies first.</summary>
    public IReadOnlyList<TargetDefinition> ActiveTargets() => TopologicalOrder(Targets.Where(t => !t.Stretch).ToList());

    /// <summary>
    /// Provisioned, non-held targets that have not yet passed <paramref name="step"/>. Failed targets are included
    /// and set back to running, so a resumed run retries them.
    /// </summary>
    public IReadOnlyList<(TargetDefinition Target, TargetRecord Record)> PendingTargets(string step)
    {
        var result = new List<(TargetDefinition, TargetRecord)>();
        foreach (var target in ActiveTargets())
        {
            var record = State.GetOrAddTarget(target.Id);
            if (record.Steps.GetValueOrDefault("provision") != StepStatus.Succeeded
                || record.Status is StepStatus.Held or StepStatus.Skipped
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
    /// Adds an agent session's time, tokens and assumptions to the stage and run totals. When the agent asked questions,
    /// stores them and throws <see cref="AwaitingAnswersException"/>, so the engine asks a human and reruns the stage
    /// (stages that work several targets handle it per target, see <see cref="TargetOutcomes"/>).
    /// </summary>
    public void RecordAgent(AgentResult result, string? target = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        var source = target is null ? Stage.Id : $"{Stage.Id}:{target}";
        lock (State)
        {
            State.GetOrAddStage(Stage.Id).AgentMilliseconds += (long)result.Duration.TotalMilliseconds;
            State.Usage.AgentMilliseconds += (long)result.Duration.TotalMilliseconds;
            State.Usage.InputTokens += result.InputTokens;
            State.Usage.OutputTokens += result.OutputTokens;
            State.Usage.AiCredits += result.AiCredits;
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
    }

    /// <summary>Checkouts of the targets <paramref name="target"/> depends on that this run has provisioned.</summary>
    public IReadOnlyList<(string Id, TargetRecord Record)> Dependencies(TargetDefinition target)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (State)
        {
            return target.DependsOn.Where(d => !d.Contains('@', StringComparison.Ordinal))
                .Select(d => State.Targets.FirstOrDefault(t => string.Equals(t.Id, d, StringComparison.OrdinalIgnoreCase)))
                .Where(r => r?.Checkout is not null)
                .Select(r => (r!.Id, r))
                .ToList();
        }
    }

    /// <summary>Orders targets so dependencies come first. "name@condition" (an external wait) is not a target dependency.</summary>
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

            foreach (var dependency in target.DependsOn.Where(d => !d.Contains('@', StringComparison.Ordinal)))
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
