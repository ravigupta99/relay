using System.Security.Cryptography;
using System.Text;
using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Process;
using Relay.Core.Report;
using Relay.Core.Runs;

namespace Relay.Core.Engine;

public sealed class RunOptions
{
    public required string WorkItem { get; init; }

    /// <summary>Use this profile instead of matching one from the work item.</summary>
    public string? ProfileName { get; init; }

    /// <summary>Stop after this stage (inclusive); the next run continues from there.</summary>
    public string? UntilStage { get; init; }
}

/// <summary>
/// Runs the enabled stages in Relay's order. After every step it saves run.json, so a crashed or stopped run
/// resumes where it left off: stages that succeeded are skipped, failed ones are retried. Approval stages
/// run only after a human approves the exact commits they will publish.
/// </summary>
public sealed class RelayEngine
{
    private readonly RelayConfig _config;
    private readonly IReadOnlyList<IStage> _stages;
    private readonly IAgentRunner _agent;
    private readonly IHuman _human;
    private readonly Action<string> _log;

    /// <param name="stages">Every stage Relay has, in the order they run.</param>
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

        var store = new RunStore(_config.Artifacts);
        var runId = RunStore.RunIdFor(options.WorkItem);
        var state = store.TryLoad(runId);
        if (state is null)
        {
            state = new RunState { RunId = runId, WorkItem = options.WorkItem, StartedAt = DateTimeOffset.UtcNow };
            state.HumanTouches.Add(new HumanTouch
            {
                At = state.StartedAt, Kind = "requirement", Detail = $"Work item {options.WorkItem} handed to Relay", Minutes = 1,
            });
            _log($"Starting run {runId}");
        }
        else
        {
            _log($"Resuming run {runId} ({state.Stages.Count(s => s.Status == StepStatus.Succeeded)} stage(s) already done)");
        }

        var profile = options.ProfileName ?? state.Profile;
        if (profile is not null && !_config.Profiles.ContainsKey(profile))
        {
            throw new InvalidOperationException($"Unknown profile '{profile}'. Known: {string.Join(", ", _config.Profiles.Keys)}.");
        }

        var invocation = new Invocation { StartedAt = DateTimeOffset.UtcNow };
        state.Invocations.Add(invocation);
        state.Status = RunStatus.Running;
        state.Message = null;
        state.Profile = profile;
        var runDirectory = store.RunDirectory(runId);
        Directory.CreateDirectory(runDirectory);
        store.Save(state);

