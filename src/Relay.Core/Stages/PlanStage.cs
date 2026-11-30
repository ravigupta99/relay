using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Understand phase. An agent researches the work item and the standards that govern it (each target's own agent
/// guidance, the references the task names) and writes plan.md, or revises it for the reasons pending in
/// <see cref="RunState.PlanRevisions"/>. When the profile names no repositories, the planner also proposes the targets
/// (relay_propose_targets); Relay clones each new one and has the planner revise against it before the step ends, so the
/// plan never names a repository the planner has not read.
/// </summary>
public sealed class PlanStage : IStage
{
    public string Id => "plan";

    /// <summary>Times one plan step clones newly proposed targets and revises against them before it ends.</summary>
    private const int MaxGroundings = 2;

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        // From the profile, not the resolved targets: on a resumed run those include the planner's earlier proposal.
        var proposeTargets = context.Config.Profiles.GetValueOrDefault(context.State.Profile ?? "default") is not { Targets.Count: > 0 };
        var transcript = Path.Combine(context.LogsDirectory, "agent-plan.log");
        IReadOnlyList<TargetDefinition> targets = context.Targets;
        List<string> revisions;
        lock (context.State)
        {
            revisions = [.. context.State.PlanRevisions];
        }

        var revise = revisions.Count == 0 ? null : Prompts.PlanRevisions(context, revisions);
        for (var groundings = 0; ; groundings++)
        {
            var seen = context.State.Targets.Where(r => r.Checkout is not null).Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var result = await context.Agent.RunAsync(new AgentRequest
            {
                Label = "plan",
                Prompt = Prompts.Plan(context, proposeTargets, revise),
                WorkingDirectory = context.RunDirectory,
                ReadOnlyDirectories = [context.Config.Workspace],
                SkillDirectories = RepositoryGuidance.SkillFolders(context.State.Targets),
                Tools = AgentTools.AskQuestions | AgentTools.RecordAssumption | (proposeTargets ? AgentTools.ProposeTargets : AgentTools.None),
                Timeout = context.AgentTimeout,
                TranscriptFile = transcript,
            }, cancellationToken).ConfigureAwait(false);
            context.RecordAgent(result);

            if (!result.Completed || !File.Exists(context.PlanFile))
            {
                return StageResult.Fail(result.Error ?? "plan.md was not written", transcript);
            }

            if (proposeTargets && result.ProposedTargets.Count > 0)
            {
                targets = result.ProposedTargets;
                context.Targets = targets;
                context.State.PlannedTargets = [.. targets];
                await DropUnplannedTargetsAsync(context, targets).ConfigureAwait(false);
                context.Save();
            }

            if (proposeTargets && targets.Count == 0)
            {
                return StageResult.Fail($"the planner proposed no targets ({RelayToolbox.ProposeTargetsName} was not called)", context.PlanFile, transcript);
            }

            // Held targets (waiting on an outside event) get no checkout, so they never trigger a revision.
            var unseen = targets.Where(t => !t.Stretch && !seen.Contains(t.Id)).Select(t => t.Id).ToList();
            if (unseen.Count == 0 || groundings >= MaxGroundings)
            {
                break;
            }

            var clones = await ProvisionStage.ProvisionAsync(context, StageContext.TopologicalOrder([.. targets.Where(t => !t.Stretch)])).ConfigureAwait(false);
            if (!clones.Succeeded)
            {
                return clones;
            }

            var cloned = unseen.Where(id => context.State.Targets.Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase) && r.Checkout is not null)).ToList();
            if (cloned.Count == 0)
            {
                break;
            }

            context.Log($"[plan] cloned {string.Join(", ", cloned)}; the planner revises the plan against them");
            revise = Prompts.PlanAgainstCheckouts(cloned);
        }

        foreach (var target in targets.Where(t => t.Stretch))
        {
            var record = context.State.GetOrAddTarget(target.Id);
            record.Status = StepStatus.Skipped;
            record.Note = "stretch: planned, not worked in this run";
        }

        lock (context.State)
        {
            context.State.PlanRevisions.Clear();
        }

        context.Save();
        var provisioned = await ProvisionStage.ProvisionAsync(context, StageContext.TopologicalOrder([.. targets.Where(t => !t.Stretch)])).ConfigureAwait(false);
        if (!provisioned.Succeeded)
        {
            return provisioned;
        }

        var deliverables = Path.Combine(context.RunDirectory, "deliverables");
        return StageResult.Ok($"{targets.Count} target(s){(revisions.Count == 0 ? "" : $"; revised for {revisions.Count} reason(s)")}",
            Directory.Exists(deliverables) ? [context.PlanFile, deliverables] : [context.PlanFile]);
    }
    /// <summary>
    /// A target an earlier proposal had (and Relay may have cloned) that the revised plan no longer names is out of
    /// scope: its clean, unpublished worktree is removed and its record dropped, so no later agent sees its guidance.
    /// </summary>
    private static async Task DropUnplannedTargetsAsync(StageContext context, IReadOnlyList<TargetDefinition> targets)
    {
        var dropped = context.State.Targets.Where(r => !targets.Any(t => string.Equals(t.Id, r.Id, StringComparison.OrdinalIgnoreCase))).ToList();
        var git = new GitOps(context.Commands, context.LogsDirectory);
        foreach (var record in dropped)
        {
            // Work already done on it (commits, a PR) is never thrown away: the target is kept, skipped, with a note.
            if (record.HeadCommit != record.BaseCommit || record.PullRequest is not null)
            {
                record.Status = StepStatus.Skipped;
                record.Note = "the revised plan no longer names this target; its branch and work are kept";
                continue;
            }

            if (record.Source is not null && record.Checkout is not null)
            {
                await git.RemoveWorktreeAsync(record.Source, record.Checkout, record.Id).ConfigureAwait(false);
            }

            context.State.Targets.Remove(record);
            context.Log($"[plan] the revised plan no longer names '{record.Id}'; dropped it");
        }
    }
}
