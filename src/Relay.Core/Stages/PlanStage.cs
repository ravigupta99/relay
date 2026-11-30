using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// An agent researches the work item and the standards that govern it (each target's own agent guidance, the references
/// the task names) and writes plan.md. A separate read-only critic reviews the plan; blocking findings go back to the
/// planner, up to 'review_cycles' times, and any still open then go to a human as questions. When the profile names no
/// repositories, the planner also proposes the targets (relay_propose_targets), which Relay provisions.
/// </summary>
public sealed class PlanStage : IStage
{
    public string Id => "plan";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        // From the profile, not the resolved targets: on a resumed run those include the planner's earlier proposal.
        var proposeTargets = context.Config.Profiles.GetValueOrDefault(context.State.Profile ?? "default") is not { Targets.Count: > 0 };
        var reviewCycles = context.Stage.Setting("review_cycles", 1);
        var transcript = Path.Combine(context.LogsDirectory, "agent-plan.log");
        IReadOnlyList<TargetDefinition> targets = context.Targets;
        string? revise = null;
        for (int reviews = 0, groundings = 0; ;)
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

            // A plan is only as good as what the planner read. Targets it proposed without their code are cloned now, and
            // the planner revises the plan against them (their code, agent guidance and skills) before the critic sees it.
            // Held targets (waiting on an outside event) get no checkout, so they never trigger a revision.
            var unseen = targets.Where(t => !t.Stretch && !seen.Contains(t.Id)).Select(t => t.Id).ToList();
            if (unseen.Count > 0 && groundings < 2)
            {
                var clones = await ProvisionStage.ProvisionAsync(context, StageContext.TopologicalOrder([.. targets.Where(t => !t.Stretch)])).ConfigureAwait(false);
                if (!clones.Succeeded)
                {
                    return clones;
                }

                var cloned = unseen.Where(id => context.State.Targets.Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase) && r.Checkout is not null)).ToList();
                if (cloned.Count > 0)
                {
                    groundings++;
                    context.Log($"[plan] cloned {string.Join(", ", cloned)}; the planner revises the plan against them");
                    revise = Prompts.PlanAgainstCheckouts(cloned);
                    continue;
                }
            }

            var verdict = await ReviewPlanAsync(context, reviews, cancellationToken).ConfigureAwait(false);
            if (verdict is null)
            {
                return StageResult.Fail("the plan reviewer did not give a verdict; run again to retry", context.PlanFile);
            }

            if (verdict.Pass)
            {
                break;
            }

            var blocking = verdict.Findings.Where(f => f.Blocking).ToList();
            if (reviews >= reviewCycles)
            {
                AskAboutOpenFindings(context, blocking);
            }

            reviews++;
            context.Log($"[plan] the plan review found {blocking.Count} blocking issue(s); revision {reviews}/{reviewCycles}");
            revise = Prompts.PlanCritique(context, string.Join("\n", blocking.Select(f => f.ToString())));
        }

        foreach (var target in targets.Where(t => t.Stretch))
        {
            var record = context.State.GetOrAddTarget(target.Id);
            record.Status = StepStatus.Skipped;
            record.Note = "stretch: planned, not worked in this run";
        }

        context.Save();
        // Proposed targets are only known now; provision them (idempotent: targets already provisioned are skipped).
        var provisioned = await ProvisionStage.ProvisionAsync(context, StageContext.TopologicalOrder([.. targets.Where(t => !t.Stretch)])).ConfigureAwait(false);
        if (!provisioned.Succeeded)
        {
            return provisioned;
        }

        var deliverables = Path.Combine(context.RunDirectory, "deliverables");
        return StageResult.Ok($"{targets.Count} target(s); plan reviewed",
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

    /// <summary>
    /// The critic's verdict on plan.md, or null when it gave none (it failed, timed out, or did not call the verdict
    /// tool twice in a row). That is a Relay or infrastructure failure, not a plan defect, so the planner is not rerun.
    /// </summary>
    private static async Task<ReviewVerdict?> ReviewPlanAsync(StageContext context, int cycle, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await context.Agent.RunAsync(new AgentRequest
            {
                Label = "plan-review",
                Prompt = Prompts.PlanReview(context),
                WorkingDirectory = context.RunDirectory,
                ReadOnlyDirectories = [context.Config.Workspace],
                SkillDirectories = RepositoryGuidance.SkillFolders(context.State.Targets),
                Tools = AgentTools.RecordAssumption | AgentTools.ReviewVerdict,
                ReadOnly = true,
                Timeout = context.AgentTimeout,
                TranscriptFile = Path.Combine(context.LogsDirectory, $"agent-plan-review-{cycle}.log"),
            }, cancellationToken).ConfigureAwait(false);
            context.RecordAgent(result);
            if (result.Verdict is not null || !result.Completed)
            {
                return result.Verdict;
            }
        }

        return null;
    }

    /// <summary>Blocking plan findings the planner did not resolve go to a human, each with the critic's suggested fix.</summary>
    private static void AskAboutOpenFindings(StageContext context, IReadOnlyList<ReviewFinding> findings)
    {
        lock (context.State)
        {
            context.State.OpenQuestions.AddRange(findings.Select(f => new Question
            {
                Stage = context.Stage.Id,
                Text = $"The plan review still finds: {f.Problem} ({f.Location}). How should the plan handle it?",
                Why = "An independent reviewer judged this blocking, and the planner did not resolve it.",
                Recommendation = string.IsNullOrWhiteSpace(f.Fix) ? "Resolve it as the reviewer describes." : f.Fix,
            }));
        }

        context.Save();
        throw new AwaitingAnswersException($"[{context.Stage.Id}] {findings.Count} plan finding(s) need a human decision.");
    }
}
