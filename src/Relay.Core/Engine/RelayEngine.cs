using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Process;
using Relay.Core.Report;
using Relay.Core.Runs;

namespace Relay.Core.Engine;

public sealed class RunOptions
{
    /// <summary>The markdown file that describes the work. Running the same file again resumes its run.</summary>
    public required string TaskFile { get; init; }

    /// <summary>Stop after this stage (inclusive); the next run continues from there.</summary>
    public string? UntilStage { get; init; }

    internal ILiveReport? LiveReport { get; init; }
}

/// <summary>
/// Runs a task through Relay's phases, each looping until its independent gate passes (<see cref="Phases"/>).
/// After every step it saves run.json, so a crashed or stopped run resumes where it left off: steps that succeeded are
/// skipped, failed ones are retried. No step waits for an approval: Relay opens the PR, and merging it stays with people
/// and the repository's branch policies.
/// </summary>
public sealed class RelayEngine
{
    private readonly RelayConfig _config;
    private readonly IReadOnlyList<IStage> _stages;
    private readonly IAgentRunner _agent;
    private readonly IHuman _human;
    private readonly Action<string> _log;

    /// <param name="stages">Every stage Relay has; <see cref="Phases"/> decides how they run.</param>
    public RelayEngine(RelayConfig config, IReadOnlyList<IStage> stages, IAgentRunner agent, IHuman human, Action<string> log)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _stages = stages;
        _agent = agent;
        _human = human;
        _log = log;
    }

    public async Task<RunState> RunAsync(RunOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        Validate();
        if (options.UntilStage is not null && !EnabledStageIds().Contains(options.UntilStage, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"--until '{options.UntilStage}' is not an enabled stage. Enabled: {string.Join(", ", EnabledStageIds())}.");
        }

        var taskFile = Path.GetFullPath(options.TaskFile);
        if (!File.Exists(taskFile))
        {
            throw new InvalidOperationException($"Task file not found: {taskFile}");
        }

        var store = new RunStore(_config.Artifacts);
        var runId = RunStore.RunIdFor(taskFile);
        using var runLock = store.TryLock(runId) ?? throw new InvalidOperationException(Held(store, runId));
        var state = store.TryLoad(runId);
        if (state is null)
        {
            // Intake replaces the title with the task file's first heading.
            state = new RunState { RunId = runId, TaskFile = taskFile, Title = Path.GetFileNameWithoutExtension(taskFile), StartedAt = DateTimeOffset.UtcNow };
            state.HumanTouches.Add(new HumanTouch
            {
                At = state.StartedAt, Kind = "requirement", Detail = $"Task file {taskFile} handed to Relay", Minutes = 1,
            });
            _log($"Starting run {runId}");
        }
        else
        {
            _log($"Resuming run {runId} ({state.Stages.Count(s => s.Status == StepStatus.Succeeded)} stage(s) already done)");

            // Holding the lock proves an invocation that never recorded its end (its process was killed) is over: it ended
            // at its last save, as far as anyone can tell.
            var lastSave = new DateTimeOffset(File.GetLastWriteTimeUtc(Path.Combine(store.RunDirectory(runId), "run.json")));
            state.Invocations.Where(i => i.EndedAt is null).ToList().ForEach(i => i.EndedAt = lastSave);

            // Every invocation reads the task file and its references afresh; intake sends the run back to planning when
            // what changed affects the plan.
            Reset(state, [Phases.Intake]);
        }

        var invocation = new Invocation { StartedAt = DateTimeOffset.UtcNow, Machine = Environment.MachineName, ProcessId = Environment.ProcessId };
        state.Invocations.Add(invocation);
        state.Status = RunStatus.Running;
        state.Message = null;
        var runDirectory = store.RunDirectory(runId);
        Directory.CreateDirectory(runDirectory);
        store.Save(state);

        // Scratch files stay on local disk (never in the possibly-synced artifacts folder) and go away with this invocation.
        var tempDirectory = TempDirectory(_config, runId);
        var policy = new PolicyEngine(_config.Policies);
        var commands = new CommandRunner(tempDirectory);
        using var budget = new Budget(state, _config.Limits, _agent, () => { lock (state) { store.Save(state); } });
        await using var report = new HtmlReportWriter(state, budget, options.LiveReport, _log);
        await report.StartAsync(store).ConfigureAwait(false);
        try
        {
            var enabled = _stages.Select(s => _config.Stages.GetValueOrDefault(s.Id)).OfType<StageDefinition>().Where(d => d.Enabled).ToList();
            await RunPhasesAsync(new RunScope(state, options, store, runDirectory, tempDirectory, policy, commands, budget, enabled, cancellationToken)).ConfigureAwait(false);
            return state;
        }
        catch (BudgetSpentException ex)
        {
            Stop(state, RunStatus.Failed, ex.Message);
            return state;
        }
        catch (OperationCanceledException)
        {
            Stop(state, RunStatus.Paused, "Cancelled. Run again to resume.");
            throw;
        }
        catch (Exception ex)
        {
            // An engine error (not a stage failure) still ends as a recorded, resumable Failed run with a report.
            Stop(state, RunStatus.Failed, $"Relay error: {ex.Message} Run again to resume.");
            return state;
        }
        finally
        {
            QuestionsFile.Number(state);
            invocation.EndedAt = DateTimeOffset.UtcNow;
            invocation.Outcome = state.Status;
            if (state.Status == RunStatus.Succeeded)
            {
                state.EndedAt = invocation.EndedAt;
            }

            store.Save(state);
            ReportWriter.Write(state, runDirectory);
            TryDelete(tempDirectory);
            try
            {
                QuestionsFile.Sync(state, runDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The run's outcome stands; the questions are also at the top of report.md.
                _log($"Could not update {QuestionsFile.Name}: {ex.Message}");
            }

            report.Finish(runDirectory);
        }
    }

    /// <summary>What a run is doing, from the invocation that holds its lock; run.json is not locked, so it can be read.</summary>
    private static string Held(RunStore store, string runId)
    {
        var holder = store.TryLoad(runId)?.Invocations.LastOrDefault(i => i.EndedAt is null);
        return holder is null || !IsRunning(holder)
            ? $"{Path.Combine(store.RunDirectory(runId), RunStore.LockFile)} is held: another 'relay run' of this run is starting, or another program "
                + "(a sync client or antivirus, perhaps) has it open. Run again in a moment."
            : $"Run {runId} is already running: process {holder.ProcessId} on {holder.Machine}, started {holder.StartedAt:yyyy-MM-dd HH:mm} UTC. "
                + "One 'relay run' drives a run at a time; wait for it to end, or stop that process.";
    }

    /// <summary>
    /// The lock is local, so whoever holds it runs on this machine. An invocation whose process is gone, or whose id a
    /// later process reuses, does not hold it: its end was just never recorded (it was killed).
    /// </summary>
    private static bool IsRunning(Invocation invocation)
    {
        if (invocation.Machine != Environment.MachineName)
        {
            return false;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(invocation.ProcessId);
            return process.StartTime.ToUniversalTime() <= invocation.StartedAt.UtcDateTime;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>What every step of one invocation shares.</summary>
    private sealed record RunScope(RunState State, RunOptions Options, RunStore Store, string RunDirectory, string TempDirectory,
        PolicyEngine Policy, CommandRunner Commands, Budget Budget, IReadOnlyList<StageDefinition> Enabled, CancellationToken CancellationToken)
    {
        /// <summary>Answers released a waiting target during this pass of the flow.</summary>
        public bool Released { get; set; }
    }

    /// <summary>How a step ended, as far as the phase flow is concerned.</summary>
    private enum Outcome
    {
        Done,

        /// <summary>A gate's findings or an agent's plan problem: the flow returns to an earlier phase.</summary>
        SentBack,

        /// <summary>The run stopped (failed, waiting for answers, or --until); run.json says why.</summary>
        Stopped,
    }

    /// <summary>
    /// The phase flow (docs/DESIGN.md, "Phases, gates and back-edges"): Understand and the plan review gate, then Build
    /// and the code review gate, looping back while a gate or a Build agent sends the work back; then Ship and wrapup.
    /// Steps that already succeeded are skipped, so a resumed run continues inside the right loop.
    /// </summary>
    private async Task RunPhasesAsync(RunScope run)
    {
        if (await StepAsync(run, Phases.Intake).ConfigureAwait(false) == Outcome.Stopped)
        {
            return;
        }

        // Until anything is published, the recorded plan meets Relay's plan checks as they are now, or goes back to the
        // planner before anything else runs on it: Relay may have gained a check since the plan was accepted. A published
        // plan is not reopened for a rule it predates, which would rebuild work people are already reviewing. A run
        // stopped before the planner took the revision already has it.
        if (run.State.Writes.Count == 0 && run.State.PlannedTargets.Count > 0 && Stages.PlanChecks.Fields(run.State.PlannedTargets) is { Count: > 0 } problems
            && Stages.Prompts.PlanCheckProblems(problems) is var revision && !run.State.PlanRevisions.Contains(revision))
        {
            run.State.PlanRevisions.Add(revision);
            run.Store.Save(run.State);
            _log($"The recorded plan fails {problems.Count} of Relay's plan checks; it goes back to the planner.");
        }

        // Every pass runs the steps some target still needs, read from the targets' own steps in run.json, so a step the
        // other targets passed while one waited for answers runs for it once it is released (done targets skip it), also
        // when an invocation stopped before then. A pass after the first one also refreshes the status update.
        var pass = 0;
        do
        {
            var needed = Phases.TargetSteps.Where(step => run.State.Targets.Any(t => StillNeeds(run, t, step))).ToList();
            Reset(run.State, pass++ == 0 ? needed : [.. needed, Phases.Wrapup]);
            run.Released = false;
            while (true)
            {
                if (await UnderstandAsync(run).ConfigureAwait(false) == Outcome.Stopped)
                {
                    return;
                }

                var planReview = await StepAsync(run, Phases.PlanReviewGate).ConfigureAwait(false);
                if (planReview == Outcome.Stopped)
                {
                    return;
                }

                if (planReview == Outcome.SentBack)
                {
                    continue;
                }

                var build = await BuildAsync(run).ConfigureAwait(false);
                if (build == Outcome.Stopped)
                {
                    return;
                }

                if (build == Outcome.Done)
                {
                    break;
                }
            }

            // Ship steps cannot send work back: their agents get no plan-problem tool and the CI fix passes the gate itself.
            foreach (var id in Phases.Ship.Append(Phases.Wrapup))
            {
                if (await StepAsync(run, id).ConfigureAwait(false) != Outcome.Done)
                {
                    return;
                }
            }
        }
        while (run.Released && run.State.Targets.Any(t => !run.State.OpenQuestions.Any(q => q.Target == t.Id)
            && Phases.TargetSteps.Any(step => StillNeeds(run, t, step))));

        if (run.State.OpenQuestions.Count > 0)
        {
            // The other targets went as far as they can; the run goes on once these are answered.
            Stop(run.State, RunStatus.AwaitingAnswers, AwaitingAnswersMessage);
            return;
        }

        run.State.Status = RunStatus.Succeeded;
        _log($"Run {run.State.RunId} completed.");
    }

    /// <summary>
    /// Provision, plan and clarify until the clarifier finds nothing material open. Answers to its questions add a plan
    /// revision, which sends the loop round again: the planner revises (or rewrites) and the clarifier looks again.
    /// </summary>
    private async Task<Outcome> UnderstandAsync(RunScope run)
    {
        while (true)
        {
            if (run.State.PlanRevisions.Count > 0)
            {
                ResetForRevisedPlan(run.State);
            }

            var outcome = Outcome.Done;
            foreach (var id in Phases.Understand)
            {
                outcome = await StepAsync(run, id).ConfigureAwait(false);
                if (outcome != Outcome.Done)
                {
                    break;
                }
            }

            if (outcome != Outcome.SentBack)
            {
                return outcome;
            }
        }
    }

    /// <summary>
    /// Implement and verify, then the code review gate. Targets the gate sends back run Build again (their steps are
    /// already marked); a Build agent's plan problem sends the whole run back to Understand instead.
    /// </summary>
    private async Task<Outcome> BuildAsync(RunScope run)
    {
        var steps = Phases.Build.Append(Phases.CodeReviewGate).ToList();
        while (true)
        {
            // A step any target still needs runs again; per-target status is in run.json, so this holds after a restart.
            Reset(run.State, steps.Where(step => run.State.Targets.Any(t => t.Status != StepStatus.Skipped
                && t.Steps.TryGetValue(step, out var status) && status != StepStatus.Succeeded)));

            var outcome = Outcome.Done;
            foreach (var id in steps)
            {
                outcome = await StepAsync(run, id).ConfigureAwait(false);
                if (outcome != Outcome.Done)
                {
                    break;
                }
            }

            if (outcome != Outcome.SentBack || run.State.PlanRevisions.Count > 0)
            {
                return outcome;
            }
        }
    }

    /// <summary>
    /// Runs one step unless config disabled it or it already succeeded. Open questions are asked first; a step that
    /// stopped for answers runs again once they are in, unless the answers revise the plan, which sends the flow back.
    /// </summary>
    private async Task<Outcome> StepAsync(RunScope run, string id)
    {
        var state = run.State;
        var definition = _config.Stages.GetValueOrDefault(id);
        if (definition is not { Enabled: true })
        {
            return Outcome.Done;
        }

        var record = state.GetOrAddStage(id);
        if (record.Status != StepStatus.Succeeded)
        {
            StageContext? context = null;
            context = new StageContext
            {
                Config = _config, State = state, Store = run.Store, RunDirectory = run.RunDirectory, TempDirectory = run.TempDirectory,
                Policy = run.Policy, Budget = run.Budget, Commands = run.Commands, Targets = state.PlannedTargets,
                Pipeline = run.Enabled, Stage = definition, Log = _log,
            };

            await AnswerOpenQuestionsAsync(run, context).ConfigureAwait(false);
            if (state.OpenQuestions.Any(q => q.Target is null))
            {
                // A question about the run as a whole holds the run; one about a target holds only that target.
                Stop(state, RunStatus.AwaitingAnswers, AwaitingAnswersMessage);
                return Outcome.Stopped;
            }

            // An answer that changes the plan goes to the planner before this Build step runs again on the old plan.
            if (state.PlanRevisions.Count > 0 && Phases.CanReportPlanProblem(id))
            {
                return Outcome.SentBack;
            }

            var stage = _stages.First(s => s.Id == id);
            var result = await ExecuteAsync(stage, context, record, run.CancellationToken).ConfigureAwait(false);
            // Bounded, in case an agent keeps asking.
            for (var rerun = 0; result.Pause == RunStatus.AwaitingAnswers && rerun < 5
                && await AnswerOpenQuestionsAsync(run, context).ConfigureAwait(false); rerun++)
            {
                if (state.PlanRevisions.Count > 0)
                {
                    return Outcome.SentBack;
                }

                result = await ExecuteAsync(stage, context, record, run.CancellationToken).ConfigureAwait(false);
            }

            if (result.Pause == RunStatus.AwaitingAnswers && state.OpenQuestions.Count > 0 && state.OpenQuestions.All(q => q.Target is not null))
            {
                // Only targets wait: each holds back itself, and the others go on. The step stays pending, so it runs for
                // them once they are answered.
                _log($"[{id}] the other targets go on; {result.Summary}");
                return StopsHere(run, id) ? Outcome.Stopped : Outcome.Done;
            }

            if (result.Pause is { } pause)
            {
                Stop(state, pause, pause == RunStatus.AwaitingAnswers
                    ? AwaitingAnswersMessage
                    : result.Summary);
                return Outcome.Stopped;
            }

            if (result.SentBack)
            {
                // A step that sends work back runs again in the loop it returns to and stops there for --until; intake
                // runs once per invocation, so it must stop now.
                return id == Phases.Intake && StopsHere(run, id) ? Outcome.Stopped : Outcome.SentBack;
            }

            if (!result.Succeeded)
            {
                Stop(state, RunStatus.Failed, $"Step '{id}' failed: {record.Error}");
                return Outcome.Stopped;
            }
        }

        return StopsHere(run, id) ? Outcome.Stopped : Outcome.Done;
    }

    private const string AwaitingAnswersMessage =
        "Waiting for answers: write them in " + QuestionsFile.Name + " in the run folder, then run again (or run again in a terminal to answer there).";

    /// <summary>Pauses the run when <paramref name="id"/> is the step --until names; it waits for answers when targets' questions are open.</summary>
    private bool StopsHere(RunScope run, string id)
    {
        if (!string.Equals(id, run.Options.UntilStage, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (run.State.OpenQuestions.Count > 0)
        {
            Stop(run.State, RunStatus.AwaitingAnswers, AwaitingAnswersMessage);
        }
        else
        {
            Stop(run.State, RunStatus.Paused, $"Stopped after '{id}' as requested; run again to continue.");
        }

        return true;
    }

    /// <summary>
    /// A revised plan invalidates everything decided from the old one: planning, clarifying and both gates run again,
    /// every target is built again on top of the commits it has (earlier review findings no longer apply), and a run
    /// that had shipped (intake found a changed source) publishes, checks CI and wraps up again. Provision runs again
    /// too, so a worktree wrapup removed is recreated from its branch.
    /// </summary>
    private static void ResetForRevisedPlan(RunState state)
    {
        string[] targetSteps = [.. Phases.Build, Phases.CodeReviewGate, .. Phases.Ship];
        Reset(state, [.. Phases.Understand, Phases.PlanReviewGate, .. targetSteps, Phases.Wrapup]);
        foreach (var target in state.Targets.Where(t => t.Status != StepStatus.Skipped))
        {
            foreach (var step in targetSteps.Where(target.Steps.ContainsKey))
            {
                target.Steps[step] = StepStatus.Pending;
            }

            target.OpenFindings = [];
            target.ReviewRounds = 0;
        }
    }

    /// <summary>
    /// True when the target has not passed <paramref name="step"/> yet and the step applies to it: it is enabled, and CI
    /// applies only to a target with a pull request.
    /// </summary>
    private static bool StillNeeds(RunScope run, TargetRecord target, string step) =>
        run.Enabled.Any(s => s.Id == step) && target.Status != StepStatus.Skipped && target.Steps.GetValueOrDefault(step) != StepStatus.Succeeded
        && (step != Phases.Ci || target.PullRequest is not null);

    /// <summary>Marks steps to run again.</summary>
    private static void Reset(RunState state, IEnumerable<string> ids)
    {
        foreach (var record in state.Stages.Where(s => ids.Contains(s.Id)))
        {
            record.Status = StepStatus.Pending;
        }
    }
    private void Stop(RunState state, RunStatus status, string message)
    {
        state.Status = status;
        state.Message = message;
        _log(message);
    }

    private async Task<StageResult> ExecuteAsync(IStage stage, StageContext context, StageRecord record, CancellationToken cancellationToken)
    {
        record.Attempts++;
        record.Status = StepStatus.Running;
        record.StartedAt ??= DateTimeOffset.UtcNow;
        record.Error = null;
        context.Save();
        _log($"[{stage.Id}] started");

        StageResult result;
        try
        {
            result = await stage.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (AwaitingAnswersException ex)
        {
            result = StageResult.WaitForAnswers(ex.Message);
        }
        catch (PlanProblemException ex)
        {
            result = StageResult.SendBack(ex.Message);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or BudgetSpentException))
        {
            result = StageResult.Fail(ex.Message);
        }

        // Stages must prove their work: claimed evidence that does not exist fails the stage.
        var missing = result.Evidence.Where(e => !File.Exists(e) && !Directory.Exists(e)).ToList();
        if (result.Succeeded && missing.Count > 0)
        {
            result = StageResult.Fail($"evidence missing: {string.Join(", ", missing)}", [.. result.Evidence]);
        }

        record.Summary = result.Summary;
        record.Evidence = result.Evidence.Select(e => Path.GetRelativePath(context.RunDirectory, e)).ToList();
        var waits = result.Pause is not null || result.SentBack;
        record.Status = result.Succeeded ? StepStatus.Succeeded : waits ? StepStatus.Pending : StepStatus.Failed;
        record.Error = result.Succeeded || waits ? null : result.Summary;
        record.EndedAt = DateTimeOffset.UtcNow;
        context.Save();
        ReportWriter.Write(context.State, context.RunDirectory);
        _log($"[{stage.Id}] {(result.Succeeded ? "done" : result.SentBack ? "sent back" : result.Pause is not null ? "waiting" : "failed")}: {result.Summary}");
        return result;
    }

    /// <summary>
    /// Takes the answers to open questions: from questions.md by group when the developer answers there (a target's
    /// questions once all of them are answered, the run's together), otherwise all at once from <see cref="IHuman"/>, and
    /// records them as decisions. A target whose questions are answered is released: the steps the other targets passed
    /// meanwhile run for it in the next pass of the flow. True when it took any answer.
    /// </summary>
    private async Task<bool> AnswerOpenQuestionsAsync(RunScope run, StageContext context)
    {
        var state = context.State;
        if (state.OpenQuestions.Count == 0)
        {
            return false;
        }

        QuestionsFile.Number(state);
        context.Save();
        var asked = DateTimeOffset.UtcNow;
        var answered = QuestionsFile.Read(state.OpenQuestions, context.RunDirectory, out var started)
            .Select(a => (a.Question, Decision: new Decision { Stage = a.Question.Stage, Question = a.Question.Text, Answer = a.Answer, By = "human" }))
            .ToList();
        var fromFile = answered.Count > 0 || started;
        if (started)
        {
            // The developer is answering in the file, so nothing else (a prompt, accepted recommendations) may decide
            // those questions or discard what they wrote.
            _log($"{QuestionsFile.Name} answers some, not all, of a target's questions (or of the run's); Relay takes them once all are answered.");
        }
        else if (!fromFile)
        {
            if (File.Exists(Path.Combine(context.RunDirectory, QuestionsFile.Name)))
            {
                // Said here, so a file that seems answered is never ignored silently.
                _log($"{QuestionsFile.Name} holds no answers to the open questions yet.");
            }

            if (await _human.AnswerAsync(state.OpenQuestions, run.CancellationToken).ConfigureAwait(false) is not { } answers)
            {
                return false;
            }

            // One answer per question, in order (the IHuman contract).
            answered = [.. state.OpenQuestions.Zip(answers)];
        }

        if (answered.Count == 0)
        {
            return false;
        }

        // Key and items tie each decision to what it answers.
        foreach (var (question, answer) in answered)
        {
            answer.Key = question.Key;
            answer.Items = question.Items;
        }

        state.Decisions.AddRange(answered.Select(a => a.Decision));

        // A person decided these, so they revise the plan without using the agents' plan-problem budget.
        foreach (var (question, answer) in answered.Where(qa => qa.Question.ChangesPlan))
        {
            state.PlanRevisions.Add($"A person answered a question that changes the plan ({question.Stage}{(question.Target is null ? "" : ":" + question.Target)}):\n"
                + $"{question.Text}\nAnswer: {answer.Answer}");
        }

        if (answered.Any(a => a.Decision.By == "human"))
        {
            state.HumanTouches.Add(new HumanTouch
            {
                At = DateTimeOffset.UtcNow, Kind = "answers",
                Detail = fromFile ? $"Answered {answered.Count} question(s) in {QuestionsFile.Name} (time spent not measured)" : $"Answered {answered.Count} question(s)",
                Minutes = fromFile ? 0 : Math.Max(0.5, (DateTimeOffset.UtcNow - asked).TotalMinutes),
            });
        }

        foreach (var (question, _) in answered)
        {
            state.OpenQuestions.Remove(question);
        }

        run.Released |= answered.Any(a => a.Question.Target is not null);

        context.Save();
        return true;
    }

    /// <summary>Per-run scratch folder under the local workspace.</summary>
    public static string TempDirectory(RelayConfig config, string name)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Path.Combine(config.Workspace, ".relay-tmp", name);
    }

    /// <summary>Deletes a folder, including read-only files (git marks its objects read-only on Windows).</summary>
    public static void TryDelete(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a tool may still hold a file. The next invocation reuses the folder.
        }
    }

    private void Validate()
    {
        if (string.IsNullOrWhiteSpace(_config.Workspace) || string.IsNullOrWhiteSpace(_config.Artifacts))
        {
            throw new InvalidOperationException("Set 'workspace' and 'artifacts' in relay.yaml (run 'relay init').");
        }

        var unknown = _config.Stages.Keys.Where(id => !_stages.Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException($"Unknown stage(s) in config: {string.Join(", ", unknown)}. Known: {string.Join(", ", _stages.Select(s => s.Id))}.");
        }

        var required = _stages.Select(s => s.Id).Except(Phases.Optional)
            .Where(id => _config.Stages.GetValueOrDefault(id) is not { Enabled: true }).ToList();
        if (required.Count > 0)
        {
            throw new InvalidOperationException(
                $"{string.Join(", ", required)} cannot be disabled: only {string.Join(", ", Phases.Optional)} can.");
        }

        Budget.Validate(_config.Limits, _agent);
    }

    private IEnumerable<string> EnabledStageIds() =>
        _stages.Where(s => _config.Stages.GetValueOrDefault(s.Id) is { Enabled: true }).Select(s => s.Id);
}
