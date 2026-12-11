using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// The crew: one agent per target, each inside its own checkout, running in parallel up to the configured limit. A
/// target starts only after the targets it depends on are implemented, and its agent can read their checkouts. A target
/// whose agent asks questions waits for the answers while the other targets carry on. A target the code review gate sent
/// back gets a fix agent for the findings instead; after a plan revision, the implementer reworks the branch it has.
/// </summary>
public sealed class ImplementStage : IStage
{
    public string Id => "implement";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var git = new GitOps(context.Commands, context.LogsDirectory);
        var outcomes = new TargetOutcomes(context);

        // A revised plan may have moved a target's base after it was provisioned, or after it was built; every target
        // starts from its planned base before anything is built on it.
        foreach (var target in context.ActiveTargets())
        {
            var provisioned = context.State.Targets.FirstOrDefault(r => r.Id == target.Id && r.Status != StepStatus.Skipped);
            if (provisioned is not null)
            {
                await ProvisionStage.MoveToPlannedBaseAsync(context, git, target, provisioned).ConfigureAwait(false);
            }
        }

        // Every check runs once on the unchanged code before anything is built; one that already fails there is the
        // planner's to resolve first (CheckBaseline).
        var baseline = new List<string>();
        foreach (var (target, record) in context.PendingTargets(Id))
        {
            if (await CheckBaseline.RunAsync(context, git, target, record, cancellationToken).ConfigureAwait(false) is { } revision)
            {
                baseline.Add(revision);
            }
        }

        if (baseline.Count > 0)
        {
            lock (context.State)
            {
                context.State.PlanRevisions.AddRange(baseline);
            }

            context.Save();
            return StageResult.SendBack($"{baseline.Count} target(s) have checks that do not behave on the unchanged code as declared; the plan goes back to Understand");
        }

        if (context.PendingTargets(Id).Count(p => CheckBaseline.AskWhenUnproven(context, p.Target, p.Record)) is var unproven and > 0)
        {
            context.Save();
            throw new AwaitingAnswersException($"[{Id}] {unproven} target(s) have no check that shows the work is done; a person decides.");
        }

        using var slots = new SemaphoreSlim(Math.Max(1, context.Config.Limits.MaxParallelTargets));
        var work = new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);

        // PendingTargets is in dependency order, so a dependency's task always exists before its dependents'.
        foreach (var (target, record) in context.PendingTargets(Id))
        {
            work[target.Id] = RunAsync(target, record, [.. target.DependsOn.Where(work.ContainsKey).Select(d => work[d])]);
        }

        async Task RunAsync(TargetDefinition target, TargetRecord record, Task[] dependencies)
        {
            // Wait for dependencies before taking a slot, so a dependent never holds a slot its dependency needs.
            await Task.WhenAll(dependencies).ConfigureAwait(false);
            var unfinished = target.DependsOn
                .Select(d => context.State.Targets.FirstOrDefault(t => string.Equals(t.Id, d, StringComparison.OrdinalIgnoreCase)))
                .OfType<TargetRecord>()
                .Where(d => d.Status != StepStatus.Skipped && d.Steps.GetValueOrDefault(Id) != StepStatus.Succeeded)
                .ToList();
            if (unfinished.Count > 0)
            {
                var failed = unfinished.Where(d => d.Status == StepStatus.Failed).Select(d => d.Id).ToList();
                if (failed.Count > 0)
                {
                    outcomes.Fail(record, $"blocked: {string.Join(", ", failed)} failed");
                }
                else
                {
                    outcomes.Wait(record, $"waiting for {string.Join(", ", unfinished.Select(d => d.Id))} to be implemented");
                }

                return;
            }

            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await outcomes.RunAsync(record, () => ImplementAsync(context, git, target, record, cancellationToken)).ConfigureAwait(false);
            }
            finally
            {
                slots.Release();
            }
        }

        // Every target finishes (or fails) before the stage returns; none is abandoned mid-run.
        await Task.WhenAll(work.Values).ConfigureAwait(false);
        return outcomes.Result($"{work.Count} target(s) implemented", "implementation failed or blocked for");
    }

    private async Task<bool> ImplementAsync(StageContext context, GitOps git,
        TargetDefinition target, TargetRecord record, CancellationToken cancellationToken)
    {
        if (record.OpenFindings.Count > 0)
        {
            // Sent back by the code review gate: a fix agent addresses the findings on top of the work already done.
            var fixedIt = await VerifyStage.FixAsync(context, git, target, record, $"review-fix-{record.ReviewRounds}",
                "An independent reviewer found blocking issues:\n" + string.Join("\n", record.OpenFindings), cancellationToken).ConfigureAwait(false);
            if (fixedIt)
            {
                lock (context.State)
                {
                    record.Steps[Id] = StepStatus.Succeeded;
                    record.Status = StepStatus.Running;
                }

                context.Save();
            }

            return fixedIt;
        }

        var result = await context.Agent.RunAsync(new AgentRequest
        {
            Label = $"implement:{target.Id}",
            Prompt = Prompts.Implement(context, target, record),
            WorkingDirectory = record.Checkout!,
            AdditionalDirectories = [context.RunDirectory],
            ReadOnlyDirectories = [.. context.Dependencies(target).Select(d => d.Record.Checkout!)],
            Tools = AgentTools.AskQuestions | AgentTools.RecordAssumption | context.PlanProblemTool,
            Timeout = context.AgentTimeout,
            TranscriptFile = Path.Combine(context.LogsDirectory, $"agent-implement-{target.Id}.log"),
        }, cancellationToken).ConfigureAwait(false);

        // Commit whatever the agent left uncommitted, so verify, review and publish all see the same commit (also when
        // the agent stopped to ask: its work so far is kept for the rerun).
        await git.CommitPendingAsync(record.Checkout!, target.Id, $"Relay: {target.Id} changes for {context.State.Title}").ConfigureAwait(false);
        var head = await git.HeadAsync(record.Checkout!, target.Id).ConfigureAwait(false);
        lock (context.State)
        {
            record.HeadCommit = head;
        }

        context.RecordAgent(result, target.Id);
        lock (context.State)
        {
            if (result.Completed)
            {
                record.Steps[Id] = StepStatus.Succeeded;
                record.Status = StepStatus.Running;
                record.Note = null;
                record.PreviousWork = null;
            }
            else
            {
                record.Note = result.Error ?? "agent did not complete";
            }
        }

        context.Save();
        return result.Completed;
    }
}