        // Scratch files stay on local disk (never in the possibly-synced artifacts folder) and go away with this invocation.
        var tempDirectory = TempDirectory(_config, runId);
        var policy = new PolicyEngine(_config.Policies);
        var commands = new CommandRunner(tempDirectory);
        try
        {
            await RunStagesAsync(state, options, store, runDirectory, tempDirectory, policy, commands, cancellationToken).ConfigureAwait(false);
            return state;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An engine error (not a stage failure) still ends as a recorded, resumable Failed run with a report.
            Stop(state, RunStatus.Failed, $"Relay error: {ex.Message} Run again to resume.");
            return state;
        }
        finally
        {
            invocation.EndedAt = DateTimeOffset.UtcNow;
            invocation.Outcome = state.Status;
            if (state.Status == RunStatus.Succeeded)
            {
                state.EndedAt = invocation.EndedAt;
            }

            store.Save(state);
            ReportWriter.Write(state, runDirectory);
            TryDelete(tempDirectory);
        }
    }

    private async Task RunStagesAsync(RunState state, RunOptions options, RunStore store, string runDirectory,
        string tempDirectory, PolicyEngine policy, CommandRunner commands, CancellationToken cancellationToken)
    {
        var pipeline = _stages
            .Select(s => (Stage: s, Definition: _config.Stages.GetValueOrDefault(s.Id)))
            .Where(p => p.Definition is { Enabled: true })
            .Select(p => (p.Stage, Definition: p.Definition!))
            .ToList();
        var definitions = pipeline.Select(p => p.Definition).ToList();
        foreach (var (stage, definition) in pipeline)
        {
            var record = state.GetOrAddStage(stage.Id);
            if (record.Status != StepStatus.Succeeded)
            {
                StageContext? context = null;
                context = new StageContext
                {
                    Config = _config, State = state, Store = store, RunDirectory = runDirectory, TempDirectory = tempDirectory,
                    Policy = policy, Agent = _agent, Commands = commands, Targets = ResolveTargets(state),
                    Pipeline = definitions, Stage = definition, Log = _log,
                    ApproveAsync = (approval, ct) => ApproveAsync(approval, context!, ct),
                };

                if (!await AnswerOpenQuestionsAsync(context, cancellationToken).ConfigureAwait(false))
                {
                    Stop(state, RunStatus.AwaitingAnswers, "Waiting for answers to the questions at the top of report.md. Run again to answer them.");
                    return;
                }

                if (definition.Approval && !await ApproveAsync(stage.Id, context, cancellationToken).ConfigureAwait(false))
                {
                    Stop(state, RunStatus.AwaitingApproval, $"Waiting for approval at '{stage.Id}'. Run again to be asked, or pass --approve {stage.Id}.");
                    return;
                }

                // A stage that stopped for answers runs again once they are in (bounded, in case an agent keeps asking).
                var result = await ExecuteAsync(stage, context, record, cancellationToken).ConfigureAwait(false);
                for (var rerun = 0; result.Pause == RunStatus.AwaitingAnswers && rerun < 5
                    && await AnswerOpenQuestionsAsync(context, cancellationToken).ConfigureAwait(false); rerun++)
                {
                    result = await ExecuteAsync(stage, context, record, cancellationToken).ConfigureAwait(false);
                }

                if (result.Pause is { } pause)
                {
                    Stop(state, pause, pause == RunStatus.AwaitingAnswers
                        ? "Waiting for answers to the questions at the top of report.md. Run again to answer them."
                        : result.Summary);
                    return;
                }

                if (!result.Succeeded)
                {
                    Stop(state, RunStatus.Failed, $"Stage '{stage.Id}' failed: {record.Error}");
                    return;
                }
            }

            if (string.Equals(stage.Id, options.UntilStage, StringComparison.OrdinalIgnoreCase))
            {
                Stop(state, RunStatus.Paused, $"Stopped after '{stage.Id}' as requested; run again to continue.");
                return;
            }
        }

        state.Status = RunStatus.Succeeded;
        _log($"Run {state.RunId} completed.");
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
        catch (Exception ex) when (ex is not OperationCanceledException)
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
        record.Status = result.Succeeded ? StepStatus.Succeeded : result.Pause is not null ? StepStatus.Pending : StepStatus.Failed;
        record.Error = result.Succeeded || result.Pause is not null ? null : result.Summary;
        record.EndedAt = DateTimeOffset.UtcNow;
        context.Save();
        ReportWriter.Write(context.State, context.RunDirectory);
        _log($"[{stage.Id}] {(result.Succeeded ? "done" : result.Pause is not null ? "waiting" : "failed")}: {result.Summary}");
        return result;
    }

    private async Task<bool> ApproveAsync(string approval, StageContext context, CancellationToken cancellationToken)
    {
        var state = context.State;
        var scope = ApprovalScope(approval, state);
        if (state.Approvals.Any(a => a.Stage == approval && a.ScopeHash == scope))
        {
            return true;
        }

        var description = $"'{approval}' for work item {state.WorkItem}. Report: {Path.Combine(context.RunDirectory, "report.md")}. Commits: " +
            string.Join(", ", state.Targets.Where(t => t.HeadCommit is { Length: >= 8 }).Select(t => $"{t.Id}@{t.HeadCommit![..8]}"));
        var asked = DateTimeOffset.UtcNow;
        if (!await _human.ApproveAsync(approval, description, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        state.Approvals.Add(new Approval { Stage = approval, ScopeHash = scope, At = DateTimeOffset.UtcNow, By = Environment.UserName });
        state.HumanTouches.Add(new HumanTouch
        {
            At = DateTimeOffset.UtcNow, Kind = "approval", Detail = $"Approved '{approval}'",
            Minutes = Math.Max(0.5, (DateTimeOffset.UtcNow - asked).TotalMinutes),
        });
        context.Save();
        return true;
    }

    /// <summary>Asks a human every open question at once and records the answers as decisions. False when nobody answered.</summary>
    private async Task<bool> AnswerOpenQuestionsAsync(StageContext context, CancellationToken cancellationToken)
    {
        var state = context.State;
        if (state.OpenQuestions.Count == 0)
        {
            return true;
        }

        var asked = DateTimeOffset.UtcNow;
        var answers = await _human.AnswerAsync(state.OpenQuestions, cancellationToken).ConfigureAwait(false);
        if (answers is null)
        {
            return false;
        }

        // One answer per question, in order (the IHuman contract); key and items tie each decision to what it answers.
        foreach (var (question, answer) in state.OpenQuestions.Zip(answers))
        {
            answer.Key = question.Key;
            answer.Items = question.Items;
        }

        state.Decisions.AddRange(answers);
        if (answers.Any(a => a.By == "human"))
        {
            state.HumanTouches.Add(new HumanTouch
            {
                At = DateTimeOffset.UtcNow, Kind = "answers", Detail = $"Answered {answers.Count} question(s)",
                Minutes = Math.Max(0.5, (DateTimeOffset.UtcNow - asked).TotalMinutes),
            });
        }

        state.OpenQuestions.Clear();
        context.Save();
        return true;
    }

    /// <summary>An approval covers one stage and the exact commits of every target.</summary>
    private static string ApprovalScope(string stageId, RunState state)
    {
        var material = stageId + "|" + string.Join("|", state.Targets.OrderBy(t => t.Id, StringComparer.Ordinal).Select(t => $"{t.Id}:{t.HeadCommit}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)))[..16];
    }

    private IReadOnlyList<TargetDefinition> ResolveTargets(RunState state)
    {
        var profile = _config.Profiles.GetValueOrDefault(state.Profile ?? "default");
        return profile is { Targets.Count: > 0 } ? profile.Targets : state.PlannedTargets;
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

        if (!_config.Stages.Values.Any(s => s.Enabled))
        {
            throw new InvalidOperationException("No stages are enabled.");
        }
    }

    private IEnumerable<string> EnabledStageIds() =>
        _stages.Where(s => _config.Stages.GetValueOrDefault(s.Id) is { Enabled: true }).Select(s => s.Id);
}
